#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Marten.EntityFrameworkCore.Tests;

public record SearchCriteriaChanged(IReadOnlyList<Guid> CriteriaIds);

public class SearchProjection
{
    public Guid Id { get; set; }
    public int ChangeCount { get; set; }
}

public class SearchProjectionDbContext: DbContext
{
    public SearchProjectionDbContext(DbContextOptions<SearchProjectionDbContext> options) : base(options)
    {
    }

    public DbSet<SearchProjection> SearchProjections => Set<SearchProjection>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SearchProjection>(entity =>
        {
            entity.ToTable("ef_search_projections");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id");
            entity.Property(x => x.ChangeCount).HasColumnName("change_count");
        });
    }
}

public class SearchProjector:
    EfCoreMultiStreamProjection<SearchProjection, Guid, SearchProjectionDbContext>
{
    public SearchProjector()
    {
        CustomGrouping((_, events, grouping) =>
        {
            // A single source event deliberately fans out into more projection slices than the
            // AggregationRunner's Block<EventSliceExecution>(10, ...) worker count.
            grouping.AddEvents<SearchCriteriaChanged>(x => x.CriteriaIds, events);
            return Task.CompletedTask;
        });
    }

    protected override async ValueTask<(SearchProjection?, ActionType)> ApplyEventsAsync(
        SearchProjection? snapshot,
        Guid identity,
        IReadOnlyList<IEvent> events,
        Marten.IQuerySession session,
        SearchProjectionDbContext dbContext,
        CancellationToken token)
    {
        snapshot ??= new SearchProjection { Id = identity };
        snapshot.ChangeCount += events.Count;
        return (snapshot, ActionType.Store);
    }
}

public class EfCoreProjectionRebuildConcurrencyTests: IAsyncLifetime
{
    private DocumentStore _store = null!;
    private SearchProjector _projection = null!;

    public async ValueTask InitializeAsync()
    {
        _projection = new SearchProjector();
        _store = DocumentStore.For(options =>
        {
            options.Connection(ConnectionSource.ConnectionString);
            options.DatabaseSchemaName = "efcore_rebuild_concurrency";
            options.Add(_projection, ProjectionLifecycle.Async);
        });

        await _store.Advanced.Clean.CompletelyRemoveAllAsync();
    }

    public ValueTask DisposeAsync()
    {
        _store?.Dispose();
        return default;
    }

    [Fact]
    public async Task rebuild_across_slices_creates_all_projections()
    {
        var criteriaIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();

        await using (var session = _store.LightweightSession())
        {
            session.Events.StartStream(Guid.NewGuid(), new SearchCriteriaChanged(criteriaIds));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using (var daemon = await _store.BuildProjectionDaemonAsync())
        {
            await daemon.RebuildProjectionAsync<SearchProjector>(TestContext.Current.CancellationToken);
        }

        await using (var session = _store.LightweightSession())
        {
            var projectionCount = await session.Query<SearchProjection>().CountAsync(TestContext.Current.CancellationToken);
            projectionCount.ShouldBe(criteriaIds.Length);
        }
    }
}

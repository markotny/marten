#nullable enable

using System;
using System.Data;
using System.Data.Common;
using System.Threading.Tasks;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Testing.Harness;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Marten.EntityFrameworkCore.Tests;

public class MultiStreamOrderSummaryProjection: EfCoreMultiStreamProjection<OrderSummary, Guid, TestDbContext>
{
    private readonly bool _throwDuringProjection;

    public MultiStreamOrderSummaryProjection(bool throwDuringProjection = false)
    {
        _throwDuringProjection = throwDuringProjection;
        Identity<OrderPlaced>(e => e.OrderId);
        Identity<OrderCancelled>(e => e.OrderId);
        Identity<OrderShipped>(e => e.OrderId);
    }

    public DbConnection? Connection { get; private set; }

    public override OrderSummary? ApplyEvent(OrderSummary? snapshot, Guid identity, IEvent @event,
        TestDbContext dbContext)
    {
        Connection = dbContext.Database.GetDbConnection();

        if (_throwDuringProjection)
        {
            throw new InvalidOperationException("Projection failure");
        }

        switch (@event.Data)
        {
            case OrderPlaced placed:
                var detail = snapshot ?? new OrderSummary { Id = placed.OrderId };
                detail.CustomerName = placed.CustomerName;
                detail.TotalAmount = placed.Amount;
                detail.ItemCount = placed.Items;
                detail.Status = "Placed";
                return detail;

            case OrderCancelled:
                snapshot!.Status = "Cancelled";
                return snapshot;

            case OrderShipped:
                snapshot.Status = "Shipped";
                return snapshot;

            default:
                return snapshot;
        }
    }
}

public class EfCoreDbConnectionTests
{
    [Fact]
    public async Task multi_stream_projection_failure_disposes_connection()
    {
        var projection = new MultiStreamOrderSummaryProjection(throwDuringProjection: true);
        using var store = buildStore("efcore_multistream_failed", projection);
        await store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);

        await using var session = store.LightweightSession();
        var orderId = Guid.NewGuid();
        session.Events.StartStream(orderId, new OrderPlaced(orderId, "Failure", 42m, 2));

        await Should.ThrowAsync<InvalidOperationException>(() => session.SaveChangesAsync());

        projection.Connection.ShouldNotBeNull();
        projection.Connection.State.ShouldBe(ConnectionState.Closed);
    }

    [Fact]
    public async Task optimistic_concurrency_failure_disposes_connection()
    {
        var projection = new MultiStreamOrderSummaryProjection();
        using var store = buildStore("efcore_multistream_concurrency", projection);
        await store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);

        var orderId = Guid.NewGuid();
        await using (var seed = store.LightweightSession())
        {
            seed.Events.StartStream(orderId, new OrderPlaced(orderId, "Seed", 42m, 2));
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var stale = store.LightweightSession();
        stale.Events.Append(orderId, 2, new OrderCancelled(orderId));

        await using (var winner = store.LightweightSession())
        {
            winner.Events.Append(orderId, 2, new OrderShipped(orderId));
            await winner.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await Should.ThrowAsync<EventStreamUnexpectedMaxEventIdException>(() => stale.SaveChangesAsync());

        projection.Connection.ShouldNotBeNull();
        projection.Connection.State.ShouldBe(ConnectionState.Closed);
    }

    [Fact]
    public async Task successful_multi_stream_projection_disposes_connection()
    {
        var projection = new MultiStreamOrderSummaryProjection();
        using var store = buildStore("efcore_multistream_success", projection);
        await store.Advanced.Clean.CompletelyRemoveAllAsync(TestContext.Current.CancellationToken);

        await using var session = store.LightweightSession();
        var orderId = Guid.NewGuid();
        session.Events.StartStream(orderId, new OrderPlaced(orderId, "Success", 42m, 2));

        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        projection.Connection.ShouldNotBeNull();
        projection.Connection.State.ShouldBe(ConnectionState.Closed);
    }

    private static DocumentStore buildStore(string schemaName,
        MultiStreamOrderSummaryProjection projection)
    {
        return DocumentStore.For(options =>
        {
            options.Connection(ConnectionSource.ConnectionString);
            options.DatabaseSchemaName = schemaName;
            options.Events.AppendMode = EventAppendMode.Quick;
            options.Add(projection, ProjectionLifecycle.Inline);
        });
    }
}

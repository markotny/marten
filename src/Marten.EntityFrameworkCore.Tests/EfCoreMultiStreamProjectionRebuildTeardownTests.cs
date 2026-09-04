using System;
using System.Threading.Tasks;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten.Testing.Harness;
using Npgsql;
using Shouldly;
using Xunit;

namespace Marten.EntityFrameworkCore.Tests;

public class EfCoreMultiStreamProjectionRebuildTeardownTests
{
    private const string SchemaName = "efcore_ms_rebuild_teardown";

    [Fact]
    public async Task rebuilding_an_ef_core_multi_stream_projection_does_not_try_to_delete_marten_documents()
    {
        await dropSchemaAsync();

        try
        {
            using (var schemaStore = buildSchemaStore())
            {
                await schemaStore.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
            }

            await assertConfiguredSchemaAsync();

            using var store = buildProjectionStore();
            await using (var session = store.LightweightSession())
            {
                session.Events.StartStream(
                    Guid.NewGuid().ToString(),
                    new CustomerOrderPlaced(Guid.NewGuid(), "Rebuild customer", 100.00m));

                await session.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            using var daemon = await store.BuildProjectionDaemonAsync();
            await daemon.RebuildProjectionAsync<CustomerOrderHistoryProjection>(TestContext.Current.CancellationToken);

            await assertRebuiltProjectionAsync();
        }
        finally
        {
            await dropSchemaAsync();
        }
    }

    private static DocumentStore buildSchemaStore()
    {
        return DocumentStore.For(options =>
        {
            options.Connection(ConnectionSource.ConnectionString);
            options.DatabaseSchemaName = SchemaName;
            options.AutoCreateSchemaObjects = AutoCreate.All;
            options.Events.StreamIdentity = StreamIdentity.AsString;
            options.Events.AddEventType<CustomerOrderPlaced>();
            options.Events.AddEventType<CustomerOrderCompleted>();
            options.AddEntityTablesFromDbContext<TestDbContext>();
        });
    }

    private static DocumentStore buildProjectionStore()
    {
        return DocumentStore.For(options =>
        {
            options.Connection(ConnectionSource.ConnectionString);
            options.DatabaseSchemaName = SchemaName;
            options.AutoCreateSchemaObjects = AutoCreate.None;
            options.Events.StreamIdentity = StreamIdentity.AsString;
            options.Add(new CustomerOrderHistoryProjection(), ProjectionLifecycle.Async);
        });
    }

    private static async Task assertConfiguredSchemaAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT to_regclass(@efTable)::text, to_regclass(@martenDocumentTable)::text";
        command.Parameters.AddWithValue("efTable", $"{SchemaName}.ef_customer_order_histories");
        command.Parameters.AddWithValue("martenDocumentTable", $"{SchemaName}.mt_doc_customerorderhistory");

        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        (await reader.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        reader.GetString(0).ShouldBe($"{SchemaName}.ef_customer_order_histories");
        reader.IsDBNull(1).ShouldBeTrue();
    }

    private static async Task dropSchemaAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS {SchemaName} CASCADE";
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static async Task assertRebuiltProjectionAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionSource.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT total_orders, total_spent FROM ef_customer_order_histories WHERE id = @id";
        command.Parameters.AddWithValue("id", "Rebuild customer");

        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        (await reader.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        reader.GetInt32(0).ShouldBe(1);
        reader.GetDecimal(1).ShouldBe(100.00m);
    }
}

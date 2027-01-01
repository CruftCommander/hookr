using HookR.Core.Storage;
using HookR.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// Row-level security on PostgreSQL (card M3b-02, ADR 0004), as the app role sees it: no tenant means no rows, a
/// tenant never outlives its transaction on a pooled connection, and a write for another tenant is refused.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRowLevelSecurityTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task With_no_tenant_set_a_read_returns_no_rows_and_an_insert_fails()
    {
        await AcceptAsync("tenant-a");
        await using var app = await OpenAsync(fixture.ConnectionString);
        await using var transaction = await app.BeginTransactionAsync(Ct);

        (await CountAsync(app, "inbox_events")).ShouldBe(0);
        (await CountAsync(app, "outbox_deliveries")).ShouldBe(0);

        var error = await Should.ThrowAsync<PostgresException>(() => InsertRejectionAsync(app, "tenant-a"));
        error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task After_a_tenant_A_transaction_commits_the_same_pooled_connection_sees_no_rows()
    {
        await AcceptAsync("tenant-a");

        // One connection in the pool, so the second open gets the same server session; the backend pid proves it.
        var pooled = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { MaxPoolSize = 1, ApplicationName = $"rls-{Guid.NewGuid():N}" }
            .ConnectionString;

        int firstPid;
        await using (var first = await OpenAsync(pooled))
        {
            firstPid = first.ProcessID;
            await using var transaction = await first.BeginTransactionAsync(Ct);
            await SetTenantAsync(first, "tenant-a");
            (await CountAsync(first, "inbox_events")).ShouldBeGreaterThan(0);
            await transaction.CommitAsync(Ct);
        }

        await using var second = await OpenAsync(pooled);
        second.ProcessID.ShouldBe(firstPid);
        await using (await second.BeginTransactionAsync(Ct))
        {
            (await CountAsync(second, "inbox_events")).ShouldBe(0);
            (await CountAsync(second, "outbox_deliveries")).ShouldBe(0);
        }
    }

    [Fact]
    public async Task An_insert_for_tenant_B_while_the_setting_is_tenant_A_fails_the_check_policy()
    {
        await using var app = await OpenAsync(fixture.ConnectionString);
        await using var transaction = await app.BeginTransactionAsync(Ct);
        await SetTenantAsync(app, "tenant-a");

        var error = await Should.ThrowAsync<PostgresException>(() => InsertRejectionAsync(app, "tenant-b"));

        error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
        error.MessageText.ShouldContain("row-level security");
    }

    [Fact]
    public async Task An_update_cannot_move_a_row_to_another_tenant()
    {
        var inboxEventId = await AcceptAsync("tenant-a", subscriptions: 1);
        await using var app = await OpenAsync(fixture.ConnectionString);
        await using var transaction = await app.BeginTransactionAsync(Ct);
        await SetTenantAsync(app, "tenant-a");

        await using var update = new NpgsqlCommand(
            "UPDATE outbox_deliveries SET tenant_id = 'tenant-b' WHERE inbox_event_id = @id", app);
        update.Parameters.AddWithValue("id", inboxEventId);

        var error = await Should.ThrowAsync<PostgresException>(() => update.ExecuteNonQueryAsync(Ct));
        error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Tenant_B_sees_none_of_tenant_A_erasure_index_rows()
    {
        var store = new PostgresInboxStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase("tenant-a", "hookr")));
        var inboxEvent = StorageContractTests.NewEvent() with { SubjectKeys = [new HookR.Core.Erasure.SubjectKey(new byte[32], 1)] };
        (await store.AcceptAsync(inboxEvent, [], Ct)).ShouldBe(AcceptResult.Accepted);
        await using var app = await OpenAsync(fixture.ConnectionString);

        await using (await app.BeginTransactionAsync(Ct))
        {
            await SetTenantAsync(app, "tenant-a");
            (await CountAsync(app, "subject_keys")).ShouldBeGreaterThan(0);
        }

        await using (await app.BeginTransactionAsync(Ct))
        {
            await SetTenantAsync(app, "tenant-b");
            (await CountAsync(app, "subject_keys")).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Every_HookR_table_enables_and_forces_row_level_security()
    {
        await using var admin = await OpenAsync(fixture.AdminConnectionString);
        await using var command = new NpgsqlCommand("""
            SELECT relname || ':' || relrowsecurity || ':' || relforcerowsecurity
            FROM pg_class WHERE relname IN ('inbox_events', 'outbox_deliveries', 'card_data_rejections', 'subject_keys', 'destination_health', 'subscriptions') ORDER BY 1
            """, admin);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        rows.ShouldBe(["card_data_rejections:true:true", "destination_health:true:true", "inbox_events:true:true", "outbox_deliveries:true:true", "subject_keys:true:true", "subscriptions:true:true"]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> AcceptAsync(string tenantId, int subscriptions = 2)
    {
        var store = new PostgresInboxStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));
        var inboxEvent = StorageContractTests.NewEvent();
        var subscriptionStore = new PostgresSubscriptionStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));
        var ids = await StorageContractTests.NewSubscriptionsAsync(subscriptionStore, subscriptions);
        (await store.AcceptAsync(inboxEvent, ids, Ct)).ShouldBe(AcceptResult.Accepted);
        return inboxEvent.Id;
    }

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task SetTenantAsync(NpgsqlConnection connection, string tenantId)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('hookr.tenant_id', @tenant, true)", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string table)
    {
        // Table names come from this file only.
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task InsertRejectionAsync(NpgsqlConnection connection, string tenantId)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO card_data_rejections (id, tenant_id, source, event_id, dedup_key, matched_field_path, reason_code, rejected_at)
            VALUES (@id, @tenant, 'github', NULL, 'd', '$.note', 'card_number', now())
            """, connection);
        command.Parameters.AddWithValue("id", Guid.CreateVersion7());
        command.Parameters.AddWithValue("tenant", tenantId);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed class Factory(DbContextOptions<HookRDbContext> options) : IDbContextFactory<HookRDbContext>
    {
        public HookRDbContext CreateDbContext() => new(options);
    }
}

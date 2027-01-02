using HookR.Core.Delivery;
using HookR.Core.Storage;
using HookR.Storage.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;

namespace HookR.Storage.Tests;

[Trait("Category", "Integration")]
public sealed class SqlServerStorageTests(SqlServerFixture fixture) : StorageContractTests, IClassFixture<SqlServerFixture>
{
    [Fact]
    public async Task Diagnose_deadlock()
    {
        for (var round = 0; round < 40; round++)
        {
            try
            {
                await Claims_beside_changes_and_deletes_of_their_subscriptions_never_deadlock();
            }
            catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == 1205)
            {
                await Task.Delay(TimeSpan.FromSeconds(8), Ct);
                await using var connection = new Microsoft.Data.SqlClient.SqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(Ct);
                var text = $"ROUND {round}\n";
                foreach (var sql in new[]
                {
                    "SELECT CONVERT(nvarchar(max), x.r.query('.')) FROM (SELECT CAST(target_data AS xml) d FROM sys.dm_xe_session_targets t JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address WHERE s.name = 'system_health' AND t.target_name = 'ring_buffer') b CROSS APPLY b.d.nodes('//event[@name=\"xml_deadlock_report\"]') x(r)",
                    "SELECT CONVERT(nvarchar(max), p.query_plan) FROM sys.dm_exec_query_stats q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t CROSS APPLY sys.dm_exec_query_plan(q.plan_handle) p WHERE t.text LIKE '%claim_token = NEWID(), lease_expires_at = NULL%' AND t.text NOT LIKE '%dm_exec%' AND t.text NOT LIKE '%ended%'",
                })
                {
                    await using var command = new Microsoft.Data.SqlClient.SqlCommand(sql, connection) { CommandTimeout = 60 };
                    await using var reader = await command.ExecuteReaderAsync(Ct);
                    while (await reader.ReadAsync(Ct))
                    {
                        text += "\n=====\n" + reader.GetString(0);
                    }
                }

                Assert.Fail(text);
            }
        }
    }

    protected override IInboxStore CreateInboxStore(bool failOutboxInsert = false)
    {
        // EF writes one outbox row with INSERT and several with MERGE; both name the bracketed table.
        IInterceptor[] interceptors = failOutboxInsert ? [new FailOutboxInsert("[outbox_deliveries]")] : [];
        return new SqlServerInboxStore(
            new Factory(fixture.Options(interceptors)),
            new SingleTenantDatabaseResolver(new TenantDatabase(TenantId, "hookr")));
    }

    protected override async Task<int> CountInboxRowsAsync(Guid inboxEventId)
    {
        await using var context = new HookRDbContext(fixture.Options());
        return await context.InboxEvents.CountAsync(e => e.Id == inboxEventId && e.TenantId == TenantId, Ct);
    }

    protected override Task<IReadOnlyList<OutboxDelivery>> ReadOutboxRowsAsync(Guid inboxEventId) =>
        ReadOutboxRowsAsync(TenantId, inboxEventId);

    protected override async Task<IReadOnlyList<OutboxDelivery>> ReadOutboxRowsAsync(string tenantId, Guid inboxEventId)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var rows = await context.OutboxDeliveries.Where(d => d.InboxEventId == inboxEventId && d.TenantId == tenantId).ToListAsync(Ct);
        return [.. rows.Select(r => new OutboxDelivery(
            r.Id, r.InboxEventId, r.SubscriptionId, r.State, r.AttemptCount, r.NextAttemptAt, r.LeaseExpiresAt,
            r.ClaimToken, r.IdempotencyKey, r.ReplayId, r.CreatedAt, r.LastErrorCode))];
    }

    protected override async Task<DestinationHealth?> ReadDestinationHealthAsync(string tenantId, string destinationKey)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var row = await context.DestinationHealth.SingleOrDefaultAsync(h => h.TenantId == tenantId && h.DestinationKey == destinationKey, Ct);
        return row is null ? null : new DestinationHealth(
            row.DestinationKey, row.CircuitState, row.OpenUntil, row.Generation, row.ProbeLeaseExpiresAt,
            row.WindowStartedAt, row.WindowSuccesses, row.WindowFailures);
    }

    protected override async Task<int> CountLeasedAsync(string tenantId, Guid subscriptionId)
    {
        await using var context = new HookRDbContext(fixture.Options());
        return await context.OutboxDeliveries.CountAsync(
            d => d.TenantId == tenantId && d.SubscriptionId == subscriptionId && d.State == DeliveryState.Leased, Ct);
    }

    protected override async Task<IAsyncDisposable> HoldDestinationLockAsync(string tenantId, string destinationKey)
    {
        var context = new HookRDbContext(fixture.Options());
        var transaction = await context.Database.BeginTransactionAsync(Ct);
        await context.Database.ExecuteSqlRawAsync("SELECT 1 FROM destination_health WITH (UPDLOCK, ROWLOCK) WHERE tenant_id = {0} AND destination_key = {1}", [tenantId, destinationKey], Ct);
        return new HeldLock(context, transaction);
    }

    protected override async Task<IAsyncDisposable> HoldDeliveriesLockAsync(string tenantId, Guid subscriptionId)
    {
        var context = new HookRDbContext(fixture.Options());
        var transaction = await context.Database.BeginTransactionAsync(Ct);
        await context.Database.ExecuteSqlRawAsync("UPDATE outbox_deliveries SET updated_at = updated_at WHERE tenant_id = {0} AND subscription_id = {1}", [tenantId, subscriptionId], Ct);
        return new HeldLock(context, transaction);
    }

    protected override async Task SetMaxConcurrencyAsync(string tenantId, string destinationKey, int? maxConcurrency)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var row = await context.DestinationHealth.SingleAsync(h => h.TenantId == tenantId && h.DestinationKey == destinationKey, Ct);
        row.MaxConcurrency = maxConcurrency;
        await context.SaveChangesAsync(Ct);
    }

    protected override async Task ExpireCircuitWaitAsync(string tenantId, string destinationKey)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var row = await context.DestinationHealth.SingleAsync(h => h.TenantId == tenantId && h.DestinationKey == destinationKey, Ct);
        row.OpenUntil = row.OpenUntil?.AddHours(-1);
        row.ProbeLeaseExpiresAt = row.ProbeLeaseExpiresAt?.AddHours(-1);
        await context.SaveChangesAsync(Ct);
    }

    protected override IInboxStore CreateInboxStoreFor(string tenantId) =>
        new SqlServerInboxStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));

    protected override IDeliveryRecoveryStore CreateRecoveryStore(string tenantId) =>
        new SqlServerDeliveryRecoveryStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));

    protected override async Task SetDeliveryAsync(string tenantId, Guid deliveryId, DeliveryState state, int attemptCount)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var row = await context.OutboxDeliveries.SingleAsync(d => d.TenantId == tenantId && d.Id == deliveryId, Ct);
        row.State = state;
        row.AttemptCount = attemptCount;
        await context.SaveChangesAsync(Ct);
    }

    protected override IOutboxSweepStore CreateSweepStore(string tenantId) =>
        new SqlServerOutboxSweepStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));

    protected override async Task SetAgeAsync(string tenantId, Guid deliveryId, int createdSecondsAgo, int? requeuedSecondsAgo)
    {
        await using var context = new HookRDbContext(fixture.Options());
        (await context.Database.ExecuteSqlAsync(
            $"""
            UPDATE outbox_deliveries
            SET created_at = DATEADD(second, -{createdSecondsAgo}, SYSDATETIMEOFFSET()),
                requeued_at = DATEADD(second, -CAST({requeuedSecondsAgo} AS int), SYSDATETIMEOFFSET())
            WHERE tenant_id = {tenantId} AND id = {deliveryId}
            """,
            Ct)).ShouldBe(1);
    }

    protected override IOutboxStore CreateOutboxStore(string tenantId) =>
        new SqlServerOutboxStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));

    protected override IDeliveryContentReader CreateContentReader(string tenantId) =>
        new SqlServerDeliveryContentReader(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));

    protected override ISubscriptionStore CreateSubscriptionStore(string tenantId) =>
        new SqlServerSubscriptionStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));

    protected override async Task<StoredSubscription> ReadSubscriptionRowAsync(Guid id)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var row = await context.Subscriptions.SingleAsync(s => s.Id == id, Ct);
        return new StoredSubscription(row.TenantId, row.AttributeFilter, row.DestinationKey, row.SigningSecretRefs, row.DeletedAt);
    }

    protected override ICardDataRejectionStore CreateRejectionStore() =>
        new SqlServerCardDataRejectionStore(
            new Factory(fixture.Options()),
            new SingleTenantDatabaseResolver(new TenantDatabase(TenantId, "hookr")));

    protected override async Task<IReadOnlyList<(byte[] Hmac, int KeyVersion)>> ReadSubjectKeysAsync(Guid inboxEventId)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var rows = await context.SubjectKeys.Where(k => k.InboxEventId == inboxEventId && k.TenantId == TenantId).ToListAsync(Ct);
        return [.. rows.Select(r => (r.KeyHmac, r.KeyVersion))];
    }

    protected override async Task<CardDataRejection?> ReadRejectionAsync(Guid id)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var row = await context.CardDataRejections.SingleOrDefaultAsync(r => r.Id == id && r.TenantId == TenantId, Ct);
        return row is null ? null : new CardDataRejection(row.Id, row.Source, row.EventId, row.DedupKey, row.MatchedFieldPath, row.ReasonCode, row.RejectedAt);
    }

    [Fact]
    public async Task Accept_stores_the_body_and_attributes_byte_for_byte()
    {
        var inboxEvent = NewEvent() with
        {
            Subject = "repo/1",
            Extensions = new Dictionary<string, string> { ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
            Payload = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(),
        };

        await CreateInboxStore().AcceptAsync(inboxEvent, [], Ct);

        await using var context = new HookRDbContext(fixture.Options());
        var row = await context.InboxEvents.SingleAsync(e => e.Id == inboxEvent.Id, Ct);
        row.Payload.ShouldBe(inboxEvent.Payload.ToArray());
        row.BodySha256.ShouldBe(inboxEvent.BodySha256.ToArray());
        row.CeSubject.ShouldBe("repo/1");
        row.CeExtensions.ShouldContain("traceparent");
        row.ReceivedAt.ShouldBe(inboxEvent.ReceivedAt);
        row.TenantId.ShouldBe(TenantId);
    }

    [Fact]
    public async Task Accept_writes_several_outbox_rows_in_one_batch()
    {
        var inboxEvent = NewEvent();
        var subscriptions = await NewSubscriptionsAsync(TenantId, 5);

        await CreateInboxStore().AcceptAsync(inboxEvent, subscriptions, Ct);

        // Several rows with database defaults make EF use MERGE ... OUTPUT on SQL Server; each row still gets its times.
        var deliveries = await ReadOutboxRowsAsync(inboxEvent.Id);
        deliveries.Count.ShouldBe(5);
        deliveries.ShouldAllBe(d => d.CreatedAt > inboxEvent.ReceivedAt && d.NextAttemptAt == d.CreatedAt);
    }

    [Fact]
    public async Task Outbox_times_come_from_the_database_clock()
    {
        var inboxEvent = NewEvent();
        await CreateInboxStore().AcceptAsync(inboxEvent, await NewSubscriptionsAsync(TenantId, 1), Ct);

        await using var context = new HookRDbContext(fixture.Options());
        var databaseNow = await context.Database
            .SqlQuery<DateTimeOffset>($"SELECT CAST(SYSUTCDATETIME() AS datetimeoffset(6)) AS [Value]")
            .SingleAsync(Ct);
        var delivery = (await ReadOutboxRowsAsync(inboxEvent.Id)).Single();

        // The event says it arrived in 2026; the row's times are the database's, not the caller's.
        delivery.CreatedAt.ShouldBeGreaterThan(inboxEvent.ReceivedAt);
        delivery.CreatedAt.ShouldBeLessThanOrEqualTo(databaseNow);
        delivery.CreatedAt.Offset.ShouldBe(TimeSpan.Zero);
        delivery.NextAttemptAt.ShouldBe(delivery.CreatedAt);
    }

    [Fact]
    public async Task Primary_keys_are_nonclustered_and_the_tables_cluster_on_tenant_and_time()
    {
        await using var context = new HookRDbContext(fixture.Options());

        var clustered = await context.Database
            .SqlQuery<string>($"""
                SELECT i.name AS [Value] FROM sys.indexes i
                WHERE i.type = 1 AND OBJECT_NAME(i.object_id) IN ('inbox_events', 'outbox_deliveries')
                ORDER BY 1
                """)
            .ToListAsync(Ct);

        clustered.ShouldBe(["ix_inbox_events_received", "ix_outbox_deliveries_created"]);
    }

    [Fact]
    public async Task The_migration_applies_to_an_empty_database_and_does_nothing_on_a_second_run()
    {
        var database = $"migrate_{Guid.NewGuid():N}";
        await using var context = new HookRDbContext(SqlServerFixture.OptionsFor(fixture.WithDatabase(database)));

        await context.Database.MigrateAsync(Ct);
        await context.Database.MigrateAsync(Ct);

        (await context.Database.GetAppliedMigrationsAsync(Ct)).Select(m => m[14..]).ShouldBe(["_InitialSchema", "_SecondaryDedupKey", "_SubjectKeys", "_DestinationHealth", "_RequeuedAt", "_Subscriptions"]);
        (await context.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
        var tables = await context.Database
            .SqlQuery<string>($"SELECT TABLE_NAME AS [Value] FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo' ORDER BY 1")
            .ToListAsync(Ct);
        tables.ShouldBe(["__EFMigrationsHistory", "card_data_rejections", "destination_health", "inbox_events", "outbox_deliveries", "subject_keys", "subscriptions"]);
    }

    [Fact]
    public async Task The_model_has_no_changes_the_migrations_do_not_cover()
    {
        await using var context = new HookRDbContext(fixture.Options());
        var snapshot = context.GetService<IMigrationsAssembly>().ModelSnapshot.ShouldNotBeNull();
        var differ = context.GetService<IMigrationsModelDiffer>();
        var initializer = context.GetService<IModelRuntimeInitializer>();
        var snapshotModel = initializer.Initialize(snapshot.Model, designTime: true, validationLogger: null);

        differ.HasDifferences(snapshotModel.GetRelationalModel(), context.GetService<IDesignTimeModel>().Model.GetRelationalModel())
            .ShouldBeFalse();
    }

    [Fact]
    public async Task The_migration_can_be_scripted_down_to_an_empty_database()
    {
        await using var context = new HookRDbContext(fixture.Options());
        var migrator = context.GetService<IMigrator>();
        var applied = (await context.Database.GetAppliedMigrationsAsync(Ct)).Last();

        var script = migrator.GenerateScript(fromMigration: applied, toMigration: Migration.InitialDatabase);

        script.ShouldContain("DROP TABLE [outbox_deliveries]");
        script.ShouldContain("DROP TABLE [inbox_events]");
        script.ShouldContain("DROP TABLE [card_data_rejections]");
        script.ShouldContain("DROP TABLE [subscriptions]");
    }

    [Fact]
    public async Task The_tenant_is_set_for_the_transaction_and_a_new_unit_of_work_starts_without_one()
    {
        await using (var context = new HookRDbContext(fixture.Options()))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            await TenantScope.SetAsync(context, "tenant-a", Ct);
            (await CurrentTenantAsync(context)).ShouldBe("tenant-a");
            await transaction.CommitAsync(Ct);
        }

        // The pool resets a connection before reuse, which clears SESSION_CONTEXT, so row-level security would match nothing.
        await using (var next = new HookRDbContext(fixture.Options()))
        {
            await using var transaction = await next.Database.BeginTransactionAsync(Ct);
            (await CurrentTenantAsync(next)).ShouldBeNull();
        }
    }

    [Fact]
    public async Task The_tenant_can_be_set_again_in_the_next_transaction_on_the_same_connection()
    {
        await using var context = new HookRDbContext(fixture.Options());
        await context.Database.OpenConnectionAsync(Ct);

        foreach (var tenant in new[] { "tenant-a", "tenant-b" })
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            await TenantScope.SetAsync(context, tenant, Ct);
            (await CurrentTenantAsync(context)).ShouldBe(tenant);
            await transaction.CommitAsync(Ct);
        }
    }

    [Fact]
    public async Task The_tenant_cannot_be_set_outside_a_transaction()
    {
        await using var context = new HookRDbContext(fixture.Options());

        await Should.ThrowAsync<InvalidOperationException>(() => TenantScope.SetAsync(context, "tenant-a", Ct));
    }

    [Fact]
    public async Task SingleTenantDatabaseResolver_returns_its_tenant_and_rejects_null()
    {
        var tenant = new TenantDatabase("default", "hookr");

        (await new SingleTenantDatabaseResolver(tenant).ResolveAsync(Ct)).ShouldBe(tenant);
        Should.Throw<ArgumentNullException>(() => new SingleTenantDatabaseResolver(null!));
    }

    [Fact]
    public void The_design_time_factory_builds_the_model_without_a_connection()
    {
        using var context = new DesignTimeDbContextFactory().CreateDbContext([]);

        context.Model.FindEntityType(typeof(HookR.Storage.SqlServer.Entities.InboxEventRow)).ShouldNotBeNull();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string?> CurrentTenantAsync(HookRDbContext context) =>
        await context.Database
            .SqlQuery<string?>($"SELECT CAST(SESSION_CONTEXT({TenantScope.SettingName}) AS nvarchar(64)) AS [Value]")
            .SingleAsync(Ct);

    private sealed class Factory(DbContextOptions<HookRDbContext> options) : IDbContextFactory<HookRDbContext>
    {
        public HookRDbContext CreateDbContext() => new(options);
    }
}

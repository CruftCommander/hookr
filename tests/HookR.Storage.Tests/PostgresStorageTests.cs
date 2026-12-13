using System.Data.Common;
using HookR.Core.Storage;
using HookR.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Shouldly;

namespace HookR.Storage.Tests;

[Trait("Category", "Integration")]
public sealed class PostgresStorageTests(PostgresFixture fixture) : StorageContractTests, IClassFixture<PostgresFixture>
{
    protected override IInboxStore CreateInboxStore(bool failOutboxInsert = false)
    {
        IInterceptor[] interceptors = failOutboxInsert ? [new FailOutboxInsert()] : [];
        return new PostgresInboxStore(
            new Factory(fixture.Options(interceptors)),
            new SingleTenantDatabaseResolver(new TenantDatabase(TenantId, "hookr")));
    }

    protected override async Task<int> CountInboxRowsAsync(Guid inboxEventId)
    {
        await using var context = new HookRDbContext(fixture.Options());
        return await context.InboxEvents.CountAsync(e => e.Id == inboxEventId && e.TenantId == TenantId, Ct);
    }

    protected override async Task<IReadOnlyList<OutboxDelivery>> ReadOutboxRowsAsync(Guid inboxEventId)
    {
        await using var context = new HookRDbContext(fixture.Options());
        var rows = await context.OutboxDeliveries.Where(d => d.InboxEventId == inboxEventId && d.TenantId == TenantId).ToListAsync(Ct);
        return [.. rows.Select(r => new OutboxDelivery(
            r.Id, r.InboxEventId, r.SubscriptionId, r.State, r.AttemptCount, r.NextAttemptAt, r.LeaseExpiresAt,
            r.ClaimToken, r.IdempotencyKey, r.ReplayId, r.CreatedAt, r.LastErrorCode))];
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
    public async Task Outbox_times_come_from_the_database_clock()
    {
        var inboxEvent = NewEvent();
        await CreateInboxStore().AcceptAsync(inboxEvent, [Guid.CreateVersion7()], Ct);

        await using var context = new HookRDbContext(fixture.Options());
        var databaseNow = await context.Database.SqlQuery<DateTimeOffset>($"SELECT now() AS \"Value\"").SingleAsync(Ct);
        var delivery = (await ReadOutboxRowsAsync(inboxEvent.Id)).Single();

        // The event says it arrived in 2026; the row's times are the database's, not the caller's.
        delivery.CreatedAt.ShouldBeGreaterThan(inboxEvent.ReceivedAt);
        delivery.CreatedAt.ShouldBeLessThanOrEqualTo(databaseNow);
        delivery.NextAttemptAt.ShouldBe(delivery.CreatedAt);
    }

    [Fact]
    public async Task The_migration_applies_to_an_empty_database_and_does_nothing_on_a_second_run()
    {
        var database = $"migrate_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database }.ConnectionString;
        await using var context = new HookRDbContext(PostgresFixture.OptionsFor(connectionString));

        await context.Database.MigrateAsync(Ct);
        await context.Database.MigrateAsync(Ct);

        (await context.Database.GetAppliedMigrationsAsync(Ct)).ShouldHaveSingleItem().ShouldEndWith("_InitialSchema");
        (await context.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
        var tables = await context.Database
            .SqlQuery<string>($"SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public' ORDER BY 1")
            .ToListAsync(Ct);
        tables.ShouldBe(["__EFMigrationsHistory", "card_data_rejections", "inbox_events", "outbox_deliveries"]);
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
        var applied = (await context.Database.GetAppliedMigrationsAsync(Ct)).Single();

        var script = migrator.GenerateScript(fromMigration: applied, toMigration: Migration.InitialDatabase);

        script.ShouldContain("DROP TABLE outbox_deliveries");
        script.ShouldContain("DROP TABLE inbox_events");
        script.ShouldContain("DROP TABLE card_data_rejections");
    }

    [Fact]
    public async Task The_tenant_setting_lasts_only_for_its_transaction()
    {
        await using var context = new HookRDbContext(fixture.Options());
        await context.Database.OpenConnectionAsync(Ct);

        await using (var transaction = await context.Database.BeginTransactionAsync(Ct))
        {
            await TenantScope.SetAsync(context, "tenant-a", Ct);
            (await CurrentTenantAsync(context)).ShouldBe("tenant-a");
            await transaction.CommitAsync(Ct);
        }

        // Same physical connection, next transaction: the setting is gone, so row-level security would match nothing.
        await using (await context.Database.BeginTransactionAsync(Ct))
        {
            (await CurrentTenantAsync(context)).ShouldBeNullOrEmpty();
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

        context.Model.FindEntityType(typeof(HookR.Storage.Postgres.Entities.InboxEventRow)).ShouldNotBeNull();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string?> CurrentTenantAsync(HookRDbContext context) =>
        await context.Database
            .SqlQuery<string?>($"SELECT current_setting({TenantScope.SettingName}, true) AS \"Value\"")
            .SingleAsync(Ct);

    private sealed class Factory(DbContextOptions<HookRDbContext> options) : IDbContextFactory<HookRDbContext>
    {
        public HookRDbContext CreateDbContext() => new(options);
    }

    // Fails the outbox insert after the inbox row is written, to prove both commit together or not at all.
    private sealed class FailOutboxInsert : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO outbox_deliveries", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Injected failure after the inbox insert.");
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO outbox_deliveries", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Injected failure after the inbox insert.");
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

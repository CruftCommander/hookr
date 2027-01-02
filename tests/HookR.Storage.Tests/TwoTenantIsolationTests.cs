using HookR.Core.Delivery;
using HookR.Core.Storage;
using HookR.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// The two-tenant proof that the plan's Definition of done names (plan, Decisions, Tenant isolation): with two tenants
/// in one PostgreSQL database, the app role acting for tenant A reads, accepts, and updates only tenant A's rows, even
/// when many transactions for both tenants share a small connection pool.
/// </summary>
/// <remarks>
/// Card M3b-03. Writes go through <see cref="PostgresInboxStore"/> and, since card P-05,
/// <see cref="PostgresSubscriptionStore"/>. Reads and outbox updates run as the app role in a
/// transaction that sets the tenant through <see cref="TenantScope"/>, exactly as a store does, because the stores that
/// read and update the outbox arrive in M4; those cards add their methods to this class. Every cross-tenant check
/// afterward reads as hookr_migrator, which bypasses row-level security.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class TwoTenantIsolationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const int TransactionsPerTenant = 60;

    private readonly string _tenantA = $"tenant-a-{Guid.NewGuid():N}"[..20];
    private readonly string _tenantB = $"tenant-b-{Guid.NewGuid():N}"[..20];

    [Fact]
    public async Task Tenant_A_reads_none_of_tenant_B_rows()
    {
        await SeedAsync(_tenantA, events: 3);
        await SeedAsync(_tenantB, events: 4);

        var (inbox, outbox) = await ReadAllAsync(fixture.ConnectionString, _tenantA);

        inbox.ShouldAllBe(tenant => tenant == _tenantA);
        outbox.ShouldAllBe(tenant => tenant == _tenantA);
        inbox.Count.ShouldBe(3);
        outbox.Count.ShouldBe(6);
    }

    [Fact]
    public async Task Tenant_A_updates_change_none_of_tenant_B_rows()
    {
        await SeedAsync(_tenantA, events: 2);
        await SeedAsync(_tenantB, events: 2);

        // No WHERE on tenant: the policy is the only thing that keeps tenant B's rows out.
        var changed = await TouchOutboxAsync(fixture.ConnectionString, _tenantA);

        changed.ShouldBe(4);
        (await MigratorCountAsync("SELECT count(*) FROM outbox_deliveries WHERE tenant_id = @b AND last_error_code IS NOT NULL")).ShouldBe(0);
        (await MigratorCountAsync("SELECT count(*) FROM outbox_deliveries WHERE tenant_id = @a AND last_error_code = 'touched'")).ShouldBe(4);
    }

    [Fact]
    public async Task Parallel_transactions_for_two_tenants_on_a_shared_pool_never_cross()
    {
        // Four connections for 240 interleaved units of work, so every physical connection serves both tenants.
        var pooled = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 4,
            ApplicationName = $"two-tenant-{Guid.NewGuid():N}",
        }.ConnectionString;
        var crossTenantReads = 0;

        var work = Enumerable.Range(0, TransactionsPerTenant).SelectMany(i => new[] { _tenantA, _tenantB }.Select(tenant => (i, tenant)))
            .Select(async item =>
            {
                await AcceptAsync(pooled, item.tenant, subscriptions: 1);
                var (inbox, outbox) = await ReadAllAsync(pooled, item.tenant);
                if (inbox.Concat(outbox).Any(t => t != item.tenant))
                {
                    Interlocked.Increment(ref crossTenantReads);
                }

                await TouchOutboxAsync(pooled, item.tenant, marker: $"touched-by-{item.tenant}");
            });

        await Task.WhenAll(work);

        crossTenantReads.ShouldBe(0);
        (await MigratorCountAsync("SELECT count(*) FROM inbox_events WHERE tenant_id = @a")).ShouldBe(TransactionsPerTenant);
        (await MigratorCountAsync("SELECT count(*) FROM inbox_events WHERE tenant_id = @b")).ShouldBe(TransactionsPerTenant);
        (await MigratorCountAsync(
            "SELECT count(*) FROM outbox_deliveries WHERE tenant_id IN (@a, @b) AND last_error_code <> 'touched-by-' || tenant_id"))
            .ShouldBe(0);
        (await MigratorCountAsync("SELECT count(*) FROM outbox_deliveries WHERE tenant_id IN (@a, @b)")).ShouldBe(2 * TransactionsPerTenant);
    }

    [Fact]
    public async Task Tenant_A_reads_and_changes_none_of_tenant_B_subscriptions()
    {
        var storeA = Subscriptions(fixture.ConnectionString, _tenantA);
        var storeB = Subscriptions(fixture.ConnectionString, _tenantB);
        var ownedByA = StorageContractTests.NewSubscription();
        var ownedByB = StorageContractTests.NewSubscription();
        await storeA.CreateAsync(ownedByA, Ct);
        await storeB.CreateAsync(ownedByB, Ct);
        (await new PostgresInboxStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(_tenantB, "hookr")))
            .AcceptAsync(StorageContractTests.NewEvent(), [ownedByB.Id], Ct)).ShouldBe(AcceptResult.Accepted);

        (await storeA.ListAsync(ownedByB.Source, Ct)).Select(s => s.Id).ShouldBe([ownedByA.Id]);
        (await storeA.ListAllAsync(Ct)).Select(s => s.Id).ShouldBe([ownedByA.Id]);
        (await storeA.GetAsync(ownedByB.Id, Ct)).ShouldBeNull();
        (await storeA.UpdateAsync(ownedByB with { Paused = true }, Ct)).ShouldBeFalse();
        (await storeA.DeleteAsync(ownedByB.Id, Ct)).ShouldBeFalse();

        // Again with no tenant in the statements, so the policy is the only thing that keeps tenant B's row out.
        await using (var context = new HookRDbContext(fixture.Options()))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            await TenantScope.SetAsync(context, _tenantA, Ct);
            (await context.Subscriptions.Select(s => s.Id).ToListAsync(Ct)).ShouldBe([ownedByA.Id]);
            (await context.Database.ExecuteSqlAsync($"UPDATE subscriptions SET paused = true, deleted_at = now()", Ct)).ShouldBe(1);
            await transaction.CommitAsync(Ct);
        }

        (await storeB.GetAsync(ownedByB.Id, Ct)).ShouldNotBeNull().Paused.ShouldBeFalse();
        (await MigratorCountAsync("SELECT count(*) FROM outbox_deliveries WHERE tenant_id = @b AND state = 'Pending'")).ShouldBe(1);
    }

    [Fact]
    public async Task Tenant_A_replays_none_of_tenant_B_events()
    {
        await SeedAsync(_tenantA, events: 1);
        await SeedAsync(_tenantB, events: 2);
        var ownedByA = StorageContractTests.NewSubscription();
        var ownedByB = StorageContractTests.NewSubscription();
        await Subscriptions(fixture.ConnectionString, _tenantA).CreateAsync(ownedByA, Ct);
        await Subscriptions(fixture.ConnectionString, _tenantB).CreateAsync(ownedByB, Ct);
        var store = new PostgresFilteredReplayStore(new Factory(fixture.Options()), new SingleTenantDatabaseResolver(new TenantDatabase(_tenantA, "hookr")));
        var everything = new ReplayFilter(DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue);

        (await store.ReplayAsync(everything, Guid.CreateVersion7(), 100, Ct)).Count.ShouldBe(2, "tenant A's one event went to two subscriptions");
        (await store.ReplayAsync(everything with { SubscriptionId = ownedByA.Id }, Guid.CreateVersion7(), 100, Ct)).Count.ShouldBe(1);
        (await store.ReplayAsync(everything with { SubscriptionId = ownedByB.Id }, Guid.CreateVersion7(), 100, Ct)).Status
            .ShouldBe(FilteredReplayStatus.SubscriptionNotFound);

        (await MigratorCountAsync("SELECT count(*) FROM outbox_deliveries WHERE tenant_id = @a AND replay_id IS NOT NULL")).ShouldBe(3);
        (await MigratorCountAsync("SELECT count(*) FROM outbox_deliveries WHERE tenant_id = @b AND replay_id IS NOT NULL")).ShouldBe(0);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PostgresSubscriptionStore Subscriptions(string connectionString, string tenantId) => new(
        new Factory(PostgresFixture.OptionsFor(connectionString)),
        new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));

    private async Task SeedAsync(string tenantId, int events)
    {
        for (var i = 0; i < events; i++)
        {
            await AcceptAsync(fixture.ConnectionString, tenantId, subscriptions: 2);
        }
    }

    private static async Task AcceptAsync(string connectionString, string tenantId, int subscriptions)
    {
        var store = new PostgresInboxStore(
            new Factory(PostgresFixture.OptionsFor(connectionString)),
            new SingleTenantDatabaseResolver(new TenantDatabase(tenantId, "hookr")));
        var ids = await StorageContractTests.NewSubscriptionsAsync(Subscriptions(connectionString, tenantId), subscriptions);

        (await store.AcceptAsync(StorageContractTests.NewEvent(), ids, Ct)).ShouldBe(AcceptResult.Accepted);
    }

    // Reads every row the tenant can see, with no tenant filter in the query.
    private static async Task<(List<string> Inbox, List<string> Outbox)> ReadAllAsync(string connectionString, string tenantId)
    {
        await using var context = new HookRDbContext(PostgresFixture.OptionsFor(connectionString));
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        await TenantScope.SetAsync(context, tenantId, Ct);

        var inbox = await context.InboxEvents.Select(e => e.TenantId).ToListAsync(Ct);
        var outbox = await context.OutboxDeliveries.Select(d => d.TenantId).ToListAsync(Ct);
        await transaction.CommitAsync(Ct);
        return (inbox, outbox);
    }

    // Updates every outbox row the tenant can see, with no tenant filter in the statement.
    private static async Task<int> TouchOutboxAsync(string connectionString, string tenantId, string marker = "touched")
    {
        await using var context = new HookRDbContext(PostgresFixture.OptionsFor(connectionString));
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        await TenantScope.SetAsync(context, tenantId, Ct);

        // Rows are locked in id order before they change. A plain UPDATE locks rows in scan order, which differs
        // between concurrent transactions for the same tenant, and two of them deadlocked in CI (40P01, PR 24).
        // Still no WHERE on tenant: the policy is the only thing that keeps the other tenant's rows out.
        var changed = await context.Database.ExecuteSqlAsync(
            $"""
            UPDATE outbox_deliveries SET last_error_code = {marker}
            WHERE id IN (SELECT id FROM outbox_deliveries WHERE state = 'Pending' ORDER BY id FOR UPDATE)
            """,
            Ct);
        await transaction.CommitAsync(Ct);
        return changed;
    }

    private async Task<long> MigratorCountAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.MigratorConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("a", _tenantA);
        command.Parameters.AddWithValue("b", _tenantB);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed class Factory(DbContextOptions<HookRDbContext> options) : IDbContextFactory<HookRDbContext>
    {
        public HookRDbContext CreateDbContext() => new(options);
    }
}

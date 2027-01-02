// HookR's container: the composition root and nothing else (CLAUDE.md, Architecture boundaries).
using HookR.AspNetCore;
using HookR.Core.Delivery;
using HookR.Core.Storage;
using HookR.Sinks.Aws;
using HookR.Sinks.Http;
using HookR.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// The dispatcher polls every second, and EF Core logs each statement at Information; a failed one still logs as an error.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);

builder.Services.AddHookRIngest(builder.Configuration);
builder.Services.AddHookRAdmin(builder.Configuration);
builder.Services.AddHookRSubscriptionFile(builder.Configuration);

// Delivery. Each destination kind this host serves adds one IDestinationSink; in-process handlers add themselves by
// name with AddHookRHandler.
builder.Services.AddHookRDispatcher(builder.Configuration);
builder.Services.AddHookRDeadLetterMonitor(builder.Configuration);
builder.Services.AddSingleton<IDeliverySink, DestinationRouter>();
builder.Services.AddSingleton<DestinationSinkCatalog>();
builder.Services.AddSingleton<IDestinationSink, HandlerSink>();
builder.Services.AddHookRAwsSinks();
builder.Services.AddHookROutboundSecrets(builder.Configuration);
builder.Services.AddHookRHttpSink().Configure<IConfiguration>((options, configuration) =>
{
    configuration.GetSection(HttpDestinationOptions.SectionName).Bind(options);

    // So startup can refuse an allowlist entry that would let a delivery reach HookR's own database. Npgsql takes several
    // servers, separated by commas. One that starts with / or @ is a local socket, with no address to compare. With no
    // other server named, startup refuses any list, because the same database may also answer on a port.
    var database = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("HookR"));
    var servers = (database.Host ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (var server in servers.Where(server => server[0] is not ('/' or '@')))
    {
        options.ProtectDatabase(server, database.Port);
    }
});

// Storage. The connection string is read when the first context is created, so a test host can supply it; it must
// name the hookr_app role (ADR 0004). Supply it from the environment (ConnectionStrings__HookR), never a committed file.
builder.Services.AddDbContextFactory<HookRDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("HookR")
        ?? throw new InvalidOperationException("ConnectionStrings:HookR is not set.")));
builder.Services.AddSingleton<ITenantDatabaseResolver>(services => new SingleTenantDatabaseResolver(
    new TenantDatabase(services.GetRequiredService<IConfiguration>()["HookR:TenantId"] ?? "default", "HookR")));
builder.Services.AddSingleton<IInboxStore, PostgresInboxStore>();
builder.Services.AddSingleton<IOutboxStore, PostgresOutboxStore>();
builder.Services.AddSingleton<IDeliveryContentReader, PostgresDeliveryContentReader>();
builder.Services.AddSingleton<ISubscriptionStore, PostgresSubscriptionStore>();
builder.Services.AddSingleton<ISubscriptionReader>(services => services.GetRequiredService<ISubscriptionStore>());
builder.Services.AddSingleton<ICardDataRejectionStore, PostgresCardDataRejectionStore>();
builder.Services.AddSingleton<IDeliveryRecoveryStore, PostgresDeliveryRecoveryStore>();
builder.Services.AddSingleton<IFilteredReplayStore, PostgresFilteredReplayStore>();
builder.Services.AddSingleton<IOutboxSweepStore, PostgresOutboxSweepStore>();

var app = builder.Build();
app.UseExceptionHandler(); // unhandled errors become Problem Details, with no exception detail
app.UseAuthentication();
app.UseAuthorization();
app.MapWebhooks();
app.MapHookRAdmin();
await app.RunAsync().ConfigureAwait(false);

/// <summary>The entry point, public so integration tests can host it with <c>WebApplicationFactory</c>.</summary>
public partial class Program;

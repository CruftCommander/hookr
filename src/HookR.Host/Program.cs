// HookR's container: the composition root and nothing else (CLAUDE.md, Architecture boundaries).
using HookR.AspNetCore;
using HookR.Core.Storage;
using HookR.Storage.Postgres;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHookRIngest(builder.Configuration);

// Storage. The connection string is read when the first context is created, so a test host can supply it; it must
// name the hookr_app role (ADR 0004). Supply it from the environment (ConnectionStrings__HookR), never a committed file.
builder.Services.AddDbContextFactory<HookRDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<IConfiguration>().GetConnectionString("HookR")
        ?? throw new InvalidOperationException("ConnectionStrings:HookR is not set.")));
builder.Services.AddSingleton<ITenantDatabaseResolver>(services => new SingleTenantDatabaseResolver(
    new TenantDatabase(services.GetRequiredService<IConfiguration>()["HookR:TenantId"] ?? "default", "HookR")));
builder.Services.AddSingleton<IInboxStore, PostgresInboxStore>();

var app = builder.Build();
app.MapWebhooks();
await app.RunAsync().ConfigureAwait(false);

/// <summary>The entry point, public so integration tests can host it with <c>WebApplicationFactory</c>.</summary>
public partial class Program;

using HookR.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace HookR.Storage.Tests;

/// <summary>One PostgreSQL container per test class, migrated once. Credentials are Testcontainers' generated defaults.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17.12-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    public DbContextOptions<HookRDbContext> Options(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors) =>
        OptionsFor(ConnectionString, interceptors);

    public static DbContextOptions<HookRDbContext> OptionsFor(
        string connectionString,
        params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<HookRDbContext>().UseNpgsql(connectionString).AddInterceptors(interceptors).Options;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);
        await using var context = new HookRDbContext(Options());
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

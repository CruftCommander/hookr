using HookR.Storage.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Testcontainers.MsSql;

namespace HookR.Storage.Tests;

/// <summary>
/// One SQL Server container per test class, with a <c>hookr</c> database migrated once. Credentials are Testcontainers'
/// generated defaults.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04").Build();

    /// <summary>The server's <c>master</c> database, for creating throwaway databases.</summary>
    public string ServerConnectionString => _container.GetConnectionString();

    public string ConnectionString => WithDatabase("hookr");

    public string WithDatabase(string database) =>
        new SqlConnectionStringBuilder(ServerConnectionString) { InitialCatalog = database }.ConnectionString;

    public DbContextOptions<HookRDbContext> Options(params IInterceptor[] interceptors) =>
        OptionsFor(ConnectionString, interceptors);

    public static DbContextOptions<HookRDbContext> OptionsFor(string connectionString, params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<HookRDbContext>().UseSqlServer(connectionString).AddInterceptors(interceptors).Options;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);
        await using var context = new HookRDbContext(Options());
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}

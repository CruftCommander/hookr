using System.Security.Cryptography;
using HookR.Storage.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Testcontainers.PostgreSql;

namespace HookR.Storage.Tests;

/// <summary>
/// One PostgreSQL container per test class, set up as a deployment would be (ADR 0004): create-roles.sql runs as the
/// superuser, migrations run as hookr_migrator, and the stores connect as hookr_app. Role passwords are generated per
/// run and never leave the process; the superuser credentials are Testcontainers' generated defaults.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string MigratorRole = "hookr_migrator";
    public const string AppRole = "hookr_app";

    private static readonly string RolesScript = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Roles", "create-roles.sql"));

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17.12-alpine").Build();
    private readonly string _migratorPassword = NewPassword();
    private readonly string _appPassword = NewPassword();

    /// <summary>The container's superuser, for creating databases and running create-roles.sql.</summary>
    public string AdminConnectionString => _container.GetConnectionString();

    /// <summary>The service's login, as the stores use it.</summary>
    public string ConnectionString => As(AppRole, _appPassword);

    public string MigratorConnectionString => As(MigratorRole, _migratorPassword);

    public DbContextOptions<HookRDbContext> Options(params IInterceptor[] interceptors) => OptionsFor(ConnectionString, interceptors);

    public DbContextOptions<HookRDbContext> MigratorOptions() => OptionsFor(MigratorConnectionString);

    public static DbContextOptions<HookRDbContext> OptionsFor(string connectionString, params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<HookRDbContext>().UseNpgsql(connectionString).AddInterceptors(interceptors).Options;

    /// <summary>A connection string for a role, on the default database or the one named.</summary>
    public string As(string role, string password, string? database = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString) { Username = role, Password = password };
        if (database is not null)
        {
            builder.Database = database;
        }

        return builder.ConnectionString;
    }

    public string MigratorFor(string database) => As(MigratorRole, _migratorPassword, database);

    /// <summary>Runs create-roles.sql as the superuser on the given database (the default one when null).</summary>
    public async Task CreateRolesAsync(string? database, CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(AdminConnectionString);
        if (database is not null)
        {
            builder.Database = database;
        }

        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var settings = new NpgsqlCommand(
            "SELECT set_config('hookr.migrator_password', @migrator, false), set_config('hookr.app_password', @app, false)",
            connection))
        {
            settings.Parameters.AddWithValue("migrator", _migratorPassword);
            settings.Parameters.AddWithValue("app", _appPassword);
            await settings.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var script = new NpgsqlCommand(RolesScript, connection);
        await script.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _container.StartAsync(ct);
        await CreateRolesAsync(database: null, ct);
        await using var context = new HookRDbContext(MigratorOptions());
        await context.Database.MigrateAsync(ct);
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    private static string NewPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}

using Npgsql;
using Shouldly;

namespace HookR.Storage.Tests;

/// <summary>
/// The app role is bound by the database, not by the code (card M3b-01, ADR 0004): it owns nothing, runs no DDL, and
/// cannot switch row-level security off.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresRoleTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static readonly string[] HookRTables = ["card_data_rejections", "destination_health", "inbox_events", "outbox_deliveries", "subject_keys", "subscriptions"];

    [Fact]
    public async Task The_app_role_cannot_alter_a_table()
    {
        await using var app = await OpenAsync(fixture.ConnectionString);

        var error = await Should.ThrowAsync<PostgresException>(
            () => ExecuteAsync(app, "ALTER TABLE inbox_events ADD COLUMN probe integer"));

        error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task The_app_role_owns_no_HookR_table_and_the_migrator_owns_them_all()
    {
        await using var admin = await OpenAsync(fixture.AdminConnectionString);

        var owners = await QueryAsync(admin, "SELECT tablename || ':' || tableowner FROM pg_tables WHERE schemaname = 'public' ORDER BY 1");

        owners.ShouldBe(["__EFMigrationsHistory:hookr_migrator", .. HookRTables.Select(t => $"{t}:hookr_migrator")]);
        (await QueryAsync(admin, "SELECT count(*)::text FROM pg_class WHERE relowner = 'hookr_app'::regrole")).ShouldBe(["0"]);
    }

    [Fact]
    public async Task The_roles_have_the_attributes_ADR_0004_names()
    {
        await using var admin = await OpenAsync(fixture.AdminConnectionString);

        var roles = await QueryAsync(admin, """
            SELECT rolname || ':' || rolbypassrls || ':' || rolsuper || ':' || rolcreaterole || ':' || rolcreatedb
            FROM pg_roles WHERE rolname IN ('hookr_app', 'hookr_migrator') ORDER BY 1
            """);

        roles.ShouldBe(["hookr_app:false:false:false:false", "hookr_migrator:true:false:false:false"]);
    }

    [Fact]
    public async Task The_app_role_cannot_turn_row_level_security_off_to_bypass_a_policy()
    {
        // M3b-02 adds the HookR policies; until then a probe table with a forced deny-all policy stands in for them.
        var table = $"rls_probe_{Guid.NewGuid():N}";
        await using var migrator = await OpenAsync(fixture.MigratorConnectionString);
        await ExecuteAsync(migrator, $"""
            CREATE TABLE {table} (id integer);
            INSERT INTO {table} VALUES (1);
            ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
            CREATE POLICY deny_all ON {table} USING (false);
            GRANT SELECT ON {table} TO hookr_app;
            """);

        try
        {
            await using var app = await OpenAsync(fixture.ConnectionString);
            (await QueryAsync(app, $"SELECT id::text FROM {table}")).ShouldBeEmpty();

            await ExecuteAsync(app, "SET row_security = off");
            var error = await Should.ThrowAsync<PostgresException>(() => QueryAsync(app, $"SELECT id::text FROM {table}"));

            // "query would be affected by row-level security policy": the setting can only make a query fail, never widen it.
            error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
        }
        finally
        {
            await ExecuteAsync(migrator, $"DROP TABLE {table}");
        }
    }

    [Fact]
    public async Task The_app_role_cannot_read_the_migration_history_or_delete_rows()
    {
        await using var app = await OpenAsync(fixture.ConnectionString);

        foreach (var sql in new[] { "SELECT count(*)::text FROM \"__EFMigrationsHistory\"", "DELETE FROM inbox_events" })
        {
            var error = await Should.ThrowAsync<PostgresException>(() => QueryAsync(app, sql));
            error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege, sql);
        }
    }

    [Fact]
    public async Task create_roles_refuses_to_run_without_both_passwords()
    {
        await using var admin = await OpenAsync(fixture.AdminConnectionString);
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Roles", "create-roles.sql"), Ct);

        var error = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(admin, script));

        error.MessageText.ShouldContain("hookr.migrator_password");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<string>> QueryAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }
}

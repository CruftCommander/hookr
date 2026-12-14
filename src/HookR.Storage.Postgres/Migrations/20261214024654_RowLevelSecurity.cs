using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.Postgres.Migrations
{
    /// <summary>
    /// PostgreSQL row-level security (card M3b-02, ADR 0004). Every HookR table enables and forces it, and one policy
    /// per table matches rows whose tenant_id equals the transaction's hookr.tenant_id, for reads (USING) and writes
    /// (WITH CHECK). An unset or empty setting is NULL, so it matches nothing. hookr_migrator has BYPASSRLS; hookr_app
    /// is bound.
    /// </summary>
    public partial class RowLevelSecurity : Migration
    {
        private static readonly string[] Tables = ["inbox_events", "outbox_deliveries", "card_data_rejections"];

        // nullif: once a session has used hookr.tenant_id, an unset value reads as '' rather than NULL.
        private const string TenantMatches = "tenant_id = nullif(current_setting('hookr.tenant_id', true), '')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
            {
                migrationBuilder.Sql($"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE {table} FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"CREATE POLICY tenant_isolation ON {table} USING ({TenantMatches}) WITH CHECK ({TenantMatches});");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var table in Tables)
            {
                migrationBuilder.Sql($"DROP POLICY tenant_isolation ON {table};");
                migrationBuilder.Sql($"ALTER TABLE {table} NO FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE {table} DISABLE ROW LEVEL SECURITY;");
            }
        }
    }
}

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.Postgres.Migrations
{
    /// <summary>
    /// Grants hookr_app only what the stores need (ADR 0004): no DELETE, no DDL, and nothing on the migration history.
    /// Expand-only. The roles come from Roles/create-roles.sql, which runs before the first migration.
    /// </summary>
    public partial class AppRoleGrants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("GRANT SELECT, INSERT ON inbox_events TO hookr_app;");
            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON outbox_deliveries TO hookr_app;");
            migrationBuilder.Sql("GRANT SELECT, INSERT ON card_data_rejections TO hookr_app;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("REVOKE ALL ON card_data_rejections FROM hookr_app;");
            migrationBuilder.Sql("REVOKE ALL ON outbox_deliveries FROM hookr_app;");
            migrationBuilder.Sql("REVOKE ALL ON inbox_events FROM hookr_app;");
        }
    }
}

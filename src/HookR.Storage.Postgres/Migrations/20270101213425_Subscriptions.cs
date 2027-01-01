using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.Postgres.Migrations
{
    /// <summary>
    /// The subscriptions table (card P-05, ADR 0008) and the outbox's foreign key to it. <c>signing_secret_refs</c> holds
    /// names, never a secret. hookr_app may SELECT, INSERT, and UPDATE, and the table gets the same row-level security as
    /// every other HookR table (ADR 0004). Expand-only.
    /// </summary>
    public partial class Subscriptions : Migration
    {
        // nullif: once a session has used hookr.tenant_id, an unset value reads as '' rather than NULL.
        private const string TenantMatches = "tenant_id = nullif(current_setting('hookr.tenant_id', true), '')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "subscriptions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    event_type_patterns = table.Column<string>(type: "jsonb", nullable: false),
                    attribute_filter = table.Column<string>(type: "jsonb", nullable: true),
                    destination = table.Column<string>(type: "jsonb", nullable: false),
                    destination_key = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    max_attempts = table.Column<int>(type: "integer", nullable: false),
                    max_age = table.Column<TimeSpan>(type: "interval", nullable: false),
                    paused = table.Column<bool>(type: "boolean", nullable: false),
                    signing_secret_refs = table.Column<string>(type: "jsonb", nullable: true),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subscriptions", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_subscriptions_source",
                table: "subscriptions",
                columns: new[] { "tenant_id", "source" },
                filter: "deleted_at IS NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_outbox_deliveries_subscriptions",
                table: "outbox_deliveries",
                column: "subscription_id",
                principalTable: "subscriptions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON subscriptions TO hookr_app;");
            migrationBuilder.Sql("ALTER TABLE subscriptions ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subscriptions FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql($"CREATE POLICY tenant_isolation ON subscriptions USING ({TenantMatches}) WITH CHECK ({TenantMatches});");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_outbox_deliveries_subscriptions",
                table: "outbox_deliveries");

            migrationBuilder.DropTable(
                name: "subscriptions");
        }
    }
}

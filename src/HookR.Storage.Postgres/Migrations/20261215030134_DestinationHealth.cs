using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.Postgres.Migrations
{
    /// <summary>
    /// The circuit breaker's table (card M4-04): one row per tenant and destination, holding the circuit state, its
    /// generation, the half-open probe lease, and the outcome window; <c>max_concurrency</c> is for the bulkhead (M4-05).
    /// hookr_app may SELECT, INSERT, and UPDATE, and the table gets the same row-level security as every other HookR
    /// table (ADR 0004). Expand-only.
    /// </summary>
    public partial class DestinationHealth : Migration
    {
        // nullif: once a session has used hookr.tenant_id, an unset value reads as '' rather than NULL.
        private const string TenantMatches = "tenant_id = nullif(current_setting('hookr.tenant_id', true), '')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "destination_health",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    destination_key = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    circuit_state = table.Column<string>(type: "character varying(16)", unicode: false, maxLength: 16, nullable: false),
                    open_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    probe_lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    window_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    window_successes = table.Column<int>(type: "integer", nullable: false),
                    window_failures = table.Column<int>(type: "integer", nullable: false),
                    max_concurrency = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_destination_health", x => new { x.tenant_id, x.destination_key });
                    table.CheckConstraint("ck_destination_health_state", "circuit_state IN ('Closed', 'Open', 'HalfOpen')");
                });

            migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON destination_health TO hookr_app;");
            migrationBuilder.Sql("ALTER TABLE destination_health ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE destination_health FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql($"CREATE POLICY tenant_isolation ON destination_health USING ({TenantMatches}) WITH CHECK ({TenantMatches});");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "destination_health");
        }
    }
}

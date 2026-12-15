using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.SqlServer.Migrations
{
    /// <summary>
    /// The circuit breaker's table (card M4-04): one row per tenant and destination, holding the circuit state, its
    /// generation, the half-open probe lease, and the outcome window; <c>max_concurrency</c> is for the bulkhead (M4-05).
    /// The key is nonclustered (it can pass the 900-byte clustered limit) and the table clusters on the tenant.
    /// Expand-only.
    /// </summary>
    public partial class DestinationHealth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "destination_health",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    destination_key = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    circuit_state = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    open_until = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: true),
                    generation = table.Column<long>(type: "bigint", nullable: false),
                    probe_lease_expires_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: true),
                    window_started_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false),
                    window_successes = table.Column<int>(type: "int", nullable: false),
                    window_failures = table.Column<int>(type: "int", nullable: false),
                    max_concurrency = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_destination_health", x => new { x.tenant_id, x.destination_key })
                        .Annotation("SqlServer:Clustered", false);
                    table.CheckConstraint("ck_destination_health_state", "[circuit_state] IN ('Closed', 'Open', 'HalfOpen')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_destination_health_tenant",
                table: "destination_health",
                column: "tenant_id")
                .Annotation("SqlServer:Clustered", true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "destination_health");
        }
    }
}

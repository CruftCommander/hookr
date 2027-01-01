using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.SqlServer.Migrations
{
    /// <summary>
    /// The subscriptions table (card P-05, ADR 0008) and the outbox's foreign key to it. <c>signing_secret_refs</c> holds
    /// names, never a secret. Expand-only.
    /// </summary>
    public partial class Subscriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "subscriptions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    tenant_id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    source = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    event_type_patterns = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    attribute_filter = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    destination = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    destination_key = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    max_attempts = table.Column<int>(type: "int", nullable: false),
                    max_age = table.Column<long>(type: "bigint", nullable: false),
                    paused = table.Column<bool>(type: "bit", nullable: false),
                    signing_secret_refs = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    deleted_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subscriptions", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_subscriptions_source",
                table: "subscriptions",
                columns: new[] { "tenant_id", "source" },
                filter: "[deleted_at] IS NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_outbox_deliveries_subscriptions",
                table: "outbox_deliveries",
                column: "subscription_id",
                principalTable: "subscriptions",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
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

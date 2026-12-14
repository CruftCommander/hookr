using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.Postgres.Migrations
{
    /// <summary>
    /// The second dedup key (card M3c-02, ADR 0005): a nullable secondary_dedup_key and a unique index on it, filtered
    /// to rows that have one. GitHub and Shopify store their body hash here, because their signature does not cover the
    /// delivery id. An expand step: existing rows get null and are outside the index.
    /// </summary>
    public partial class SecondaryDedupKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "secondary_dedup_key",
                table: "inbox_events",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ux_inbox_events_dedup_secondary",
                table: "inbox_events",
                columns: new[] { "tenant_id", "source", "secondary_dedup_key" },
                unique: true,
                filter: "secondary_dedup_key IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_inbox_events_dedup_secondary",
                table: "inbox_events");

            migrationBuilder.DropColumn(
                name: "secondary_dedup_key",
                table: "inbox_events");
        }
    }
}

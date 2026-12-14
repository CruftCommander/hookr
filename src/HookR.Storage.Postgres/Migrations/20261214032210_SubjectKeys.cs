using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.Postgres.Migrations
{
    /// <summary>
    /// The erasure index (card M3c-03, ADR 0006): subject_keys holds an HMAC of each subject key and its key version,
    /// never the value. hookr_app may SELECT and INSERT, and the table gets the same row-level security as every other
    /// HookR table (ADR 0004). Expand-only.
    /// </summary>
    public partial class SubjectKeys : Migration
    {
        // nullif: once a session has used hookr.tenant_id, an unset value reads as '' rather than NULL.
        private const string TenantMatches = "tenant_id = nullif(current_setting('hookr.tenant_id', true), '')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "subject_keys",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    inbox_event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key_hmac = table.Column<byte[]>(type: "bytea", nullable: false),
                    key_version = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subject_keys", x => x.id);
                    table.ForeignKey(
                        name: "fk_subject_keys_inbox_events",
                        column: x => x.inbox_event_id,
                        principalTable: "inbox_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_subject_keys_hmac",
                table: "subject_keys",
                columns: new[] { "tenant_id", "key_hmac" });

            migrationBuilder.CreateIndex(
                name: "ix_subject_keys_inbox_event_fk",
                table: "subject_keys",
                column: "inbox_event_id");

            migrationBuilder.Sql("GRANT SELECT, INSERT ON subject_keys TO hookr_app;");
            migrationBuilder.Sql("ALTER TABLE subject_keys ENABLE ROW LEVEL SECURITY;");
            migrationBuilder.Sql("ALTER TABLE subject_keys FORCE ROW LEVEL SECURITY;");
            migrationBuilder.Sql($"CREATE POLICY tenant_isolation ON subject_keys USING ({TenantMatches}) WITH CHECK ({TenantMatches});");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "subject_keys");
        }
    }
}

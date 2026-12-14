using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.SqlServer.Migrations
{
    /// <summary>
    /// The erasure index (card M3c-03, ADR 0006): subject_keys holds an HMAC of each subject key and its key version,
    /// never the value. Clustered on tenant and creation time, like the inbox. Expand-only.
    /// </summary>
    public partial class SubjectKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "subject_keys",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    tenant_id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    inbox_event_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    key_hmac = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    key_version = table.Column<int>(type: "int", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false, defaultValueSql: "CAST(SYSUTCDATETIME() AS datetimeoffset(6))")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_subject_keys", x => x.id)
                        .Annotation("SqlServer:Clustered", false);
                    table.ForeignKey(
                        name: "fk_subject_keys_inbox_events",
                        column: x => x.inbox_event_id,
                        principalTable: "inbox_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_subject_keys_created",
                table: "subject_keys",
                columns: new[] { "tenant_id", "created_at" })
                .Annotation("SqlServer:Clustered", true);

            migrationBuilder.CreateIndex(
                name: "ix_subject_keys_hmac",
                table: "subject_keys",
                columns: new[] { "tenant_id", "key_hmac" });

            migrationBuilder.CreateIndex(
                name: "ix_subject_keys_inbox_event_fk",
                table: "subject_keys",
                column: "inbox_event_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "subject_keys");
        }
    }
}

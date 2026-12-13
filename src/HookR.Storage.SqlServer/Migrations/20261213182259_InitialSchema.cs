using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookR.Storage.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class InitialSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "card_data_rejections",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    tenant_id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    source = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    event_id = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    dedup_key = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    matched_field_path = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    reason_code = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                    rejected_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_card_data_rejections", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inbox_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    tenant_id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    source = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    dedup_key = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    body_sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false),
                    envelope_version = table.Column<int>(type: "int", nullable: false),
                    ce_type = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ce_subject = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ce_time = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false),
                    ce_datacontenttype = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ce_extensions = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    payload = table.Column<byte[]>(type: "varbinary(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inbox_events", x => x.id)
                        .Annotation("SqlServer:Clustered", false);
                });

            migrationBuilder.CreateTable(
                name: "outbox_deliveries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    tenant_id = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    inbox_event_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    subscription_id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    state = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    attempt_count = table.Column<int>(type: "int", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false, defaultValueSql: "CAST(SYSUTCDATETIME() AS datetimeoffset(6))"),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: true),
                    claim_token = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    idempotency_key = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    replay_id = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false, defaultValueSql: "CAST(SYSUTCDATETIME() AS datetimeoffset(6))"),
                    updated_at = table.Column<DateTimeOffset>(type: "datetimeoffset(6)", precision: 6, nullable: false, defaultValueSql: "CAST(SYSUTCDATETIME() AS datetimeoffset(6))"),
                    last_error_code = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_deliveries", x => x.id)
                        .Annotation("SqlServer:Clustered", false);
                    table.CheckConstraint("ck_outbox_deliveries_state", "[state] IN ('Pending', 'Leased', 'Delivered', 'Retrying', 'DeadLettered', 'Cancelled', 'Erased')");
                    table.ForeignKey(
                        name: "fk_outbox_deliveries_inbox_events",
                        column: x => x.inbox_event_id,
                        principalTable: "inbox_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_card_data_rejections_at",
                table: "card_data_rejections",
                columns: new[] { "tenant_id", "rejected_at" });

            migrationBuilder.CreateIndex(
                name: "ix_inbox_events_received",
                table: "inbox_events",
                columns: new[] { "tenant_id", "received_at" })
                .Annotation("SqlServer:Clustered", true);

            migrationBuilder.CreateIndex(
                name: "ix_inbox_events_type",
                table: "inbox_events",
                columns: new[] { "tenant_id", "source", "ce_type", "received_at" });

            migrationBuilder.CreateIndex(
                name: "ux_inbox_events_dedup",
                table: "inbox_events",
                columns: new[] { "tenant_id", "source", "dedup_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_deliveries_created",
                table: "outbox_deliveries",
                columns: new[] { "tenant_id", "created_at" })
                .Annotation("SqlServer:Clustered", true);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_deliveries_due",
                table: "outbox_deliveries",
                columns: new[] { "tenant_id", "next_attempt_at" },
                filter: "[state] IN ('Pending', 'Retrying')");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_deliveries_event",
                table: "outbox_deliveries",
                columns: new[] { "tenant_id", "inbox_event_id" });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_deliveries_inbox_event_fk",
                table: "outbox_deliveries",
                column: "inbox_event_id");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_deliveries_leased",
                table: "outbox_deliveries",
                columns: new[] { "tenant_id", "lease_expires_at" },
                filter: "[state] = 'Leased'");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_deliveries_subscription_state",
                table: "outbox_deliveries",
                columns: new[] { "tenant_id", "subscription_id", "state" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "card_data_rejections");

            migrationBuilder.DropTable(
                name: "outbox_deliveries");

            migrationBuilder.DropTable(
                name: "inbox_events");
        }
    }
}

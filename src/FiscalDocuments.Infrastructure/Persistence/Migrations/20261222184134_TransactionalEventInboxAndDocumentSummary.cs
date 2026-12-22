using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FiscalDocuments.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TransactionalEventInboxAndDocumentSummary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "fiscal_document_inbox",
                columns: table => new
                {
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    document_type = table.Column<int>(type: "integer", nullable: false),
                    event_version = table.Column<int>(type: "integer", nullable: false),
                    occurred_at_utc_ticks = table.Column<long>(type: "bigint", nullable: false),
                    payload_fingerprint = table.Column<byte[]>(type: "bytea", nullable: false),
                    processed_at_utc_ticks = table.Column<long>(type: "bigint", nullable: false),
                    outcome = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fiscal_document_inbox", x => x.event_id);
                    table.CheckConstraint("ck_fiscal_document_inbox_document_type", "document_type IN (1, 2, 3)");
                    table.CheckConstraint("ck_fiscal_document_inbox_event_version", "event_version > 0");
                    table.CheckConstraint("ck_fiscal_document_inbox_fingerprint", "octet_length(payload_fingerprint) = 32");
                    table.CheckConstraint("ck_fiscal_document_inbox_ids", "event_id <> '00000000-0000-0000-0000-000000000000'::uuid\nAND document_id <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("ck_fiscal_document_inbox_outcome", "outcome IN (1, 2)");
                    table.CheckConstraint("ck_fiscal_document_inbox_timestamps", "occurred_at_utc_ticks BETWEEN 1 AND 3155378975999999999\nAND processed_at_utc_ticks BETWEEN 1 AND 3155378975999999999");
                });

            migrationBuilder.CreateTable(
                name: "fiscal_document_summaries",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_type = table.Column<int>(type: "integer", nullable: false),
                    issued_at_utc_ticks = table.Column<long>(type: "bigint", nullable: false),
                    issued_at_offset_minutes = table.Column<short>(type: "smallint", nullable: false),
                    total_amount = table.Column<decimal>(type: "numeric", nullable: false),
                    state_code = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: true, collation: "C")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fiscal_document_summaries", x => x.document_id);
                    table.CheckConstraint("ck_fiscal_document_summaries_document_type", "document_type IN (1, 2, 3)");
                    table.CheckConstraint("ck_fiscal_document_summaries_issued_at", "issued_at_utc_ticks BETWEEN 1 AND 3155378975999999999\nAND issued_at_offset_minutes BETWEEN -840 AND 840\nAND issued_at_utc_ticks + issued_at_offset_minutes::bigint * 600000000\n    BETWEEN 0 AND 3155378975999999999");
                    table.CheckConstraint("ck_fiscal_document_summaries_total_amount", "scale(total_amount) BETWEEN 0 AND 28\nAND abs(total_amount) * power(10::numeric, scale(total_amount))\n    <= 79228162514264337593543950335");
                    table.ForeignKey(
                        name: "fk_fiscal_document_summaries_document",
                        column: x => x.document_id,
                        principalTable: "fiscal_documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "fiscal_document_inbox");

            migrationBuilder.DropTable(
                name: "fiscal_document_summaries");
        }
    }
}

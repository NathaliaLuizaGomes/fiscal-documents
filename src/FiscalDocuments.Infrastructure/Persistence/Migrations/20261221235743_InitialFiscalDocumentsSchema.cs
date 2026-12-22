using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FiscalDocuments.Infrastructure.Persistence.Migrations
{
    public partial class InitialFiscalDocumentsSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "administrative_audits",
                columns: table => new
                {
                    audit_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    changed_by = table.Column<string>(type: "text", nullable: false),
                    changed_at_utc_ticks = table.Column<long>(type: "bigint", nullable: false),
                    changed_fields = table.Column<int[]>(type: "integer[]", nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_administrative_audits", x => x.audit_id);
                    table.CheckConstraint("ck_administrative_audits_changed_at", "changed_at_utc_ticks BETWEEN 1 AND 3155378975999999999");
                    table.CheckConstraint("ck_administrative_audits_ids", "audit_id <> '00000000-0000-0000-0000-000000000000'::uuid\nAND document_id <> '00000000-0000-0000-0000-000000000000'::uuid");
                });

            migrationBuilder.CreateTable(
                name: "fiscal_documents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_type = table.Column<int>(type: "integer", nullable: false),
                    fiscal_identity = table.Column<string>(type: "character varying(654)", maxLength: 654, nullable: false, collation: "C"),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                    issuer_tax_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                    recipient_tax_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true, collation: "C"),
                    state_code = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: true, collation: "C"),
                    issued_at_utc_ticks = table.Column<long>(type: "bigint", nullable: false),
                    issued_at_offset_minutes = table.Column<short>(type: "smallint", nullable: false),
                    total_amount = table.Column<decimal>(type: "numeric", nullable: true),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    created_at_utc_ticks = table.Column<long>(type: "bigint", nullable: false),
                    updated_at_utc_ticks = table.Column<long>(type: "bigint", nullable: true),
                    version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fiscal_documents", x => x.id);
                    table.CheckConstraint("ck_fiscal_documents_content_hash", "content_hash ~ '^[0-9a-f]{64}$'");
                    table.CheckConstraint("ck_fiscal_documents_document_type", "document_type IN (1, 2, 3)");
                    table.CheckConstraint("ck_fiscal_documents_id", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("ck_fiscal_documents_issued_at", "issued_at_utc_ticks BETWEEN 1 AND 3155378975999999999\nAND issued_at_offset_minutes BETWEEN -840 AND 840\nAND issued_at_utc_ticks + issued_at_offset_minutes::bigint * 600000000\n    BETWEEN 0 AND 3155378975999999999");
                    table.CheckConstraint("ck_fiscal_documents_timestamps", "created_at_utc_ticks BETWEEN 1 AND 3155378975999999999\nAND (updated_at_utc_ticks IS NULL OR\n    updated_at_utc_ticks > created_at_utc_ticks\n    AND updated_at_utc_ticks <= 3155378975999999999)");
                    table.CheckConstraint("ck_fiscal_documents_total_amount", "total_amount IS NULL OR (\n    scale(total_amount) BETWEEN 0 AND 28\n    AND abs(total_amount) * power(10::numeric, scale(total_amount)) <= 79228162514264337593543950335\n)");
                    table.CheckConstraint("ck_fiscal_documents_version", "version <> '00000000-0000-0000-0000-000000000000'::uuid");
                });

            migrationBuilder.CreateTable(
                name: "outbox_messages",
                columns: table => new
                {
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    event_version = table.Column<int>(type: "integer", nullable: false),
                    occurred_at_utc_ticks = table.Column<long>(type: "bigint", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    processed_at_utc_ticks = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_messages", x => x.event_id);
                    table.CheckConstraint("ck_outbox_messages_event_version", "event_version > 0");
                    table.CheckConstraint("ck_outbox_messages_ids", "event_id <> '00000000-0000-0000-0000-000000000000'::uuid\nAND document_id <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.CheckConstraint("ck_outbox_messages_timestamps", "occurred_at_utc_ticks BETWEEN 1 AND 3155378975999999999\nAND (processed_at_utc_ticks IS NULL OR\n    processed_at_utc_ticks BETWEEN 1 AND 3155378975999999999)");
                });

            migrationBuilder.CreateTable(
                name: "fiscal_document_contents",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "uuid", nullable: false),
                    original_content = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_fiscal_document_contents", x => x.document_id);
                    table.CheckConstraint("ck_fiscal_document_contents_nonempty", "octet_length(original_content) > 0");
                    table.ForeignKey(
                        name: "fk_fiscal_document_contents_document",
                        column: x => x.document_id,
                        principalTable: "fiscal_documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_administrative_audits_document_changed",
                table: "administrative_audits",
                columns: new[] { "document_id", "changed_at_utc_ticks" });

            migrationBuilder.CreateIndex(
                name: "ix_fiscal_documents_issued_id",
                table: "fiscal_documents",
                columns: new[] { "issued_at_utc_ticks", "id" },
                descending: new[] { true, false });

            migrationBuilder.CreateIndex(
                name: "ix_fiscal_documents_issuer",
                table: "fiscal_documents",
                column: "issuer_tax_id");

            migrationBuilder.CreateIndex(
                name: "ix_fiscal_documents_recipient",
                table: "fiscal_documents",
                column: "recipient_tax_id");

            migrationBuilder.CreateIndex(
                name: "ix_fiscal_documents_state",
                table: "fiscal_documents",
                column: "state_code");

            migrationBuilder.CreateIndex(
                name: "ux_fiscal_documents_content_hash",
                table: "fiscal_documents",
                column: "content_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_fiscal_documents_type_identity",
                table: "fiscal_documents",
                columns: new[] { "document_type", "fiscal_identity" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_pending",
                table: "outbox_messages",
                columns: new[] { "occurred_at_utc_ticks", "event_id" },
                filter: "processed_at_utc_ticks IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "administrative_audits");

            migrationBuilder.DropTable(
                name: "fiscal_document_contents");

            migrationBuilder.DropTable(
                name: "outbox_messages");

            migrationBuilder.DropTable(
                name: "fiscal_documents");
        }
    }
}

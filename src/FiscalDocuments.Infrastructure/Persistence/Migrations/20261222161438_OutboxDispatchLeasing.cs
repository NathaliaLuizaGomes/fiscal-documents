using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FiscalDocuments.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OutboxDispatchLeasing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbox_messages_pending",
                table: "outbox_messages");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_messages_timestamps",
                table: "outbox_messages");

            migrationBuilder.AddColumn<int>(
                name: "attempt_count",
                table: "outbox_messages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<short>(
                name: "last_failure_code",
                table: "outbox_messages",
                type: "smallint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "lease_expires_at_utc_ticks",
                table: "outbox_messages",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "lease_id",
                table: "outbox_messages",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "next_attempt_utc_ticks",
                table: "outbox_messages",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "terminal_at_utc_ticks",
                table: "outbox_messages",
                type: "bigint",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE outbox_messages
                SET next_attempt_utc_ticks = 1
                WHERE processed_at_utc_ticks IS NULL
                """);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_pending",
                table: "outbox_messages",
                columns: new[] { "next_attempt_utc_ticks", "occurred_at_utc_ticks", "event_id" },
                filter: "processed_at_utc_ticks IS NULL AND terminal_at_utc_ticks IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_messages_attempt_count",
                table: "outbox_messages",
                sql: "attempt_count >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_messages_dispatch_state",
                table: "outbox_messages",
                sql: "(processed_at_utc_ticks IS NOT NULL\n    AND terminal_at_utc_ticks IS NULL\n    AND lease_id IS NULL\n    AND lease_expires_at_utc_ticks IS NULL\n    AND next_attempt_utc_ticks IS NULL)\nOR\n(terminal_at_utc_ticks IS NOT NULL\n    AND processed_at_utc_ticks IS NULL\n    AND lease_id IS NULL\n    AND lease_expires_at_utc_ticks IS NULL\n    AND next_attempt_utc_ticks IS NULL\n    AND last_failure_code IS NOT NULL)\nOR\n(processed_at_utc_ticks IS NULL\n    AND terminal_at_utc_ticks IS NULL\n    AND next_attempt_utc_ticks IS NOT NULL\n    AND ((lease_id IS NULL AND lease_expires_at_utc_ticks IS NULL)\n        OR (lease_id IS NOT NULL\n            AND lease_id <> '00000000-0000-0000-0000-000000000000'::uuid\n            AND lease_expires_at_utc_ticks = next_attempt_utc_ticks)))");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_messages_failure_code",
                table: "outbox_messages",
                sql: "last_failure_code IS NULL OR last_failure_code IN (1, 2, 3, 4, 10, 11, 12, 13, 14, 15)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_messages_terminal_failure_code",
                table: "outbox_messages",
                sql: "terminal_at_utc_ticks IS NULL OR last_failure_code IN (1, 2, 3, 4)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_messages_timestamps",
                table: "outbox_messages",
                sql: "occurred_at_utc_ticks BETWEEN 1 AND 3155378975999999999\nAND (processed_at_utc_ticks IS NULL OR\n    processed_at_utc_ticks BETWEEN 1 AND 3155378975999999999)\nAND (next_attempt_utc_ticks IS NULL OR\n    next_attempt_utc_ticks BETWEEN 1 AND 3155378975999999999)\nAND (lease_expires_at_utc_ticks IS NULL OR\n    lease_expires_at_utc_ticks BETWEEN 1 AND 3155378975999999999)\nAND (terminal_at_utc_ticks IS NULL OR\n    terminal_at_utc_ticks BETWEEN 1 AND 3155378975999999999)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbox_messages_pending",
                table: "outbox_messages");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_messages_attempt_count",
                table: "outbox_messages");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_messages_dispatch_state",
                table: "outbox_messages");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_messages_failure_code",
                table: "outbox_messages");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_messages_terminal_failure_code",
                table: "outbox_messages");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_messages_timestamps",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "attempt_count",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "last_failure_code",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "lease_expires_at_utc_ticks",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "lease_id",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "next_attempt_utc_ticks",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "terminal_at_utc_ticks",
                table: "outbox_messages");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_pending",
                table: "outbox_messages",
                columns: new[] { "occurred_at_utc_ticks", "event_id" },
                filter: "processed_at_utc_ticks IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_messages_timestamps",
                table: "outbox_messages",
                sql: "occurred_at_utc_ticks BETWEEN 1 AND 3155378975999999999\nAND (processed_at_utc_ticks IS NULL OR\n    processed_at_utc_ticks BETWEEN 1 AND 3155378975999999999)");
        }
    }
}

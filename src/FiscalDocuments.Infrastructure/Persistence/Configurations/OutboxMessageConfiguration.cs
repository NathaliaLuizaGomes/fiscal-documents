using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FiscalDocuments.Infrastructure.Persistence.Configurations;

internal sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessageRecord>
{
    public void Configure(EntityTypeBuilder<OutboxMessageRecord> builder)
    {
        builder.ToTable("outbox_messages", table =>
        {
            table.HasCheckConstraint("ck_outbox_messages_ids", """
                event_id <> '00000000-0000-0000-0000-000000000000'::uuid
                AND document_id <> '00000000-0000-0000-0000-000000000000'::uuid
                """);
            table.HasCheckConstraint("ck_outbox_messages_event_version", "event_version > 0");
            table.HasCheckConstraint("ck_outbox_messages_timestamps", """
                occurred_at_utc_ticks BETWEEN 1 AND 3155378975999999999
                AND (processed_at_utc_ticks IS NULL OR
                    processed_at_utc_ticks BETWEEN 1 AND 3155378975999999999)
                AND (next_attempt_utc_ticks IS NULL OR
                    next_attempt_utc_ticks BETWEEN 1 AND 3155378975999999999)
                AND (lease_expires_at_utc_ticks IS NULL OR
                    lease_expires_at_utc_ticks BETWEEN 1 AND 3155378975999999999)
                AND (terminal_at_utc_ticks IS NULL OR
                    terminal_at_utc_ticks BETWEEN 1 AND 3155378975999999999)
                """);
            table.HasCheckConstraint("ck_outbox_messages_attempt_count", "attempt_count >= 0");
            table.HasCheckConstraint("ck_outbox_messages_failure_code", """
                last_failure_code IS NULL OR last_failure_code IN (1, 2, 3, 4, 10, 11, 12, 13, 14, 15)
                """);
            table.HasCheckConstraint("ck_outbox_messages_terminal_failure_code", """
                terminal_at_utc_ticks IS NULL OR last_failure_code IN (1, 2, 3, 4)
                """);
            table.HasCheckConstraint("ck_outbox_messages_dispatch_state", """
                (processed_at_utc_ticks IS NOT NULL
                    AND terminal_at_utc_ticks IS NULL
                    AND lease_id IS NULL
                    AND lease_expires_at_utc_ticks IS NULL
                    AND next_attempt_utc_ticks IS NULL)
                OR
                (terminal_at_utc_ticks IS NOT NULL
                    AND processed_at_utc_ticks IS NULL
                    AND lease_id IS NULL
                    AND lease_expires_at_utc_ticks IS NULL
                    AND next_attempt_utc_ticks IS NULL
                    AND last_failure_code IS NOT NULL)
                OR
                (processed_at_utc_ticks IS NULL
                    AND terminal_at_utc_ticks IS NULL
                    AND next_attempt_utc_ticks IS NOT NULL
                    AND ((lease_id IS NULL AND lease_expires_at_utc_ticks IS NULL)
                        OR (lease_id IS NOT NULL
                            AND lease_id <> '00000000-0000-0000-0000-000000000000'::uuid
                            AND lease_expires_at_utc_ticks = next_attempt_utc_ticks)))
                """);
        });
        builder.HasKey(x => x.EventId).HasName("pk_outbox_messages");
        builder.Property(x => x.EventId).HasColumnName("event_id").ValueGeneratedNever();
        builder.Property(x => x.DocumentId).HasColumnName("document_id");
        builder.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(200).IsRequired();
        builder.Property(x => x.EventVersion).HasColumnName("event_version");
        builder.Property(x => x.OccurredAtUtcTicks).HasColumnName("occurred_at_utc_ticks");
        builder.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
        builder.Property(x => x.AttemptCount).HasColumnName("attempt_count");
        builder.Property(x => x.NextAttemptUtcTicks).HasColumnName("next_attempt_utc_ticks");
        builder.Property(x => x.LeaseId).HasColumnName("lease_id");
        builder.Property(x => x.LeaseExpiresAtUtcTicks).HasColumnName("lease_expires_at_utc_ticks");
        builder.Property(x => x.LastFailureCode).HasColumnName("last_failure_code");
        builder.Property(x => x.TerminalAtUtcTicks).HasColumnName("terminal_at_utc_ticks");
        builder.Property(x => x.ProcessedAtUtcTicks).HasColumnName("processed_at_utc_ticks");
        builder.HasIndex(x => new { x.NextAttemptUtcTicks, x.OccurredAtUtcTicks, x.EventId })
            .HasFilter("processed_at_utc_ticks IS NULL AND terminal_at_utc_ticks IS NULL")
            .HasDatabaseName("ix_outbox_messages_pending");
    }
}

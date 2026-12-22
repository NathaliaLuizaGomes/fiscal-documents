using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FiscalDocuments.Infrastructure.Persistence.Configurations;

internal sealed class FiscalDocumentInboxConfiguration : IEntityTypeConfiguration<FiscalDocumentInboxRecord>
{
    public void Configure(EntityTypeBuilder<FiscalDocumentInboxRecord> builder)
    {
        builder.ToTable("fiscal_document_inbox", table =>
        {
            table.HasCheckConstraint("ck_fiscal_document_inbox_ids", """
                event_id <> '00000000-0000-0000-0000-000000000000'::uuid
                AND document_id <> '00000000-0000-0000-0000-000000000000'::uuid
                """);
            table.HasCheckConstraint("ck_fiscal_document_inbox_document_type", "document_type IN (1, 2, 3)");
            table.HasCheckConstraint("ck_fiscal_document_inbox_event_version", "event_version > 0");
            table.HasCheckConstraint("ck_fiscal_document_inbox_fingerprint", "octet_length(payload_fingerprint) = 32");
            table.HasCheckConstraint("ck_fiscal_document_inbox_timestamps", """
                occurred_at_utc_ticks BETWEEN 1 AND 3155378975999999999
                AND processed_at_utc_ticks BETWEEN 1 AND 3155378975999999999
                """);
            table.HasCheckConstraint("ck_fiscal_document_inbox_outcome", "outcome IN (1, 2)");
        });
        builder.HasKey(x => x.EventId).HasName("pk_fiscal_document_inbox");
        builder.Property(x => x.EventId).HasColumnName("event_id").ValueGeneratedNever();
        builder.Property(x => x.DocumentId).HasColumnName("document_id");
        builder.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(200).IsRequired();
        builder.Property(x => x.DocumentType).HasColumnName("document_type");
        builder.Property(x => x.EventVersion).HasColumnName("event_version");
        builder.Property(x => x.OccurredAtUtcTicks).HasColumnName("occurred_at_utc_ticks");
        builder.Property(x => x.PayloadFingerprint).HasColumnName("payload_fingerprint").HasColumnType("bytea").IsRequired();
        builder.Property(x => x.ProcessedAtUtcTicks).HasColumnName("processed_at_utc_ticks");
        builder.Property(x => x.Outcome).HasColumnName("outcome");
    }
}

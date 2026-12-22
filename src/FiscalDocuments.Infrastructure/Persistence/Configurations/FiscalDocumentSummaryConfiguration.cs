using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FiscalDocuments.Infrastructure.Persistence.Configurations;

internal sealed class FiscalDocumentSummaryConfiguration : IEntityTypeConfiguration<FiscalDocumentSummaryRecord>
{
    public void Configure(EntityTypeBuilder<FiscalDocumentSummaryRecord> builder)
    {
        builder.ToTable("fiscal_document_summaries", table =>
        {
            table.HasCheckConstraint("ck_fiscal_document_summaries_document_type", "document_type IN (1, 2, 3)");
            table.HasCheckConstraint("ck_fiscal_document_summaries_issued_at", """
                issued_at_utc_ticks BETWEEN 1 AND 3155378975999999999
                AND issued_at_offset_minutes BETWEEN -840 AND 840
                AND issued_at_utc_ticks + issued_at_offset_minutes::bigint * 600000000
                    BETWEEN 0 AND 3155378975999999999
                """);
            table.HasCheckConstraint("ck_fiscal_document_summaries_total_amount", """
                scale(total_amount) BETWEEN 0 AND 28
                AND abs(total_amount) * power(10::numeric, scale(total_amount))
                    <= 79228162514264337593543950335
                """);
        });
        builder.HasKey(x => x.DocumentId).HasName("pk_fiscal_document_summaries");
        builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
        builder.Property(x => x.DocumentType).HasColumnName("document_type");
        builder.Property(x => x.IssuedAtUtcTicks).HasColumnName("issued_at_utc_ticks");
        builder.Property(x => x.IssuedAtOffsetMinutes).HasColumnName("issued_at_offset_minutes");
        builder.Property(x => x.TotalAmount).HasColumnName("total_amount").HasColumnType("numeric");
        builder.Property(x => x.StateCode).HasColumnName("state_code").HasMaxLength(2).UseCollation("C");
        builder.HasOne<FiscalDocumentRecord>()
            .WithOne()
            .HasForeignKey<FiscalDocumentSummaryRecord>(x => x.DocumentId)
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("fk_fiscal_document_summaries_document");
    }
}

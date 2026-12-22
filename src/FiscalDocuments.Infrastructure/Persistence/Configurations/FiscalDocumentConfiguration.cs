using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FiscalDocuments.Infrastructure.Persistence.Configurations;

internal sealed class FiscalDocumentConfiguration : IEntityTypeConfiguration<FiscalDocumentRecord>
{
    public void Configure(EntityTypeBuilder<FiscalDocumentRecord> builder)
    {
        builder.ToTable("fiscal_documents", table =>
        {
            table.HasCheckConstraint("ck_fiscal_documents_id", "id <> '00000000-0000-0000-0000-000000000000'::uuid");
            table.HasCheckConstraint("ck_fiscal_documents_version", "version <> '00000000-0000-0000-0000-000000000000'::uuid");
            table.HasCheckConstraint("ck_fiscal_documents_document_type", "document_type IN (1, 2, 3)");
            table.HasCheckConstraint("ck_fiscal_documents_content_hash", "content_hash ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint("ck_fiscal_documents_total_amount", """
                total_amount IS NULL OR (
                    scale(total_amount) BETWEEN 0 AND 28
                    AND abs(total_amount) * power(10::numeric, scale(total_amount)) <= 79228162514264337593543950335
                )
                """);
            table.HasCheckConstraint("ck_fiscal_documents_issued_at", """
                issued_at_utc_ticks BETWEEN 1 AND 3155378975999999999
                AND issued_at_offset_minutes BETWEEN -840 AND 840
                AND issued_at_utc_ticks + issued_at_offset_minutes::bigint * 600000000
                    BETWEEN 0 AND 3155378975999999999
                """);
            table.HasCheckConstraint("ck_fiscal_documents_timestamps", """
                created_at_utc_ticks BETWEEN 1 AND 3155378975999999999
                AND (updated_at_utc_ticks IS NULL OR
                    updated_at_utc_ticks > created_at_utc_ticks
                    AND updated_at_utc_ticks <= 3155378975999999999)
                """);
        });
        builder.HasKey(x => x.Id).HasName("pk_fiscal_documents");
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.DocumentType).HasColumnName("document_type");
        builder.Property(x => x.FiscalIdentity).HasColumnName("fiscal_identity").HasMaxLength(654).UseCollation("C").IsRequired();
        builder.Property(x => x.ContentHash).HasColumnName("content_hash").HasMaxLength(64).UseCollation("C").IsRequired();
        builder.Property(x => x.IssuerTaxId).HasColumnName("issuer_tax_id").HasMaxLength(64).UseCollation("C").IsRequired();
        builder.Property(x => x.RecipientTaxId).HasColumnName("recipient_tax_id").HasMaxLength(64).UseCollation("C");
        builder.Property(x => x.StateCode).HasColumnName("state_code").HasMaxLength(2).UseCollation("C");
        builder.Property(x => x.IssuedAtUtcTicks).HasColumnName("issued_at_utc_ticks");
        builder.Property(x => x.IssuedAtOffsetMinutes).HasColumnName("issued_at_offset_minutes");
        builder.Property(x => x.TotalAmount).HasColumnName("total_amount").HasColumnType("numeric");
        builder.Property(x => x.Description).HasColumnName("description").HasMaxLength(500);
        builder.Property(x => x.CreatedAtUtcTicks).HasColumnName("created_at_utc_ticks");
        builder.Property(x => x.UpdatedAtUtcTicks).HasColumnName("updated_at_utc_ticks");
        builder.Property(x => x.Version).HasColumnName("version").UsePropertyAccessMode(PropertyAccessMode.Property)
            .IsConcurrencyToken().ValueGeneratedNever();
        builder.HasIndex(x => new { x.DocumentType, x.FiscalIdentity }).IsUnique().HasDatabaseName("ux_fiscal_documents_type_identity");
        builder.HasIndex(x => x.ContentHash).IsUnique().HasDatabaseName("ux_fiscal_documents_content_hash");
        builder.HasIndex(x => new { x.IssuedAtUtcTicks, x.Id }).IsDescending(true, false).HasDatabaseName("ix_fiscal_documents_issued_id");
        builder.HasIndex(x => x.StateCode).HasDatabaseName("ix_fiscal_documents_state");
        builder.HasIndex(x => x.IssuerTaxId).HasDatabaseName("ix_fiscal_documents_issuer");
        builder.HasIndex(x => x.RecipientTaxId).HasDatabaseName("ix_fiscal_documents_recipient");
        builder.HasOne(x => x.Content).WithOne().HasForeignKey<FiscalDocumentContentRecord>(x => x.DocumentId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_fiscal_document_contents_document");
    }
}

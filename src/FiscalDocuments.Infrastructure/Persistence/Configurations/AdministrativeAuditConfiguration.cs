using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FiscalDocuments.Infrastructure.Persistence.Configurations;

internal sealed class AdministrativeAuditConfiguration : IEntityTypeConfiguration<AdministrativeAuditRecord>
{
    public void Configure(EntityTypeBuilder<AdministrativeAuditRecord> builder)
    {
        builder.ToTable("administrative_audits", table =>
        {
            table.HasCheckConstraint("ck_administrative_audits_ids", """
                audit_id <> '00000000-0000-0000-0000-000000000000'::uuid
                AND document_id <> '00000000-0000-0000-0000-000000000000'::uuid
                """);
            table.HasCheckConstraint("ck_administrative_audits_changed_at",
                "changed_at_utc_ticks BETWEEN 1 AND 3155378975999999999");
        });
        builder.HasKey(x => x.AuditId).HasName("pk_administrative_audits");
        builder.Property(x => x.AuditId).HasColumnName("audit_id").ValueGeneratedNever();
        builder.Property(x => x.DocumentId).HasColumnName("document_id");
        builder.Property(x => x.ChangedBy).HasColumnName("changed_by").IsRequired();
        builder.Property(x => x.ChangedAtUtcTicks).HasColumnName("changed_at_utc_ticks");
        builder.Property(x => x.ChangedFields).HasColumnName("changed_fields").HasColumnType("integer[]").IsRequired();
        builder.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(500).IsRequired();
        builder.HasIndex(x => new { x.DocumentId, x.ChangedAtUtcTicks }).HasDatabaseName("ix_administrative_audits_document_changed");
    }
}

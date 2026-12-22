using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FiscalDocuments.Infrastructure.Persistence.Configurations;

internal sealed class FiscalDocumentContentConfiguration : IEntityTypeConfiguration<FiscalDocumentContentRecord>
{
    public void Configure(EntityTypeBuilder<FiscalDocumentContentRecord> builder)
    {
        builder.ToTable("fiscal_document_contents", table =>
            table.HasCheckConstraint("ck_fiscal_document_contents_nonempty", "octet_length(original_content) > 0"));
        builder.HasKey(x => x.DocumentId).HasName("pk_fiscal_document_contents");
        builder.Property(x => x.DocumentId).HasColumnName("document_id").ValueGeneratedNever();
        builder.Property(x => x.OriginalContent).HasColumnName("original_content").HasColumnType("bytea").IsRequired();
    }
}

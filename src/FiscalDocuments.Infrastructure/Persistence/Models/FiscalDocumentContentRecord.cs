namespace FiscalDocuments.Infrastructure.Persistence.Models;

public sealed class FiscalDocumentContentRecord
{
    public Guid DocumentId { get; set; }
    public byte[] OriginalContent { get; set; } = null!;
}

namespace FiscalDocuments.Infrastructure.Persistence.Models;

public sealed class FiscalDocumentInboxRecord
{
    public Guid EventId { get; set; }
    public Guid DocumentId { get; set; }
    public string EventType { get; set; } = null!;
    public int DocumentType { get; set; }
    public int EventVersion { get; set; }
    public long OccurredAtUtcTicks { get; set; }
    public byte[] PayloadFingerprint { get; set; } = null!;
    public long ProcessedAtUtcTicks { get; set; }
    public short Outcome { get; set; }
}

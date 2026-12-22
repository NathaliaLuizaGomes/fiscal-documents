namespace FiscalDocuments.Infrastructure.Persistence.Models;

public sealed class FiscalDocumentSummaryRecord
{
    public Guid DocumentId { get; set; }
    public int DocumentType { get; set; }
    public long IssuedAtUtcTicks { get; set; }
    public short IssuedAtOffsetMinutes { get; set; }
    public decimal TotalAmount { get; set; }
    public string? StateCode { get; set; }
}

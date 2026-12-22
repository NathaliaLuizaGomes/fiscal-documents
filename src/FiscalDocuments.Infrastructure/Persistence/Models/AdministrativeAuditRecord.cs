namespace FiscalDocuments.Infrastructure.Persistence.Models;

public sealed class AdministrativeAuditRecord
{
    public Guid AuditId { get; set; }
    public Guid DocumentId { get; set; }
    public string ChangedBy { get; set; } = null!;
    public long ChangedAtUtcTicks { get; set; }
    public int[] ChangedFields { get; set; } = null!;
    public string Reason { get; set; } = null!;
}

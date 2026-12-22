namespace FiscalDocuments.Infrastructure.Persistence.Models;

public sealed class OutboxMessageRecord
{
    public Guid EventId { get; set; }
    public Guid DocumentId { get; set; }
    public string EventType { get; set; } = null!;
    public int EventVersion { get; set; }
    public long OccurredAtUtcTicks { get; set; }
    public string Payload { get; set; } = null!;
    public long? ProcessedAtUtcTicks { get; set; }
}

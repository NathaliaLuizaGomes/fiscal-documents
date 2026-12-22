namespace FiscalDocuments.Infrastructure.Persistence.Models;

public sealed class OutboxMessageRecord
{
    public Guid EventId { get; set; }
    public Guid DocumentId { get; set; }
    public string EventType { get; set; } = null!;
    public int EventVersion { get; set; }
    public long OccurredAtUtcTicks { get; set; }
    public string Payload { get; set; } = null!;
    public int AttemptCount { get; set; }
    public long? NextAttemptUtcTicks { get; set; }
    public Guid? LeaseId { get; set; }
    public long? LeaseExpiresAtUtcTicks { get; set; }
    public short? LastFailureCode { get; set; }
    public long? TerminalAtUtcTicks { get; set; }
    public long? ProcessedAtUtcTicks { get; set; }
}

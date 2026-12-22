using FiscalDocuments.Application.Documents.Ingest;

namespace FiscalDocuments.Application.Abstractions.Outbox;

public enum OutboxFailureCode : short
{
    InvalidPayload = 1,
    UnsupportedEventType = 2,
    UnsupportedEventVersion = 3,
    MetadataMismatch = 4,
    PublisherUnavailable = 10,
    Unroutable = 11,
    NegativeAcknowledgement = 12,
    TopologyRejected = 13,
    IndeterminatePublication = 14,
    UnexpectedPublisherFailure = 15
}

public sealed record OutboxDispatchLease(
    Guid EventId,
    Guid DocumentId,
    Guid LeaseId,
    int AttemptCount,
    DateTimeOffset LeaseExpiresAt,
    FiscalDocumentIngested? Event,
    OutboxFailureCode? PermanentFailureCode);

public sealed record OutboxRetryUpdateResult(bool Updated, DateTimeOffset? NextAttemptAt);

public interface IOutboxDispatchStore
{
    Task<OutboxDispatchLease?> ReserveNextAsync(
        TimeSpan leaseDuration,
        CancellationToken cancellationToken);

    Task<bool> IsLeaseActiveAsync(
        Guid eventId,
        Guid leaseId,
        CancellationToken cancellationToken);

    Task<bool> MarkPublishedAsync(
        OutboxDispatchLease lease,
        CancellationToken cancellationToken);

    Task<OutboxRetryUpdateResult> ScheduleRetryAsync(
        OutboxDispatchLease lease,
        OutboxFailureCode failureCode,
        TimeSpan delay,
        CancellationToken cancellationToken);

    Task<bool> MarkTerminalAsync(
        OutboxDispatchLease lease,
        OutboxFailureCode failureCode,
        CancellationToken cancellationToken);
}

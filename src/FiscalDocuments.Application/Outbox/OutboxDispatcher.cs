using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Outbox;
using Microsoft.Extensions.Logging;

namespace FiscalDocuments.Application.Outbox;

public sealed class OutboxDispatcher(
    IOutboxDispatchStore store,
    IFiscalDocumentEventPublisher publisher,
    OutboxDispatcherOptions options,
    ILogger<OutboxDispatcher> logger)
{
    private readonly IOutboxDispatchStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IFiscalDocumentEventPublisher publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
    private readonly OutboxDispatcherOptions options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly ILogger<OutboxDispatcher> logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<int> DispatchBatchAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (instanceId == Guid.Empty)
        {
            throw new ArgumentException("The dispatcher instance identifier is required.", nameof(instanceId));
        }

        var handled = 0;
        while (handled < options.BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = await store.ReserveNextAsync(options.LeaseDuration, cancellationToken);
            if (lease is null)
            {
                break;
            }

            handled++;
            await DispatchAsync(lease, instanceId, cancellationToken);
        }

        return handled;
    }

    private async Task DispatchAsync(
        OutboxDispatchLease lease,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        if (lease.PermanentFailureCode is { } validationFailure)
        {
            await MarkTerminalAsync(lease, validationFailure, instanceId, cancellationToken);
            return;
        }

        if (lease.Event is null)
        {
            await MarkTerminalAsync(lease, OutboxFailureCode.InvalidPayload, instanceId, cancellationToken);
            return;
        }

        if (!await store.IsLeaseActiveAsync(lease.EventId, lease.LeaseId, cancellationToken))
        {
            LogOwnershipLost(lease, instanceId, "BeforePublication");
            return;
        }

        EventPublicationOutcome outcome;
        try
        {
            outcome = await publisher.PublishAsync(lease.Event, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(
                "Outbox publication failed for event {EventId}, document {DocumentId}, instance {InstanceId}, " +
                "reservation {ReservationId}, attempt {AttemptCount}; failure type {FailureType}",
                lease.EventId, lease.DocumentId, instanceId, lease.LeaseId, lease.AttemptCount,
                exception.GetType().Name);
            await ScheduleRetryAsync(
                lease, OutboxFailureCode.UnexpectedPublisherFailure, instanceId, cancellationToken);
            return;
        }

        if (outcome == EventPublicationOutcome.Confirmed)
        {
            await PersistConfirmationAsync(lease, instanceId);
            return;
        }

        var failureCode = MapFailure(outcome);
        await ScheduleRetryAsync(lease, failureCode, instanceId, cancellationToken);
    }

    private async Task PersistConfirmationAsync(OutboxDispatchLease lease, Guid instanceId)
    {
        using var timeout = new CancellationTokenSource(options.FinalizationTimeout);
        try
        {
            if (!await store.MarkPublishedAsync(lease, timeout.Token))
            {
                LogFinalizationNotApplied(lease, instanceId, "PersistingConfirmation");
                return;
            }
        }
        catch
        {
            logger.LogError(
                "RabbitMQ confirmed event {EventId} for document {DocumentId}, but Outbox confirmation persistence " +
                "failed or is indeterminate; instance {InstanceId}, reservation {ReservationId}, attempt {AttemptCount}",
                lease.EventId, lease.DocumentId, instanceId, lease.LeaseId, lease.AttemptCount);
            throw;
        }

        logger.LogInformation(
            "Outbox event {EventId} for document {DocumentId} was confirmed and marked published; " +
            "instance {InstanceId}, reservation {ReservationId}, attempt {AttemptCount}",
            lease.EventId, lease.DocumentId, instanceId, lease.LeaseId, lease.AttemptCount);
    }

    private async Task ScheduleRetryAsync(
        OutboxDispatchLease lease,
        OutboxFailureCode failureCode,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        var delay = OutboxRetryPolicy.GetDelay(
            lease.AttemptCount,
            options.InitialRetryDelay,
            options.MaximumRetryDelay,
            options.RetryJitterRatio,
            Random.Shared.NextDouble());
        var update = await store.ScheduleRetryAsync(lease, failureCode, delay, cancellationToken);
        if (!update.Updated)
        {
            LogFinalizationNotApplied(lease, instanceId, "SchedulingRetry");
            return;
        }

        logger.LogWarning(
            "Outbox event {EventId} for document {DocumentId} will retry after {NextAttemptAt}; " +
            "instance {InstanceId}, reservation {ReservationId}, attempt {AttemptCount}, failure {FailureCode}",
            lease.EventId, lease.DocumentId, update.NextAttemptAt, instanceId, lease.LeaseId,
            lease.AttemptCount, failureCode);
    }

    private async Task MarkTerminalAsync(
        OutboxDispatchLease lease,
        OutboxFailureCode failureCode,
        Guid instanceId,
        CancellationToken cancellationToken)
    {
        if (!await store.MarkTerminalAsync(lease, failureCode, cancellationToken))
        {
            LogFinalizationNotApplied(lease, instanceId, "MarkingTerminal");
            return;
        }

        logger.LogError(
            "Outbox event {EventId} for document {DocumentId} was quarantined; " +
            "instance {InstanceId}, reservation {ReservationId}, attempt {AttemptCount}, failure {FailureCode}",
            lease.EventId, lease.DocumentId, instanceId, lease.LeaseId, lease.AttemptCount, failureCode);
    }

    private void LogOwnershipLost(OutboxDispatchLease lease, Guid instanceId, string operation) =>
        logger.LogWarning(
            "Outbox reservation ownership was lost during {Operation} for event {EventId}, document {DocumentId}; " +
            "instance {InstanceId}, reservation {ReservationId}, attempt {AttemptCount}",
            operation, lease.EventId, lease.DocumentId, instanceId, lease.LeaseId, lease.AttemptCount);

    private void LogFinalizationNotApplied(OutboxDispatchLease lease, Guid instanceId, string operation) =>
        logger.LogWarning(
            "Outbox reservation update was not applied during {Operation} for event {EventId}, document {DocumentId}; " +
            "the lease may be expired, superseded, or temporarily locked; instance {InstanceId}, " +
            "reservation {ReservationId}, attempt {AttemptCount}",
            operation, lease.EventId, lease.DocumentId, instanceId, lease.LeaseId, lease.AttemptCount);

    private static OutboxFailureCode MapFailure(EventPublicationOutcome outcome) =>
        outcome switch
        {
            EventPublicationOutcome.Unavailable => OutboxFailureCode.PublisherUnavailable,
            EventPublicationOutcome.Unroutable => OutboxFailureCode.Unroutable,
            EventPublicationOutcome.NegativeAcknowledgement => OutboxFailureCode.NegativeAcknowledgement,
            EventPublicationOutcome.TopologyRejected => OutboxFailureCode.TopologyRejected,
            EventPublicationOutcome.Indeterminate => OutboxFailureCode.IndeterminatePublication,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
}

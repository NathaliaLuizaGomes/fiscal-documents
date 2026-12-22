using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Outbox;
using FiscalDocuments.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiscalDocuments.UnitTests.Application;

[TestFixture]
public sealed class OutboxDispatcherTests
{
    [Test]
    public void RetryPolicy_UsesExponentialBackoffJitterAndMaximumWithoutOverflow()
    {
        var initial = TimeSpan.FromSeconds(5);
        var maximum = TimeSpan.FromMinutes(5);

        Assert.Multiple(() =>
        {
            Assert.That(OutboxRetryPolicy.GetDelay(1, initial, maximum, 0.2, 0), Is.EqualTo(initial));
            Assert.That(OutboxRetryPolicy.GetDelay(1, initial, maximum, 0.2, 0.5),
                Is.EqualTo(TimeSpan.FromSeconds(5.5)));
            Assert.That(OutboxRetryPolicy.GetDelay(2, initial, maximum, 0.2, 0),
                Is.EqualTo(TimeSpan.FromSeconds(10)));
            Assert.That(OutboxRetryPolicy.GetDelay(int.MaxValue, initial, maximum, 0.2, 0.99),
                Is.EqualTo(maximum));
        });
    }

    [Test]
    public void RetryPolicy_RejectsInvalidInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OutboxRetryPolicy.GetDelay(0, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OutboxRetryPolicy.GetDelay(1, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), 0.2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            OutboxRetryPolicy.GetDelay(1, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), 0.2, 1));
    }

    [Test]
    public async Task DispatchBatch_ConfirmsEventAndPreservesItsIdentifiers()
    {
        var lease = Lease();
        var store = new OutboxStoreStub(lease);
        var publisher = new PublisherStub(EventPublicationOutcome.Confirmed);
        var dispatcher = CreateDispatcher(store, publisher);

        var handled = await dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.EqualTo(1));
            Assert.That(publisher.Published, Is.EqualTo(new[] { lease.Event }));
            Assert.That(store.PublishedLease, Is.EqualTo(lease));
            Assert.That(store.RetryLease, Is.Null);
            Assert.That(store.TerminalLease, Is.Null);
        });
    }

    [TestCase(EventPublicationOutcome.Unavailable, OutboxFailureCode.PublisherUnavailable)]
    [TestCase(EventPublicationOutcome.Unroutable, OutboxFailureCode.Unroutable)]
    [TestCase(EventPublicationOutcome.NegativeAcknowledgement, OutboxFailureCode.NegativeAcknowledgement)]
    [TestCase(EventPublicationOutcome.TopologyRejected, OutboxFailureCode.TopologyRejected)]
    [TestCase(EventPublicationOutcome.Indeterminate, OutboxFailureCode.IndeterminatePublication)]
    public async Task DispatchBatch_SchedulesRetryForEveryUnconfirmedPublication(
        EventPublicationOutcome outcome,
        OutboxFailureCode expectedFailure)
    {
        var lease = Lease();
        var store = new OutboxStoreStub(lease);
        var dispatcher = CreateDispatcher(store, new PublisherStub(outcome));

        await dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(store.RetryLease, Is.EqualTo(lease));
            Assert.That(store.RetryCode, Is.EqualTo(expectedFailure));
            Assert.That(store.RetryDelay, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(5)));
            Assert.That(store.RetryDelay, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(6)));
            Assert.That(store.PublishedLease, Is.Null);
        });
    }

    [Test]
    public async Task DispatchBatch_QuarantinesInvalidPayloadAndContinuesWithNextEvent()
    {
        var invalid = Lease() with
        {
            Event = null,
            PermanentFailureCode = OutboxFailureCode.InvalidPayload
        };
        var valid = Lease();
        var store = new OutboxStoreStub(invalid, valid);
        var publisher = new PublisherStub(EventPublicationOutcome.Confirmed);
        var dispatcher = CreateDispatcher(store, publisher);

        var handled = await dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.EqualTo(2));
            Assert.That(store.TerminalLease, Is.EqualTo(invalid));
            Assert.That(store.TerminalCode, Is.EqualTo(OutboxFailureCode.InvalidPayload));
            Assert.That(publisher.Published, Is.EqualTo(new[] { valid.Event }));
            Assert.That(store.PublishedLease, Is.EqualTo(valid));
        });
    }

    [Test]
    public async Task DispatchBatch_DoesNotPublishOrUpdateWhenReservationIsLost()
    {
        var lease = Lease();
        var store = new OutboxStoreStub(lease) { IsActive = false };
        var publisher = new PublisherStub(EventPublicationOutcome.Confirmed);
        var dispatcher = CreateDispatcher(store, publisher);

        await dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(publisher.Published, Is.Empty);
            Assert.That(store.PublishedLease, Is.Null);
            Assert.That(store.RetryLease, Is.Null);
            Assert.That(store.TerminalLease, Is.Null);
        });
    }

    [Test]
    public void DispatchBatch_PropagatesConfirmationPersistenceFailureWithoutSchedulingRetry()
    {
        var lease = Lease();
        var store = new OutboxStoreStub(lease)
        {
            PublishFailure = new InvalidOperationException("synthetic persistence failure")
        };
        var dispatcher = CreateDispatcher(store, new PublisherStub(EventPublicationOutcome.Confirmed));

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(store.PublishedLease, Is.EqualTo(lease));
            Assert.That(store.RetryLease, Is.Null);
            Assert.That(store.TerminalLease, Is.Null);
        });
    }

    [Test]
    public async Task DispatchBatch_RecordsUnexpectedPublisherFailureAsRetryable()
    {
        var lease = Lease();
        var store = new OutboxStoreStub(lease);
        var publisher = new PublisherStub(new IOException("synthetic broker failure"));
        var dispatcher = CreateDispatcher(store, publisher);

        await dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(store.RetryLease, Is.EqualTo(lease));
            Assert.That(store.RetryCode, Is.EqualTo(OutboxFailureCode.UnexpectedPublisherFailure));
            Assert.That(store.TerminalLease, Is.Null);
        });
    }

    [Test]
    public void DispatchBatch_CancellationDuringUnconfirmedPublishLeavesLeaseRecoverable()
    {
        var lease = Lease();
        var store = new OutboxStoreStub(lease);
        using var cancellation = new CancellationTokenSource();
        var publisher = new CancellationPublisher(cancellation, returnConfirmation: false);
        var dispatcher = CreateDispatcher(store, publisher);

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await dispatcher.DispatchBatchAsync(Guid.NewGuid(), cancellation.Token));

        Assert.Multiple(() =>
        {
            Assert.That(store.PublishedLease, Is.Null);
            Assert.That(store.RetryLease, Is.Null);
            Assert.That(store.TerminalLease, Is.Null);
        });
    }

    [Test]
    public void DispatchBatch_PersistsConfirmationEvenWhenShutdownFollowsBrokerConfirmation()
    {
        var lease = Lease();
        var store = new OutboxStoreStub(lease);
        using var cancellation = new CancellationTokenSource();
        var publisher = new CancellationPublisher(cancellation, returnConfirmation: true);
        var dispatcher = CreateDispatcher(store, publisher);

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await dispatcher.DispatchBatchAsync(Guid.NewGuid(), cancellation.Token));

        Assert.Multiple(() =>
        {
            Assert.That(store.PublishedLease, Is.EqualTo(lease));
            Assert.That(store.RetryLease, Is.Null);
            Assert.That(store.TerminalLease, Is.Null);
        });
    }

    [Test]
    public void Options_RejectLeaseShorterThanPublisherFinalizationAndSafetyWindow()
    {
        var options = new OutboxDispatcherOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(19)
        };

        Assert.Throws<ArgumentException>(() => options.Validate(TimeSpan.FromSeconds(10)));
    }

    private static OutboxDispatcher CreateDispatcher(
        OutboxStoreStub store,
        IFiscalDocumentEventPublisher publisher) =>
        new(store, publisher, new OutboxDispatcherOptions(), NullLogger<OutboxDispatcher>.Instance);

    private static OutboxDispatchLease Lease()
    {
        var ingestionEvent = new FiscalDocumentIngested(
            Guid.NewGuid(), Guid.NewGuid(), FiscalDocumentType.NFe, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), 1);
        return new OutboxDispatchLease(
            ingestionEvent.EventId, ingestionEvent.DocumentId, Guid.NewGuid(), 1,
            DateTimeOffset.UtcNow.AddSeconds(30), ingestionEvent, null);
    }

    private sealed class OutboxStoreStub(params OutboxDispatchLease[] reservations) : IOutboxDispatchStore
    {
        private readonly Queue<OutboxDispatchLease> reservations = new(reservations);

        public bool IsActive { get; set; } = true;
        public Exception? PublishFailure { get; set; }
        public OutboxDispatchLease? PublishedLease { get; private set; }
        public OutboxDispatchLease? RetryLease { get; private set; }
        public OutboxDispatchLease? TerminalLease { get; private set; }
        public OutboxFailureCode? RetryCode { get; private set; }
        public OutboxFailureCode? TerminalCode { get; private set; }
        public TimeSpan RetryDelay { get; private set; }

        public Task<OutboxDispatchLease?> ReserveNextAsync(TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            Task.FromResult(reservations.TryDequeue(out var lease) ? lease : null);

        public Task<bool> IsLeaseActiveAsync(Guid eventId, Guid leaseId, CancellationToken cancellationToken) =>
            Task.FromResult(IsActive);

        public Task<bool> MarkPublishedAsync(OutboxDispatchLease lease, CancellationToken cancellationToken)
        {
            PublishedLease = lease;
            if (PublishFailure is not null)
            {
                throw PublishFailure;
            }

            return Task.FromResult(true);
        }

        public Task<OutboxRetryUpdateResult> ScheduleRetryAsync(
            OutboxDispatchLease lease,
            OutboxFailureCode failureCode,
            TimeSpan delay,
            CancellationToken cancellationToken)
        {
            RetryLease = lease;
            RetryCode = failureCode;
            RetryDelay = delay;
            return Task.FromResult(new OutboxRetryUpdateResult(true, DateTimeOffset.UtcNow.Add(delay)));
        }

        public Task<bool> MarkTerminalAsync(
            OutboxDispatchLease lease,
            OutboxFailureCode failureCode,
            CancellationToken cancellationToken)
        {
            TerminalLease = lease;
            TerminalCode = failureCode;
            return Task.FromResult(true);
        }
    }

    private sealed class PublisherStub(EventPublicationOutcome outcome) : IFiscalDocumentEventPublisher
    {
        private readonly EventPublicationOutcome outcome = outcome;
        public List<FiscalDocumentIngested> Published { get; } = [];

        public PublisherStub(Exception failure) : this(EventPublicationOutcome.Unavailable) =>
            this.failure = failure;

        private Exception? failure { get; }

        public Task<EventPublicationOutcome> PublishAsync(
            FiscalDocumentIngested ingestionEvent,
            CancellationToken cancellationToken)
        {
            Published.Add(ingestionEvent);
            return failure is null ? Task.FromResult(outcome) : Task.FromException<EventPublicationOutcome>(failure);
        }
    }

    private sealed class CancellationPublisher(
        CancellationTokenSource cancellation,
        bool returnConfirmation) : IFiscalDocumentEventPublisher
    {
        public Task<EventPublicationOutcome> PublishAsync(
            FiscalDocumentIngested ingestionEvent,
            CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return returnConfirmation
                ? Task.FromResult(EventPublicationOutcome.Confirmed)
                : Task.FromCanceled<EventPublicationOutcome>(cancellationToken);
        }
    }
}

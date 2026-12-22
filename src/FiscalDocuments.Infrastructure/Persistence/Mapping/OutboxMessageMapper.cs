using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence.Models;

namespace FiscalDocuments.Infrastructure.Persistence.Mapping;

internal static class OutboxMessageMapper
{
    public const string IngestedEventType = FiscalDocumentIngestedJson.EventType;

    public static OutboxMessageRecord ToRecord(FiscalDocument document, FiscalDocumentIngested ingestionEvent)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(ingestionEvent);
        if (ingestionEvent.EventId == Guid.Empty
            || ingestionEvent.DocumentId != document.Id
            || ingestionEvent.DocumentType != document.Type
            || ingestionEvent.EventVersion <= 0
            || ingestionEvent.OccurredAt == default
            || ingestionEvent.OccurredAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The ingestion event does not match the document.", nameof(ingestionEvent));
        }

        var payload = FiscalDocumentIngestedJson.Serialize(ingestionEvent);

        return new OutboxMessageRecord
        {
            EventId = ingestionEvent.EventId,
            DocumentId = ingestionEvent.DocumentId,
            EventType = IngestedEventType,
            EventVersion = ingestionEvent.EventVersion,
            OccurredAtUtcTicks = ingestionEvent.OccurredAt.UtcTicks,
            Payload = payload,
            NextAttemptUtcTicks = 1
        };
    }

    public static OutboxDispatchLease ToLease(
        OutboxMessageRecord record,
        Guid leaseId,
        DateTimeOffset leaseExpiresAt)
    {
        ArgumentNullException.ThrowIfNull(record);
        var attemptCount = record.AttemptCount;
        if (!StringComparer.Ordinal.Equals(record.EventType, IngestedEventType))
        {
            return Invalid(OutboxFailureCode.UnsupportedEventType);
        }

        if (record.EventVersion != 1)
        {
            return Invalid(OutboxFailureCode.UnsupportedEventVersion);
        }

        FiscalDocumentIngested ingestionEvent;
        try
        {
            ingestionEvent = FiscalDocumentIngestedJson.Deserialize(record.Payload);
        }
        catch (System.Text.Json.JsonException)
        {
            return Invalid(OutboxFailureCode.InvalidPayload);
        }

        if (ingestionEvent.EventId != record.EventId
            || ingestionEvent.DocumentId != record.DocumentId
            || ingestionEvent.EventVersion != record.EventVersion
            || ingestionEvent.OccurredAt.Offset != TimeSpan.Zero
            || ingestionEvent.OccurredAt.UtcTicks != record.OccurredAtUtcTicks)
        {
            return Invalid(OutboxFailureCode.MetadataMismatch);
        }

        return new OutboxDispatchLease(
            record.EventId, record.DocumentId, leaseId, attemptCount, leaseExpiresAt,
            ingestionEvent, null);

        OutboxDispatchLease Invalid(OutboxFailureCode failureCode) =>
            new(record.EventId, record.DocumentId, leaseId, attemptCount, leaseExpiresAt, null, failureCode);
    }
}

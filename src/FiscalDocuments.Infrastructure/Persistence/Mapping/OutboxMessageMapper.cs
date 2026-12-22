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
            Payload = payload
        };
    }
}

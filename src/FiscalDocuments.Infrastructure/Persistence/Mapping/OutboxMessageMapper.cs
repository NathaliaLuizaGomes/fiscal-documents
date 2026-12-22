using System.Text.Json;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Infrastructure.Persistence.Models;

namespace FiscalDocuments.Infrastructure.Persistence.Mapping;

internal static class OutboxMessageMapper
{
    public const string IngestedEventType = "fiscal_document_ingested";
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

        var payload = JsonSerializer.Serialize(new
        {
            eventId = ingestionEvent.EventId,
            documentId = ingestionEvent.DocumentId,
            documentType = (int)ingestionEvent.DocumentType,
            occurredAt = ingestionEvent.OccurredAt,
            eventVersion = ingestionEvent.EventVersion
        });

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

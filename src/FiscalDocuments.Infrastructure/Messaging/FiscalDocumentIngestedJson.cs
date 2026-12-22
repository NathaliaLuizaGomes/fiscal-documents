using System.Text.Json;
using FiscalDocuments.Application.Documents.Ingest;

namespace FiscalDocuments.Infrastructure.Messaging;

internal static class FiscalDocumentIngestedJson
{
    public const string EventType = "fiscal_document_ingested";

    public static string Serialize(FiscalDocumentIngested ingestionEvent) =>
        JsonSerializer.Serialize(new
        {
            eventId = ingestionEvent.EventId,
            documentId = ingestionEvent.DocumentId,
            documentType = (int)ingestionEvent.DocumentType,
            occurredAt = ingestionEvent.OccurredAt,
            eventVersion = ingestionEvent.EventVersion
        });
}

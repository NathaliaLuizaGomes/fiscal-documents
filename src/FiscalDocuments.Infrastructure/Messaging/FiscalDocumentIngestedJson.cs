using System.Text.Json;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;

namespace FiscalDocuments.Infrastructure.Messaging;

internal static class FiscalDocumentIngestedJson
{
    public const string EventType = "fiscal_document_ingested";
    private static readonly JsonSerializerOptions DeserializationOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> FieldNames =
        ["eventId", "documentId", "documentType", "occurredAt", "eventVersion"];

    public static string Serialize(FiscalDocumentIngested ingestionEvent) =>
        JsonSerializer.Serialize(new
        {
            eventId = ingestionEvent.EventId,
            documentId = ingestionEvent.DocumentId,
            documentType = (int)ingestionEvent.DocumentType,
            occurredAt = ingestionEvent.OccurredAt,
            eventVersion = ingestionEvent.EventVersion
        });

    public static FiscalDocumentIngested Deserialize(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || root.EnumerateObject().Count() != FieldNames.Count
            || root.EnumerateObject().Any(property => !FieldNames.Contains(property.Name)))
        {
            throw new JsonException("The persisted event payload has an unsupported shape.");
        }

        var ingestionEvent = JsonSerializer.Deserialize<FiscalDocumentIngested>(payload, DeserializationOptions)
            ?? throw new JsonException("The persisted event payload is empty.");
        if (!Enum.IsDefined(ingestionEvent.DocumentType))
        {
            throw new JsonException("The persisted event has an unsupported document type.");
        }

        return ingestionEvent;
    }
}

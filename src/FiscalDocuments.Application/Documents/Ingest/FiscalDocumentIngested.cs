using FiscalDocuments.Domain.Enums;

namespace FiscalDocuments.Application.Documents.Ingest;

public sealed record FiscalDocumentIngested(
    Guid EventId,
    Guid DocumentId,
    FiscalDocumentType DocumentType,
    DateTimeOffset OccurredAt,
    int EventVersion);

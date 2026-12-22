using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.Application.Abstractions.Persistence;

public sealed record OriginalFiscalDocumentContent(
    FiscalDocumentType DocumentType,
    FiscalIdentity Identity,
    ContentHash ContentHash,
    byte[] Content);

public sealed record FiscalDocumentProcessingSummary(
    FiscalDocumentType DocumentType,
    DateTimeOffset IssuedAt,
    decimal TotalAmount,
    string? StateCode);

public enum EventProcessingWriteStatus
{
    Recorded,
    Duplicate,
    DocumentDeleted,
    EventIdentityConflict,
    DocumentTypeConflict
}

public sealed record EventProcessingWriteResult(EventProcessingWriteStatus Status);

public interface IFiscalDocumentEventProcessingStore
{
    Task<OriginalFiscalDocumentContent?> GetOriginalContentAsync(
        Guid documentId,
        CancellationToken cancellationToken);

    Task<EventProcessingWriteResult> RecordAsync(
        FiscalDocumentIngested ingestionEvent,
        FiscalDocumentProcessingSummary? summary,
        CancellationToken cancellationToken);
}

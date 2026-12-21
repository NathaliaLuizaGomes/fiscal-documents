using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.Application.Abstractions.Persistence;

public sealed record ExistingFiscalDocument(Guid Id, ContentHash ContentHash);

public enum IngestionWriteStatus
{
    Created,
    AlreadyExists,
    FiscalIdentityConflict
}

public sealed record IngestionWriteResult(IngestionWriteStatus Status, Guid? DocumentId);

public interface IFiscalDocumentIngestionStore
{
    Task<ExistingFiscalDocument?> FindByHashAsync(ContentHash hash, CancellationToken cancellationToken);

    Task<ExistingFiscalDocument?> FindByIdentityAsync(
        FiscalIdentity identity,
        CancellationToken cancellationToken);

    // Atomically persist document, original bytes and event; enforce uniqueness at commit.
    // An idempotent or conflict result must not persist the proposed event or replace data.
    // The store must not mutate or retain the supplied buffer after the call completes.
    Task<IngestionWriteResult> CreateAsync(
        FiscalDocument document,
        ReadOnlyMemory<byte> originalContent,
        FiscalDocumentIngested ingestionEvent,
        CancellationToken cancellationToken);
}

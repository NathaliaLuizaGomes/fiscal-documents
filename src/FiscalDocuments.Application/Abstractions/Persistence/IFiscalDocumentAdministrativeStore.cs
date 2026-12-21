using FiscalDocuments.Application.Documents.Update;
using FiscalDocuments.Domain.Entities;

namespace FiscalDocuments.Application.Abstractions.Persistence;

public sealed record FiscalDocumentForChange(FiscalDocument Document, string Version)
{
    public override string ToString() => nameof(FiscalDocumentForChange);
}

public enum AdministrativeWriteStatus
{
    Succeeded,
    NotFound,
    ConcurrencyConflict
}

public sealed record AdministrativeUpdateResult(AdministrativeWriteStatus Status, string? Version)
{
    public override string ToString() => nameof(AdministrativeUpdateResult);
}

public interface IFiscalDocumentAdministrativeStore
{
    Task<FiscalDocumentForChange?> GetForChangeAsync(Guid id, CancellationToken cancellationToken);

    Task<AdministrativeUpdateResult> UpdateAsync(
        FiscalDocument document,
        string expectedVersion,
        AdministrativeAudit audit,
        CancellationToken cancellationToken);

    Task<AdministrativeWriteStatus> DeleteAsync(
        Guid id,
        string expectedVersion,
        string actorId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken);
}

using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Documents.Update;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace FiscalDocuments.Infrastructure.Persistence.Stores;

public sealed class FiscalDocumentAdministrativeStore(FiscalDocumentsDbContext context) : IFiscalDocumentAdministrativeStore
{
    private readonly FiscalDocumentsDbContext context = context ?? throw new ArgumentNullException(nameof(context));

    public async Task<FiscalDocumentForChange?> GetForChangeAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var record = await context.FiscalDocuments.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        return record is null
            ? null
            : new FiscalDocumentForChange(FiscalDocumentMapper.ToDomain(record), PersistenceVersion.Format(record.Version));
    }

    public async Task<AdministrativeUpdateResult> UpdateAsync(
        FiscalDocument document,
        string expectedVersion,
        AdministrativeAudit audit,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(audit);
        StoreContextGuard.EnsureIndependentWrite(context);

        if (!PersistenceVersion.TryParse(expectedVersion, out var previousVersion))
        {
            return new AdministrativeUpdateResult(await MissingOrConflictAsync(document.Id, cancellationToken), null);
        }

        if (document.UpdatedAt is not { } updatedAt || audit.DocumentId != document.Id
            || audit.AuditId == Guid.Empty || !audit.ChangedAt.EqualsExact(updatedAt))
        {
            throw new ArgumentException("The administrative audit does not match the document.", nameof(audit));
        }

        var newVersion = Guid.NewGuid();
        if (newVersion == Guid.Empty || newVersion == previousVersion)
        {
            throw new InvalidOperationException("Could not generate a new concurrency version.");
        }

        var record = FiscalDocumentMapper.ToRecord(document, newVersion);
        var auditRecord = new AdministrativeAuditRecord
        {
            AuditId = audit.AuditId,
            DocumentId = audit.DocumentId,
            ChangedBy = audit.ChangedBy,
            ChangedAtUtcTicks = audit.ChangedAt.UtcTicks,
            ChangedFields = audit.ChangedFields.Select(x => (int)x).ToArray(),
            Reason = audit.Reason
        };

        try
        {
            PrepareUpdate(context, record, previousVersion, auditRecord);
            await context.SaveChangesAsync(cancellationToken);
            return new AdministrativeUpdateResult(AdministrativeWriteStatus.Succeeded, PersistenceVersion.Format(newVersion));
        }
        catch (DbUpdateConcurrencyException)
        {
            Detach(record, auditRecord);
            return new AdministrativeUpdateResult(await MissingOrConflictAsync(document.Id, cancellationToken), null);
        }
        finally
        {
            Detach(record, auditRecord);
        }
    }

    public async Task<AdministrativeWriteStatus> DeleteAsync(
        Guid id,
        string expectedVersion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StoreContextGuard.EnsureIndependentWrite(context);
        if (!PersistenceVersion.TryParse(expectedVersion, out var version))
        {
            return await MissingOrConflictAsync(id, cancellationToken);
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var deleted = await DocumentAtVersion(context.FiscalDocuments, id, version).ExecuteDeleteAsync(cancellationToken);
        if (deleted == 0)
        {
            return await MissingOrConflictAsync(id, cancellationToken);
        }

        await PendingMessages(context.OutboxMessages, id).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AdministrativeWriteStatus.Succeeded;
    }

    internal static void PrepareUpdate(
        FiscalDocumentsDbContext context,
        FiscalDocumentRecord record,
        Guid previousVersion,
        AdministrativeAuditRecord audit)
    {
        var entry = context.Attach(record);
        entry.Property(x => x.Version).OriginalValue = previousVersion;
        entry.Property(x => x.Version).IsModified = true;
        entry.Property(x => x.IssuerTaxId).IsModified = true;
        entry.Property(x => x.RecipientTaxId).IsModified = true;
        entry.Property(x => x.StateCode).IsModified = true;
        entry.Property(x => x.IssuedAtUtcTicks).IsModified = true;
        entry.Property(x => x.IssuedAtOffsetMinutes).IsModified = true;
        entry.Property(x => x.TotalAmount).IsModified = true;
        entry.Property(x => x.Description).IsModified = true;
        entry.Property(x => x.UpdatedAtUtcTicks).IsModified = true;
        context.AdministrativeAudits.Add(audit);
    }

    internal static IQueryable<FiscalDocumentRecord> DocumentAtVersion(
        IQueryable<FiscalDocumentRecord> query, Guid id, Guid version)
    {
        return query.Where(x => x.Id == id && x.Version == version);
    }

    internal static IQueryable<OutboxMessageRecord> PendingMessages(IQueryable<OutboxMessageRecord> query, Guid id)
    {
        return query.Where(x => x.DocumentId == id && x.ProcessedAtUtcTicks == null);
    }

    private async Task<AdministrativeWriteStatus> MissingOrConflictAsync(Guid id, CancellationToken cancellationToken)
    {
        return await context.FiscalDocuments.AsNoTracking().AnyAsync(x => x.Id == id, cancellationToken)
            ? AdministrativeWriteStatus.ConcurrencyConflict
            : AdministrativeWriteStatus.NotFound;
    }

    private void Detach(FiscalDocumentRecord record, AdministrativeAuditRecord audit)
    {
        context.Entry(audit).State = EntityState.Detached;
        context.Entry(record).State = EntityState.Detached;
    }
}

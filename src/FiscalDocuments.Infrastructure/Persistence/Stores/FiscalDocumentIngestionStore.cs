using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FiscalDocuments.Infrastructure.Persistence.Stores;

public sealed class FiscalDocumentIngestionStore(FiscalDocumentsDbContext context) : IFiscalDocumentIngestionStore
{
    private const string IdentityIndex = "ux_fiscal_documents_type_identity";
    private const string HashIndex = "ux_fiscal_documents_content_hash";
    private readonly FiscalDocumentsDbContext context = context ?? throw new ArgumentNullException(nameof(context));

    public async Task<ExistingFiscalDocument?> FindByHashAsync(ContentHash hash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(hash);
        var match = await context.FiscalDocuments.AsNoTracking()
            .Where(x => x.ContentHash == hash.HexValue)
            .Select(x => new { x.Id, x.ContentHash })
            .SingleOrDefaultAsync(cancellationToken);
        return match is null ? null : new ExistingFiscalDocument(match.Id, ContentHash.Create(match.ContentHash));
    }

    public async Task<ExistingFiscalDocument?> FindByIdentityAsync(FiscalIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(identity);
        var type = (int)identity.Type;
        var canonicalValue = identity.CanonicalValue;
        var match = await context.FiscalDocuments.AsNoTracking()
            .Where(x => x.DocumentType == type && x.FiscalIdentity == canonicalValue)
            .Select(x => new { x.Id, x.ContentHash })
            .SingleOrDefaultAsync(cancellationToken);
        return match is null ? null : new ExistingFiscalDocument(match.Id, ContentHash.Create(match.ContentHash));
    }

    public async Task<IngestionWriteResult> CreateAsync(
        FiscalDocument document,
        ReadOnlyMemory<byte> originalContent,
        FiscalDocumentIngested ingestionEvent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(document);
        StoreContextGuard.EnsureIndependentWrite(context);
        var outbox = OutboxMessageMapper.ToRecord(document, ingestionEvent);
        var contentBytes = originalContent.ToArray();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var record = FiscalDocumentMapper.ToRecord(document, Guid.NewGuid());
            var content = new FiscalDocumentContentRecord { DocumentId = document.Id, OriginalContent = contentBytes };
            record.Content = content;
            try
            {
                context.FiscalDocuments.Add(record);
                context.OutboxMessages.Add(outbox);
                await context.SaveChangesAsync(cancellationToken);
                return new IngestionWriteResult(IngestionWriteStatus.Created, document.Id);
            }
            catch (DbUpdateException exception) when (IsKnownUniqueViolation(exception))
            {
                Detach(record, content, outbox);
                var match = await FindConflictAsync(document, cancellationToken);
                if (match is not null)
                {
                    return match;
                }

                if (attempt == 1)
                {
                    throw;
                }
            }
            finally
            {
                Detach(record, content, outbox);
            }
        }

        throw new InvalidOperationException("The ingestion retry did not complete.");
    }

    internal static bool IsKnownUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: IdentityIndex or HashIndex
        };
    }

    private async Task<IngestionWriteResult?> FindConflictAsync(FiscalDocument document, CancellationToken cancellationToken)
    {
        var hash = document.ContentHash.HexValue;
        var type = (int)document.Type;
        var identity = document.Identity.CanonicalValue;
        var matches = await context.FiscalDocuments.AsNoTracking()
            .Where(x => x.ContentHash == hash || (x.DocumentType == type && x.FiscalIdentity == identity))
            .Select(x => new ConflictCandidate(x.Id, x.ContentHash, x.DocumentType, x.FiscalIdentity))
            .ToArrayAsync(cancellationToken);
        return ClassifyConflict(matches, hash, type, identity);
    }

    internal static IngestionWriteResult? ClassifyConflict(
        IReadOnlyList<ConflictCandidate> matches,
        string hash,
        int type,
        string identity)
    {
        var hashMatch = matches.SingleOrDefault(x => StringComparer.Ordinal.Equals(x.ContentHash, hash));
        if (hashMatch is not null)
        {
            return new IngestionWriteResult(IngestionWriteStatus.AlreadyExists, hashMatch.Id);
        }

        var identityMatch = matches.SingleOrDefault(x =>
            x.DocumentType == type && StringComparer.Ordinal.Equals(x.FiscalIdentity, identity));
        return identityMatch is null
            ? null
            : new IngestionWriteResult(IngestionWriteStatus.FiscalIdentityConflict, null);
    }

    internal sealed record ConflictCandidate(Guid Id, string ContentHash, int DocumentType, string FiscalIdentity);

    private void Detach(FiscalDocumentRecord record, FiscalDocumentContentRecord content, OutboxMessageRecord outbox)
    {
        context.Entry(content).State = EntityState.Detached;
        context.Entry(record).State = EntityState.Detached;
        context.Entry(outbox).State = EntityState.Detached;
    }
}

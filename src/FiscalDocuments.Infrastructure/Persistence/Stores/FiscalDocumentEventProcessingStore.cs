using System.Security.Cryptography;
using System.Text;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace FiscalDocuments.Infrastructure.Persistence.Stores;

public sealed class FiscalDocumentEventProcessingStore(FiscalDocumentsDbContext context)
    : IFiscalDocumentEventProcessingStore
{
    private const short ProcessedOutcome = 1;
    private const short DocumentDeletedOutcome = 2;

    private readonly FiscalDocumentsDbContext context =
        context ?? throw new ArgumentNullException(nameof(context));

    public async Task<OriginalFiscalDocumentContent?> GetOriginalContentAsync(
        Guid documentId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (documentId == Guid.Empty)
        {
            throw new ArgumentException("The document identifier is required.", nameof(documentId));
        }

        var source = await (
            from document in context.FiscalDocuments.AsNoTracking()
            where document.Id == documentId
            join content in context.FiscalDocumentContents.AsNoTracking()
                on document.Id equals content.DocumentId into contents
            from content in contents.DefaultIfEmpty()
            select new
            {
                document.DocumentType,
                document.FiscalIdentity,
                document.ContentHash,
                OriginalContent = content == null ? null : content.OriginalContent
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (source is null)
        {
            return null;
        }

        if (source.OriginalContent is not { Length: > 0 } originalContent)
        {
            throw new InvalidOperationException("The persisted fiscal document content is missing.");
        }

        return new OriginalFiscalDocumentContent(
            (FiscalDocumentType)source.DocumentType,
            FiscalDocumentMapper.ToIdentity((FiscalDocumentType)source.DocumentType, source.FiscalIdentity),
            ContentHash.Create(source.ContentHash),
            originalContent);
    }

    public async Task<EventProcessingWriteResult> RecordAsync(
        FiscalDocumentIngested ingestionEvent,
        FiscalDocumentProcessingSummary? summary,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ingestionEvent);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateEvent(ingestionEvent);
        StoreContextGuard.EnsureIndependentWrite(context);

        if (summary is not null && summary.DocumentType != ingestionEvent.DocumentType)
        {
            return new EventProcessingWriteResult(EventProcessingWriteStatus.DocumentTypeConflict);
        }

        var canonicalPayload = Encoding.UTF8.GetBytes(FiscalDocumentIngestedJson.Serialize(ingestionEvent));
        var fingerprint = SHA256.HashData(canonicalPayload);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var persistedType = await GetDocumentTypeForUpdateAsync(ingestionEvent.DocumentId, cancellationToken);
        if (persistedType is { } documentType && documentType != (int)ingestionEvent.DocumentType)
        {
            return new EventProcessingWriteResult(EventProcessingWriteStatus.DocumentTypeConflict);
        }

        if (persistedType is not null && summary is null)
        {
            throw new InvalidOperationException("Original content disappeared while its fiscal document still exists.");
        }

        var outcome = persistedType is null ? DocumentDeletedOutcome : ProcessedOutcome;
        var inserted = await InsertInboxRecordAsync(ingestionEvent, fingerprint, outcome, cancellationToken);
        if (!inserted)
        {
            var existingFingerprint = await context.FiscalDocumentInbox
                .AsNoTracking()
                .Where(x => x.EventId == ingestionEvent.EventId)
                .Select(x => x.PayloadFingerprint)
                .SingleOrDefaultAsync(cancellationToken);
            if (existingFingerprint is null)
            {
                throw new InvalidOperationException("The existing inbox event could not be read.");
            }

            await transaction.CommitAsync(cancellationToken);
            return new EventProcessingWriteResult(
                CryptographicOperations.FixedTimeEquals(existingFingerprint, fingerprint)
                    ? EventProcessingWriteStatus.Duplicate
                    : EventProcessingWriteStatus.EventIdentityConflict);
        }

        if (persistedType is not null)
        {
            var issueTicks = summary!.IssuedAt.UtcTicks;
            var summaryRecord = new FiscalDocumentSummaryRecord
            {
                DocumentId = ingestionEvent.DocumentId,
                DocumentType = (int)summary.DocumentType,
                IssuedAtUtcTicks = issueTicks,
                IssuedAtOffsetMinutes = checked((short)summary.IssuedAt.Offset.TotalMinutes),
                TotalAmount = summary.TotalAmount,
                StateCode = summary.StateCode
            };
            context.FiscalDocumentSummaries.Add(summaryRecord);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            finally
            {
                context.Entry(summaryRecord).State = EntityState.Detached;
            }
        }
        else
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return new EventProcessingWriteResult(
            persistedType is null
                ? EventProcessingWriteStatus.DocumentDeleted
                : EventProcessingWriteStatus.Recorded);
    }

    private async Task<int?> GetDocumentTypeForUpdateAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var dbTransaction = (NpgsqlTransaction)context.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand(
            "SELECT document_type FROM fiscal_documents WHERE id = @document_id FOR KEY SHARE",
            connection,
            dbTransaction);
        command.Parameters.Add(new NpgsqlParameter<Guid>("document_id", NpgsqlDbType.Uuid)
        {
            TypedValue = documentId
        });

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? null : Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<bool> InsertInboxRecordAsync(
        FiscalDocumentIngested ingestionEvent,
        byte[] fingerprint,
        short outcome,
        CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var dbTransaction = (NpgsqlTransaction)context.Database.CurrentTransaction!.GetDbTransaction();
        await using var command = new NpgsqlCommand("""
            INSERT INTO fiscal_document_inbox (
                event_id, document_id, event_type, document_type, event_version,
                occurred_at_utc_ticks, payload_fingerprint, processed_at_utc_ticks, outcome)
            VALUES (
                @event_id, @document_id, @event_type, @document_type, @event_version,
                @occurred_at_utc_ticks, @payload_fingerprint,
                621355968000000000::bigint
                    + (EXTRACT(EPOCH FROM clock_timestamp()) * 10000000)::bigint,
                @outcome)
            ON CONFLICT (event_id) DO NOTHING
            """, connection, dbTransaction);
        command.Parameters.Add(new NpgsqlParameter<Guid>("event_id", NpgsqlDbType.Uuid)
        {
            TypedValue = ingestionEvent.EventId
        });
        command.Parameters.Add(new NpgsqlParameter<Guid>("document_id", NpgsqlDbType.Uuid)
        {
            TypedValue = ingestionEvent.DocumentId
        });
        command.Parameters.Add(new NpgsqlParameter<string>("event_type", NpgsqlDbType.Varchar)
        {
            TypedValue = FiscalDocumentIngestedJson.EventType
        });
        command.Parameters.Add(new NpgsqlParameter<int>("document_type", NpgsqlDbType.Integer)
        {
            TypedValue = (int)ingestionEvent.DocumentType
        });
        command.Parameters.Add(new NpgsqlParameter<int>("event_version", NpgsqlDbType.Integer)
        {
            TypedValue = ingestionEvent.EventVersion
        });
        command.Parameters.Add(new NpgsqlParameter<long>("occurred_at_utc_ticks", NpgsqlDbType.Bigint)
        {
            TypedValue = ingestionEvent.OccurredAt.UtcTicks
        });
        command.Parameters.Add(new NpgsqlParameter<byte[]>("payload_fingerprint", NpgsqlDbType.Bytea)
        {
            TypedValue = fingerprint
        });
        command.Parameters.Add(new NpgsqlParameter<short>("outcome", NpgsqlDbType.Smallint)
        {
            TypedValue = outcome
        });

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static void ValidateEvent(FiscalDocumentIngested ingestionEvent)
    {
        if (ingestionEvent.EventId == Guid.Empty
            || ingestionEvent.DocumentId == Guid.Empty
            || !Enum.IsDefined(ingestionEvent.DocumentType)
            || ingestionEvent.EventVersion != 1
            || ingestionEvent.OccurredAt == default
            || ingestionEvent.OccurredAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The ingestion event is invalid.", nameof(ingestionEvent));
        }
    }
}

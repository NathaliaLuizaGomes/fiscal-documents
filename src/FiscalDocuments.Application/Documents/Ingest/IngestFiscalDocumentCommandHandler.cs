using System.Security.Cryptography;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.ValueObjects;
using MediatR;

namespace FiscalDocuments.Application.Documents.Ingest;

public enum IngestStatus
{
    Created,
    AlreadyExists
}

public sealed record IngestFiscalDocumentResult(IngestStatus Status, Guid DocumentId);

public sealed class IngestFiscalDocumentCommandHandler(
    IFiscalDocumentIngestionStore store,
    IFiscalDocumentXmlProcessor processor,
    TimeProvider timeProvider,
    int maximumBytes = IngestFiscalDocumentCommandHandler.DefaultMaximumBytes)
    : IRequestHandler<IngestFiscalDocumentCommand, ApplicationResult<IngestFiscalDocumentResult>>
{
    public const int DefaultMaximumBytes = 5 * 1024 * 1024;
    private readonly IFiscalDocumentIngestionStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IFiscalDocumentXmlProcessor processor = processor ?? throw new ArgumentNullException(nameof(processor));
    private readonly TimeProvider timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly int maximumBytes = maximumBytes > 0
        ? maximumBytes
        : throw new ArgumentOutOfRangeException(nameof(maximumBytes));

    public async Task<ApplicationResult<IngestFiscalDocumentResult>> Handle(
        IngestFiscalDocumentCommand request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var content = request.Content;
        if (content.IsEmpty)
        {
            return ApplicationResult<IngestFiscalDocumentResult>.Failure(ApplicationError.EmptyDocument);
        }

        if (content.Length > maximumBytes)
        {
            return ApplicationResult<IngestFiscalDocumentResult>.Failure(ApplicationError.DocumentTooLarge);
        }

        var original = content.ToArray();
        var hash = ContentHash.Create(Convert.ToHexStringLower(SHA256.HashData(original)));
        var existing = await store.FindByHashAsync(hash, cancellationToken);
        if (existing is not null)
        {
            return Existing(existing.Id);
        }

        var processed = await processor.ProcessAsync(original.ToArray(), cancellationToken);
        if (processed.Error is not null)
        {
            return ApplicationResult<IngestFiscalDocumentResult>.Failure(processed.Error switch
            {
                XmlProcessingError.InvalidXml => ApplicationError.InvalidXml,
                XmlProcessingError.UnsupportedDocumentType => ApplicationError.UnsupportedDocumentType,
                _ => throw new InvalidOperationException("Unknown XML processing result.")
            });
        }

        var identity = processed.Identity
            ?? throw new InvalidOperationException("The XML processor returned no identity.");
        var data = processed.AdministrativeData
            ?? throw new InvalidOperationException("The XML processor returned no administrative data.");
        existing = await store.FindByIdentityAsync(identity, cancellationToken);
        if (existing is not null)
        {
            return existing.ContentHash.Equals(hash)
                ? Existing(existing.Id)
                : ApplicationResult<IngestFiscalDocumentResult>.Failure(ApplicationError.FiscalIdentityConflict);
        }

        var now = timeProvider.GetUtcNow();
        var document = FiscalDocument.Create(identity, hash, data, now);
        var ingestionEvent = new FiscalDocumentIngested(Guid.NewGuid(), document.Id, document.Type, now, 1);
        var written = await store.CreateAsync(document, original, ingestionEvent, cancellationToken);

        return written.Status switch
        {
            IngestionWriteStatus.Created when written.DocumentId == document.Id =>
                ApplicationResult<IngestFiscalDocumentResult>.Success(
                    new IngestFiscalDocumentResult(IngestStatus.Created, document.Id)),
            IngestionWriteStatus.AlreadyExists when written.DocumentId is Guid id && id != Guid.Empty =>
                Existing(id),
            IngestionWriteStatus.FiscalIdentityConflict =>
                ApplicationResult<IngestFiscalDocumentResult>.Failure(ApplicationError.FiscalIdentityConflict),
            _ => throw new InvalidOperationException("The ingestion store returned an invalid result.")
        };
    }

    private static ApplicationResult<IngestFiscalDocumentResult> Existing(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new InvalidOperationException("The ingestion store returned an invalid document identifier.");
        }

        return ApplicationResult<IngestFiscalDocumentResult>.Success(
            new IngestFiscalDocumentResult(IngestStatus.AlreadyExists, id));
    }
}

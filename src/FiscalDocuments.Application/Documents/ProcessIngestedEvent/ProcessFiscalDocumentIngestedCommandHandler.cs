using System.Security.Cryptography;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Documents.Ingest;
using MediatR;

namespace FiscalDocuments.Application.Documents.ProcessIngestedEvent;

public sealed class ProcessFiscalDocumentIngestedCommandHandler(
    IFiscalDocumentEventProcessingStore store,
    IFiscalDocumentXmlProcessor processor)
    : IRequestHandler<ProcessFiscalDocumentIngestedCommand, FiscalDocumentEventProcessingResult>
{
    private readonly IFiscalDocumentEventProcessingStore store =
        store ?? throw new ArgumentNullException(nameof(store));
    private readonly IFiscalDocumentXmlProcessor processor =
        processor ?? throw new ArgumentNullException(nameof(processor));

    public async Task<FiscalDocumentEventProcessingResult> Handle(
        ProcessFiscalDocumentIngestedCommand request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var ingestionEvent = request.IngestionEvent
            ?? throw new ArgumentException("The ingestion event is required.", nameof(request));
        var original = await store.GetOriginalContentAsync(ingestionEvent.DocumentId, cancellationToken);
        if (original is null)
        {
            return MapWriteResult(await store.RecordAsync(ingestionEvent, null, cancellationToken));
        }

        if (original.DocumentType != ingestionEvent.DocumentType)
        {
            return PermanentFailure(FiscalDocumentEventFailureCode.DocumentTypeMismatch);
        }

        var contentHash = Convert.ToHexStringLower(SHA256.HashData(original.Content));
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(contentHash),
                Convert.FromHexString(original.ContentHash.HexValue)))
        {
            return PermanentFailure(FiscalDocumentEventFailureCode.OriginalContentHashMismatch);
        }

        var processed = await processor.ProcessAsync(original.Content, cancellationToken);
        if (processed.Error is not null)
        {
            return PermanentFailure(processed.Error switch
            {
                XmlProcessingError.InvalidXml => FiscalDocumentEventFailureCode.InvalidOriginalXml,
                XmlProcessingError.UnsupportedDocumentType => FiscalDocumentEventFailureCode.UnsupportedOriginalDocument,
                _ => throw new InvalidOperationException("Unknown XML processing result.")
            });
        }

        var identity = processed.Identity
            ?? throw new InvalidOperationException("The XML processor returned no identity.");
        var administrativeData = processed.AdministrativeData
            ?? throw new InvalidOperationException("The XML processor returned no administrative data.");
        if (identity.Type != ingestionEvent.DocumentType)
        {
            return PermanentFailure(FiscalDocumentEventFailureCode.DocumentTypeMismatch);
        }

        if (!identity.Equals(original.Identity))
        {
            return PermanentFailure(FiscalDocumentEventFailureCode.OriginalIdentityMismatch);
        }

        if (administrativeData.TotalAmount is not decimal totalAmount)
        {
            return PermanentFailure(FiscalDocumentEventFailureCode.MissingSummaryAmount);
        }

        var summary = new FiscalDocumentProcessingSummary(
            identity.Type,
            administrativeData.IssuedAt,
            totalAmount,
            administrativeData.StateCode);
        return MapWriteResult(await store.RecordAsync(ingestionEvent, summary, cancellationToken));
    }

    private static FiscalDocumentEventProcessingResult MapWriteResult(EventProcessingWriteResult result) =>
        result.Status switch
        {
            EventProcessingWriteStatus.Recorded =>
                new FiscalDocumentEventProcessingResult(FiscalDocumentEventProcessingStatus.Processed),
            EventProcessingWriteStatus.Duplicate =>
                new FiscalDocumentEventProcessingResult(FiscalDocumentEventProcessingStatus.Duplicate),
            EventProcessingWriteStatus.DocumentDeleted =>
                new FiscalDocumentEventProcessingResult(FiscalDocumentEventProcessingStatus.DocumentDeleted),
            EventProcessingWriteStatus.EventIdentityConflict =>
                PermanentFailure(FiscalDocumentEventFailureCode.EventIdentityConflict),
            EventProcessingWriteStatus.DocumentTypeConflict =>
                PermanentFailure(FiscalDocumentEventFailureCode.DocumentTypeMismatch),
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };

    private static FiscalDocumentEventProcessingResult PermanentFailure(FiscalDocumentEventFailureCode failureCode) =>
        new(FiscalDocumentEventProcessingStatus.PermanentFailure, failureCode);
}

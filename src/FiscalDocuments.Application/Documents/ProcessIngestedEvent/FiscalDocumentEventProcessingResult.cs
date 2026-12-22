namespace FiscalDocuments.Application.Documents.ProcessIngestedEvent;

public enum FiscalDocumentEventProcessingStatus
{
    Processed,
    Duplicate,
    DocumentDeleted,
    PermanentFailure
}

public enum FiscalDocumentEventFailureCode
{
    InvalidOriginalXml,
    UnsupportedOriginalDocument,
    OriginalContentHashMismatch,
    OriginalIdentityMismatch,
    DocumentTypeMismatch,
    MissingSummaryAmount,
    EventIdentityConflict
}

public sealed record FiscalDocumentEventProcessingResult(
    FiscalDocumentEventProcessingStatus Status,
    FiscalDocumentEventFailureCode? FailureCode = null);

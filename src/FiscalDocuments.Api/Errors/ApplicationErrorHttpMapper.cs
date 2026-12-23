using FiscalDocuments.Application.Common.Errors;

namespace FiscalDocuments.Api.Errors;

public sealed record ApplicationErrorHttpMapping(
    int StatusCode,
    string Code,
    string Title,
    string Detail);

public static class ApplicationErrorHttpMapper
{
    public static ApplicationErrorHttpMapping? Map(ApplicationError error) =>
        error switch
        {
            ApplicationError.InvalidInput =>
                new(400, "invalid_input", "Invalid request", "The request is invalid."),
            ApplicationError.EmptyDocument =>
                new(400, "empty_document", "Invalid request", "The document content is empty."),
            ApplicationError.DocumentTooLarge =>
                new(413, "document_too_large", "Content Too Large", "The document exceeds the permitted limit."),
            ApplicationError.InvalidXml =>
                new(400, "invalid_xml", "Invalid request", "The XML document is invalid."),
            ApplicationError.UnsupportedDocumentType =>
                new(400, "unsupported_document_type", "Invalid request", "The document type is not supported."),
            ApplicationError.DocumentNotFound =>
                new(404, "document_not_found", "Not Found", "The requested document was not found."),
            ApplicationError.FiscalIdentityConflict =>
                new(409, "fiscal_identity_conflict", "Conflict", "A document with this fiscal identity already exists."),
            ApplicationError.ConcurrencyConflict =>
                new(412, "concurrency_conflict", "Precondition Failed", "The resource has changed since it was retrieved."),
            ApplicationError.UnauthorizedAdministrativeOperation =>
                new(403, "forbidden", "Forbidden", "The caller is not authorized to perform this operation."),
            ApplicationError.TimestampNotIncreasing =>
                new(500, "internal_error", "Internal Server Error", "An unexpected error occurred."),
            _ => null
        };
}

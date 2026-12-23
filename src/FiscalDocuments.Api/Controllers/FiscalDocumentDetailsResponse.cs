namespace FiscalDocuments.Api.Controllers;

public sealed record FiscalDocumentDetailsResponse(
    Guid Id,
    string Type,
    string IssuerTaxId,
    string? RecipientTaxId,
    string? StateCode,
    DateTimeOffset IssuedAt,
    decimal? TotalAmount,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt);

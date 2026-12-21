using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;

namespace FiscalDocuments.Application.Documents;

public sealed record FiscalDocumentListItem(
    Guid Id,
    FiscalDocumentType Type,
    string IssuerTaxId,
    string? RecipientTaxId,
    string? StateCode,
    DateTimeOffset IssuedAt,
    decimal? TotalAmount)
{
    public override string ToString() => nameof(FiscalDocumentListItem);
}

public sealed record FiscalDocumentDetails(
    Guid Id,
    FiscalDocumentType Type,
    string IssuerTaxId,
    string? RecipientTaxId,
    string? StateCode,
    DateTimeOffset IssuedAt,
    decimal? TotalAmount,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt,
    string Version)
{
    public override string ToString() => nameof(FiscalDocumentDetails);

    public static FiscalDocumentDetails FromDomain(FiscalDocument document, string version)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        return new FiscalDocumentDetails(
            document.Id, document.Type, document.IssuerTaxId, document.RecipientTaxId,
            document.StateCode, document.IssuedAt, document.TotalAmount, document.Description,
            document.CreatedAt, document.UpdatedAt, version);
    }
}

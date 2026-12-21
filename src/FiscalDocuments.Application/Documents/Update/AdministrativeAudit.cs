namespace FiscalDocuments.Application.Documents.Update;

public enum AdministrativeField
{
    IssuerTaxId,
    RecipientTaxId,
    StateCode,
    IssuedAt,
    TotalAmount,
    Description
}

public sealed record AdministrativeAudit(
    Guid AuditId,
    Guid DocumentId,
    string ChangedBy,
    DateTimeOffset ChangedAt,
    IReadOnlyList<AdministrativeField> ChangedFields,
    string Reason)
{
    public override string ToString() => nameof(AdministrativeAudit);
}

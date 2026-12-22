using FiscalDocuments.Domain.Text;

namespace FiscalDocuments.Domain.Entities;

public sealed record FiscalDocumentAdministrativeData
{
    public const int MaximumTaxIdentifierLength = 64;
    public const int MaximumDescriptionLength = 500;

    private FiscalDocumentAdministrativeData(
        string issuerTaxId,
        string? recipientTaxId,
        string? stateCode,
        DateTimeOffset issuedAt,
        decimal? totalAmount,
        string? description)
    {
        IssuerTaxId = issuerTaxId;
        RecipientTaxId = recipientTaxId;
        StateCode = stateCode;
        IssuedAt = issuedAt;
        TotalAmount = totalAmount;
        Description = description;
    }

    public string IssuerTaxId { get; }

    public string? RecipientTaxId { get; }

    public string? StateCode { get; }

    public DateTimeOffset IssuedAt { get; }

    public decimal? TotalAmount { get; }

    public string? Description { get; }

    public static FiscalDocumentAdministrativeData Create(
        string? issuerTaxId,
        DateTimeOffset issuedAt,
        string? recipientTaxId = null,
        string? stateCode = null,
        decimal? totalAmount = null,
        string? description = null)
    {
        var normalizedIssuerTaxId = NormalizeTaxIdentifier(issuerTaxId, nameof(issuerTaxId));
        var normalizedRecipientTaxId = recipientTaxId is null
            ? null
            : NormalizeTaxIdentifier(recipientTaxId, nameof(recipientTaxId));
        var normalizedStateCode = NormalizeStateCode(stateCode);
        var normalizedDescription = NormalizeDescription(description);

        if (issuedAt == default)
        {
            throw new ArgumentOutOfRangeException(nameof(issuedAt), "An issue date is required.");
        }

        return new FiscalDocumentAdministrativeData(
            normalizedIssuerTaxId,
            normalizedRecipientTaxId,
            normalizedStateCode,
            issuedAt,
            totalAmount,
            normalizedDescription);
    }

    public override string ToString()
    {
        return nameof(FiscalDocumentAdministrativeData);
    }

    private static string NormalizeTaxIdentifier(string? value, string parameterName)
    {
        if (value is null)
        {
            throw new ArgumentNullException(parameterName);
        }

        var normalizedValue = value.Trim();

        if (normalizedValue.Length == 0
            || normalizedValue.Length > MaximumTaxIdentifierLength
            || normalizedValue.Any(char.IsControl)
            || !UnicodeText.IsWellFormedWithoutNull(normalizedValue))
        {
            throw new ArgumentException(
                "The tax identifier is empty, too long, or contains invalid characters.",
                parameterName);
        }

        return normalizedValue;
    }

    private static string? NormalizeStateCode(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var normalizedValue = value.Trim().ToUpperInvariant();

        if (!IsBrazilianStateCode(normalizedValue))
        {
            throw new ArgumentException("The state code is not a Brazilian federative unit.", nameof(value));
        }

        return normalizedValue;
    }

    private static bool IsBrazilianStateCode(string value)
    {
        return value is "AC" or "AL" or "AP" or "AM" or "BA" or "CE" or "DF" or "ES" or "GO"
            or "MA" or "MT" or "MS" or "MG" or "PA" or "PB" or "PR" or "PE" or "PI"
            or "RJ" or "RN" or "RS" or "RO" or "RR" or "SC" or "SP" or "SE" or "TO";
    }

    private static string? NormalizeDescription(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var normalizedValue = value.Trim();

        if (normalizedValue.Length == 0
            || normalizedValue.Length > MaximumDescriptionLength
            || !UnicodeText.IsWellFormedWithoutNull(normalizedValue))
        {
            throw new ArgumentException(
                "The description must contain between 1 and 500 valid characters.",
                nameof(value));
        }

        return normalizedValue;
    }
}

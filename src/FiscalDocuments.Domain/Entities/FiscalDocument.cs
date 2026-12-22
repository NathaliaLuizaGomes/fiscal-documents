using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.Domain.Entities;

public sealed class FiscalDocument
{
    private FiscalDocument(
        Guid id,
        FiscalIdentity identity,
        ContentHash contentHash,
        FiscalDocumentAdministrativeData administrativeData,
        DateTimeOffset createdAt)
    {
        Id = id;
        Identity = identity;
        ContentHash = contentHash;
        IssuerTaxId = administrativeData.IssuerTaxId;
        RecipientTaxId = administrativeData.RecipientTaxId;
        StateCode = administrativeData.StateCode;
        IssuedAt = administrativeData.IssuedAt;
        TotalAmount = administrativeData.TotalAmount;
        Description = administrativeData.Description;
        CreatedAt = createdAt;
    }

    public Guid Id { get; }

    public FiscalDocumentType Type => Identity.Type;

    public FiscalIdentity Identity { get; }

    public ContentHash ContentHash { get; }

    public string IssuerTaxId { get; private set; }

    public string? RecipientTaxId { get; private set; }

    public string? StateCode { get; private set; }

    public DateTimeOffset IssuedAt { get; private set; }

    public decimal? TotalAmount { get; private set; }

    public string? Description { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset? UpdatedAt { get; private set; }

    public static FiscalDocument Create(
        FiscalIdentity? identity,
        ContentHash? contentHash,
        FiscalDocumentAdministrativeData? administrativeData,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(contentHash);
        ArgumentNullException.ThrowIfNull(administrativeData);

        ValidateUtcTimestamp(createdAt, nameof(createdAt));

        return new FiscalDocument(
            Guid.NewGuid(),
            identity,
            contentHash,
            administrativeData,
            createdAt);
    }

    public static FiscalDocument Reconstitute(
        Guid id,
        FiscalIdentity? identity,
        ContentHash? contentHash,
        FiscalDocumentAdministrativeData? administrativeData,
        DateTimeOffset createdAt,
        DateTimeOffset? updatedAt)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(nameof(id));
        }

        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(contentHash);
        ArgumentNullException.ThrowIfNull(administrativeData);
        ValidateUtcTimestamp(createdAt, nameof(createdAt));

        if (updatedAt is not null)
        {
            ValidateUtcTimestamp(updatedAt.Value, nameof(updatedAt));
            if (updatedAt.Value <= createdAt)
            {
                throw new ArgumentOutOfRangeException(nameof(updatedAt));
            }
        }

        return new FiscalDocument(id, identity, contentHash, administrativeData, createdAt)
        {
            UpdatedAt = updatedAt
        };
    }

    public bool UpdateAdministrativeData(
        FiscalDocumentAdministrativeData administrativeData,
        DateTimeOffset updatedAt)
    {
        ArgumentNullException.ThrowIfNull(administrativeData);

        if (HasSameAdministrativeData(administrativeData))
        {
            return false;
        }

        ValidateUtcTimestamp(updatedAt, nameof(updatedAt));

        if (updatedAt <= CreatedAt || (UpdatedAt is not null && updatedAt <= UpdatedAt.Value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(updatedAt),
                "The update timestamp must be later than the previous document timestamp.");
        }

        IssuerTaxId = administrativeData.IssuerTaxId;
        RecipientTaxId = administrativeData.RecipientTaxId;
        StateCode = administrativeData.StateCode;
        IssuedAt = administrativeData.IssuedAt;
        TotalAmount = administrativeData.TotalAmount;
        Description = administrativeData.Description;
        UpdatedAt = updatedAt;

        return true;
    }

    private bool HasSameAdministrativeData(FiscalDocumentAdministrativeData administrativeData)
    {
        return StringComparer.Ordinal.Equals(IssuerTaxId, administrativeData.IssuerTaxId)
            && StringComparer.Ordinal.Equals(RecipientTaxId, administrativeData.RecipientTaxId)
            && StringComparer.Ordinal.Equals(StateCode, administrativeData.StateCode)
            && IssuedAt.EqualsExact(administrativeData.IssuedAt)
            && TotalAmount == administrativeData.TotalAmount
            && StringComparer.Ordinal.Equals(Description, administrativeData.Description);
    }

    private static void ValidateUtcTimestamp(DateTimeOffset timestamp, string parameterName)
    {
        if (timestamp == default)
        {
            throw new ArgumentOutOfRangeException(parameterName, "A timestamp is required.");
        }

        if (timestamp.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Application timestamps must use UTC.", parameterName);
        }
    }
}

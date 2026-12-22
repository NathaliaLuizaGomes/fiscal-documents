using System.Globalization;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Persistence.Models;

namespace FiscalDocuments.Infrastructure.Persistence.Mapping;

public static class FiscalDocumentMapper
{
    public static FiscalDocumentRecord ToRecord(FiscalDocument document, Guid version)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (version == Guid.Empty)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }

        return new FiscalDocumentRecord
        {
            Id = document.Id,
            DocumentType = (int)document.Type,
            FiscalIdentity = document.Identity.CanonicalValue,
            ContentHash = document.ContentHash.HexValue,
            IssuerTaxId = document.IssuerTaxId,
            RecipientTaxId = document.RecipientTaxId,
            StateCode = document.StateCode,
            IssuedAtUtcTicks = document.IssuedAt.UtcTicks,
            IssuedAtOffsetMinutes = checked((short)document.IssuedAt.Offset.TotalMinutes),
            TotalAmount = document.TotalAmount,
            Description = document.Description,
            CreatedAtUtcTicks = document.CreatedAt.UtcTicks,
            UpdatedAtUtcTicks = document.UpdatedAt?.UtcTicks,
            Version = version
        };
    }

    public static FiscalDocument ToDomain(FiscalDocumentRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        _ = record.Version;
        var type = (FiscalDocumentType)record.DocumentType;
        var identity = ParseIdentity(type, record.FiscalIdentity);
        var issuedAt = new DateTimeOffset(record.IssuedAtUtcTicks, TimeSpan.Zero)
            .ToOffset(TimeSpan.FromMinutes(record.IssuedAtOffsetMinutes));
        var administrativeData = FiscalDocumentAdministrativeData.Create(
            record.IssuerTaxId, issuedAt, record.RecipientTaxId, record.StateCode,
            record.TotalAmount, record.Description);
        var hash = ContentHash.Create(record.ContentHash);
        if (!StringComparer.Ordinal.Equals(administrativeData.IssuerTaxId, record.IssuerTaxId)
            || !StringComparer.Ordinal.Equals(administrativeData.RecipientTaxId, record.RecipientTaxId)
            || !StringComparer.Ordinal.Equals(administrativeData.StateCode, record.StateCode)
            || !StringComparer.Ordinal.Equals(administrativeData.Description, record.Description)
            || !StringComparer.Ordinal.Equals(hash.HexValue, record.ContentHash))
        {
            throw new InvalidOperationException("The persisted document data is not canonical.");
        }

        var createdAt = new DateTimeOffset(record.CreatedAtUtcTicks, TimeSpan.Zero);
        DateTimeOffset? updatedAt = record.UpdatedAtUtcTicks is long ticks
            ? new DateTimeOffset(ticks, TimeSpan.Zero)
            : null;

        return FiscalDocument.Reconstitute(
            record.Id, identity, hash, administrativeData, createdAt, updatedAt);
    }

    private static FiscalIdentity ParseIdentity(FiscalDocumentType type, string canonicalValue)
    {
        ArgumentNullException.ThrowIfNull(canonicalValue);
        FiscalIdentity identity;
        if (type == FiscalDocumentType.NFSe)
        {
            if (!canonicalValue.StartsWith("NFSE|", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The persisted fiscal identity is invalid.");
            }

            var position = 5;
            var scope = ReadPart(canonicalValue, ref position);
            if (position >= canonicalValue.Length || canonicalValue[position++] != '|')
            {
                throw new InvalidOperationException("The persisted fiscal identity is invalid.");
            }

            var identifier = ReadPart(canonicalValue, ref position);
            if (position != canonicalValue.Length)
            {
                throw new InvalidOperationException("The persisted fiscal identity is invalid.");
            }

            identity = FiscalIdentity.CreateNfse(scope, identifier);
        }
        else
        {
            identity = FiscalIdentity.Create(type, canonicalValue);
        }

        if (!StringComparer.Ordinal.Equals(identity.CanonicalValue, canonicalValue))
        {
            throw new InvalidOperationException("The persisted fiscal identity is not canonical.");
        }

        return identity;
    }

    private static string ReadPart(string value, ref int position)
    {
        var separator = value.IndexOf(':', position);
        if (separator < 0
            || !int.TryParse(value.AsSpan(position, separator - position), NumberStyles.None,
                CultureInfo.InvariantCulture, out var length)
            || length <= 0
            || length > value.Length - separator - 1)
        {
            throw new InvalidOperationException("The persisted fiscal identity is invalid.");
        }

        position = separator + 1;
        var part = value.Substring(position, length);
        position += length;
        return part;
    }
}

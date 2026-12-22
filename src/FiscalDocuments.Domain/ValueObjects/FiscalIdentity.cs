using System.Globalization;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.Text;

namespace FiscalDocuments.Domain.ValueObjects;

public sealed class FiscalIdentity : IEquatable<FiscalIdentity>
{
    public const int AccessKeyLength = 44;
    public const int MaximumNfseOriginScopeLength = 128;
    public const int MaximumNfseIdentifierLength = 512;

    private FiscalIdentity(FiscalDocumentType type, string canonicalValue)
    {
        Type = type;
        CanonicalValue = canonicalValue;
    }

    public FiscalDocumentType Type { get; }

    public string CanonicalValue { get; }

    public static FiscalIdentity Create(FiscalDocumentType type, string? canonicalValue)
    {
        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), "The fiscal document type is not supported.");
        }

        if (type == FiscalDocumentType.NFSe)
        {
            throw new ArgumentException(
                "Use CreateNfse to provide an origin scope for an NFSe identity.",
                nameof(type));
        }

        if (canonicalValue is null)
        {
            throw new ArgumentNullException(nameof(canonicalValue));
        }

        var normalizedValue = canonicalValue.Trim();

        if (normalizedValue.Length != AccessKeyLength || !ContainsOnlyAsciiDigits(normalizedValue))
        {
            throw new ArgumentException(
                "NFe and CTe identities must contain exactly 44 ASCII digits.",
                nameof(canonicalValue));
        }

        return new FiscalIdentity(type, normalizedValue);
    }

    public static FiscalIdentity CreateNfse(string? originScope, string? canonicalIdentifier)
    {
        var normalizedScope = NormalizeNfsePart(
            originScope,
            MaximumNfseOriginScopeLength,
            nameof(originScope));
        var normalizedIdentifier = NormalizeNfsePart(
            canonicalIdentifier,
            MaximumNfseIdentifierLength,
            nameof(canonicalIdentifier));

        var canonicalValue = string.Create(
            CultureInfo.InvariantCulture,
            $"NFSE|{normalizedScope.Length}:{normalizedScope}|{normalizedIdentifier.Length}:{normalizedIdentifier}");

        return new FiscalIdentity(FiscalDocumentType.NFSe, canonicalValue);
    }

    public bool Equals(FiscalIdentity? other)
    {
        return other is not null
            && Type == other.Type
            && StringComparer.Ordinal.Equals(CanonicalValue, other.CanonicalValue);
    }

    public override bool Equals(object? obj)
    {
        return obj is FiscalIdentity other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Type, StringComparer.Ordinal.GetHashCode(CanonicalValue));
    }

    public override string ToString()
    {
        return nameof(FiscalIdentity);
    }

    private static bool ContainsOnlyAsciiDigits(string value)
    {
        foreach (var character in value)
        {
            if (character is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeNfsePart(string? value, int maximumLength, string parameterName)
    {
        if (value is null)
        {
            throw new ArgumentNullException(parameterName);
        }

        var normalizedValue = value.Trim();

        if (normalizedValue.Length == 0
            || normalizedValue.Length > maximumLength
            || normalizedValue.Any(char.IsControl)
            || !UnicodeText.IsWellFormedWithoutNull(normalizedValue))
        {
            throw new ArgumentException(
                "The NFSe identity component is empty, too long, or contains invalid characters.",
                parameterName);
        }

        return normalizedValue;
    }
}

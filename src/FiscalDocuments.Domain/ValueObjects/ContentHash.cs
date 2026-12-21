namespace FiscalDocuments.Domain.ValueObjects;

public sealed class ContentHash : IEquatable<ContentHash>
{
    public const int Sha256HexLength = 64;

    private ContentHash(string value)
    {
        HexValue = value;
    }

    public string HexValue { get; }

    public static ContentHash Create(string? value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (value.Length != Sha256HexLength || !ContainsOnlyAsciiHexDigits(value))
        {
            throw new ArgumentException(
                "A SHA-256 hash must contain exactly 64 hexadecimal characters.",
                nameof(value));
        }

        return new ContentHash(value.ToLowerInvariant());
    }

    public bool Equals(ContentHash? other)
    {
        return other is not null && StringComparer.Ordinal.Equals(HexValue, other.HexValue);
    }

    public override bool Equals(object? obj)
    {
        return obj is ContentHash other && Equals(other);
    }

    public override int GetHashCode()
    {
        return StringComparer.Ordinal.GetHashCode(HexValue);
    }

    public override string ToString()
    {
        return nameof(ContentHash);
    }

    private static bool ContainsOnlyAsciiHexDigits(string value)
    {
        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9')
                and not (>= 'a' and <= 'f')
                and not (>= 'A' and <= 'F'))
            {
                return false;
            }
        }

        return true;
    }
}

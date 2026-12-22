using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace FiscalDocuments.Api.Security;

public sealed class ApiKeyAuthenticationOptionsValidator : IValidateOptions<ApiKeyAuthenticationOptions>
{
    private const int KeyByteLength = 32;
    private const int EncodedKeyLength = 44;

    public ValidateOptionsResult Validate(string? name, ApiKeyAuthenticationOptions options)
    {
        if (!IsValidKey(options.OperationalKey) || !IsValidKey(options.AdministrativeKey))
        {
            return ValidateOptionsResult.Fail("API key authentication configuration is invalid.");
        }

        var operationalDigest = SHA256.HashData(Encoding.UTF8.GetBytes(options.OperationalKey));
        var administrativeDigest = SHA256.HashData(Encoding.UTF8.GetBytes(options.AdministrativeKey));
        if (CryptographicOperations.FixedTimeEquals(operationalDigest, administrativeDigest))
        {
            return ValidateOptionsResult.Fail("API key authentication configuration is invalid.");
        }

        return ValidateOptionsResult.Success;
    }

    private static bool IsValidKey(string? key)
    {
        if (key is null || key.Length != EncodedKeyLength)
        {
            return false;
        }

        Span<byte> decoded = stackalloc byte[KeyByteLength];
        return Convert.TryFromBase64String(key, decoded, out var bytesWritten)
            && bytesWritten == KeyByteLength
            && string.Equals(Convert.ToBase64String(decoded), key, StringComparison.Ordinal);
    }
}

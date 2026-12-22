using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace FiscalDocuments.Api.Security;

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<ApiKeyAuthenticationOptions> keyOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const int MaximumKeyLength = 44;

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Context.RequestAborted.IsCancellationRequested)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (!Request.Headers.TryGetValue(ApiKeyAuthenticationDefaults.HeaderName, out var values)
            || values.Count != 1
            || string.IsNullOrEmpty(values[0])
            || values[0]!.Length > MaximumKeyLength)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var suppliedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(values[0]!));
        var configuredKeys = keyOptions.Value;
        var operationalDigest = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKeys.OperationalKey));
        var administrativeDigest = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKeys.AdministrativeKey));
        var matchesOperational = CryptographicOperations.FixedTimeEquals(suppliedDigest, operationalDigest);
        var matchesAdministrative = CryptographicOperations.FixedTimeEquals(suppliedDigest, administrativeDigest);

        if (!matchesOperational && !matchesAdministrative)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var profile = matchesAdministrative
            ? ApiKeyAuthenticationDefaults.AdministrativeProfile
            : ApiKeyAuthenticationDefaults.OperationalProfile;
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, $"fiscal-documents:{profile}"),
            new(ApiKeyAuthenticationDefaults.ProfileClaim, profile),
            new(ApiKeyAuthenticationDefaults.PermissionClaim, ApiKeyAuthenticationDefaults.OperationalPermission),
            new(ApiKeyAuthenticationDefaults.PermissionClaim, ApiKeyAuthenticationDefaults.IngestPermission)
        };
        if (matchesAdministrative)
        {
            claims.Add(new Claim(
                ApiKeyAuthenticationDefaults.PermissionClaim,
                ApiKeyAuthenticationDefaults.WritePermission));
        }

        var identity = new ClaimsIdentity(claims, ApiKeyAuthenticationDefaults.Scheme);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, ApiKeyAuthenticationDefaults.Scheme);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers["WWW-Authenticate"] = $"{ApiKeyAuthenticationDefaults.Scheme} realm=\"FiscalDocuments\"";
        return Task.CompletedTask;
    }
}

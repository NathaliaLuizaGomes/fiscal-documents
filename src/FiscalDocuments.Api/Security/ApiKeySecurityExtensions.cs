using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace FiscalDocuments.Api.Security;

public static class ApiKeySecurityExtensions
{
    public static IServiceCollection AddApiKeySecurity(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<ApiKeyAuthenticationOptions>, ApiKeyAuthenticationOptionsValidator>();
        services.AddOptions<ApiKeyAuthenticationOptions>()
            .Bind(configuration.GetSection(ApiKeyAuthenticationDefaults.ConfigurationSection))
            .ValidateOnStart();

        services.AddAuthentication(ApiKeyAuthenticationDefaults.Scheme)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationDefaults.Scheme,
                _ => { });
        services.AddAuthorization(options =>
        {
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
            AddPermissionPolicy(options, ApiKeyAuthenticationDefaults.OperationalPermission);
            AddPermissionPolicy(options, ApiKeyAuthenticationDefaults.IngestPermission);
            AddPermissionPolicy(options, ApiKeyAuthenticationDefaults.WritePermission);
        });

        return services;
    }

    private static void AddPermissionPolicy(AuthorizationOptions options, string permission)
    {
        options.AddPolicy(
            permission,
            policy => policy.RequireAuthenticatedUser()
                .RequireClaim(ApiKeyAuthenticationDefaults.PermissionClaim, permission));
    }
}

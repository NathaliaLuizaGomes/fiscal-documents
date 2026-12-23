using System.Collections.Concurrent;
using System.Security.Claims;
using FiscalDocuments.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace FiscalDocuments.IntegrationTests.Api;

internal sealed class FiscalDocumentsApiFactory(
    string connectionString,
    string? operationalKey = ApiKeyAuthenticationTests.OperationalKey,
    string? administrativeKey = ApiKeyAuthenticationTests.AdministrativeKey,
    string environment = "Development",
    bool removeIngestPermission = false,
    bool removeReadPermission = false,
    TimeProvider? timeProvider = null)
    : WebApplicationFactory<Program>
{
    internal ConcurrentQueue<string> LogMessages { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("ConnectionStrings:FiscalDocuments", connectionString);
        builder.ConfigureLogging(logging => logging.AddProvider(new CapturingLoggerProvider(LogMessages)));
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ConnectionStrings:FiscalDocuments"] = connectionString
            };
            settings[$"{ApiKeyAuthenticationDefaults.ConfigurationSection}:OperationalKey"] =
                operationalKey ?? string.Empty;
            settings[$"{ApiKeyAuthenticationDefaults.ConfigurationSection}:AdministrativeKey"] =
                administrativeKey ?? string.Empty;

            configuration.AddInMemoryCollection(settings);
        });
        builder.ConfigureTestServices(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(AuthorizationTestController).Assembly);
            if (timeProvider is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(timeProvider);
            }

            if (removeIngestPermission)
            {
                services.AddTransient<IClaimsTransformation, WithoutIngestPermissionClaimsTransformation>();
            }

            if (removeReadPermission)
            {
                services.AddTransient<IClaimsTransformation, WithoutReadPermissionClaimsTransformation>();
            }
        });
    }

    internal sealed class WithoutIngestPermissionClaimsTransformation : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            var identities = principal.Identities.Select(identity => new ClaimsIdentity(
                identity.Claims.Where(claim =>
                    claim.Type != ApiKeyAuthenticationDefaults.PermissionClaim
                    || claim.Value != ApiKeyAuthenticationDefaults.IngestPermission),
                identity.AuthenticationType,
                identity.NameClaimType,
                identity.RoleClaimType));
            return Task.FromResult(new ClaimsPrincipal(identities));
        }
    }

    internal sealed class WithoutReadPermissionClaimsTransformation : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            var identities = principal.Identities.Select(identity => new ClaimsIdentity(
                identity.Claims.Where(claim =>
                    claim.Type != ApiKeyAuthenticationDefaults.PermissionClaim
                    || claim.Value != ApiKeyAuthenticationDefaults.OperationalPermission),
                identity.AuthenticationType,
                identity.NameClaimType,
                identity.RoleClaimType));
            return Task.FromResult(new ClaimsPrincipal(identities));
        }
    }
}

internal sealed class CapturingLoggerProvider(ConcurrentQueue<string> messages) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, messages);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string categoryName, ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            messages.Enqueue(exception is null
                ? $"{categoryName}: {message}"
                : $"{categoryName}: {message} {exception}");
        }
    }
}

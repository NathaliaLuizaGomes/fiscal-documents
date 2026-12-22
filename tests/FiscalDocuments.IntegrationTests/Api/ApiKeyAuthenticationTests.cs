using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FiscalDocuments.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FiscalDocuments.IntegrationTests.Api;

[TestFixture]
[NonParallelizable]
public sealed class ApiKeyAuthenticationTests
{
    internal const string OperationalKey = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    internal const string AdministrativeKey = "ICEiIyQlJicoKSorLC0uLzAxMjM0NTY3ODk6Ozw9Pj8=";

    private const string ConnectionString =
        "Host=127.0.0.1;Port=1;Database=fiscal_test;Username=fiscal_test;Password=synthetic";
    private FiscalDocumentsApiFactory factory = null!;
    private HttpClient client = null!;

    [OneTimeSetUp]
    public void StartApi()
    {
        factory = new FiscalDocumentsApiFactory(ConnectionString);
        client = factory.CreateClient();
    }

    [OneTimeTearDown]
    public void StopApi()
    {
        client.Dispose();
        factory.Dispose();
    }

    [Test]
    public async Task MissingApiKey_ReturnsSanitizedUnauthorizedWithChallenge()
    {
        using var response = await client.GetAsync("/__test/authorization/read");
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Headers.WwwAuthenticate, Has.Some.Matches<AuthenticationHeaderValue>(
            challenge => challenge.Scheme == ApiKeyAuthenticationDefaults.Scheme));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        Assert.That(body, Does.Not.Contain(OperationalKey));
        Assert.That(body, Does.Not.Contain(AdministrativeKey));
    }

    [TestCase("")]
    [TestCase("invalid-synthetic-key")]
    [TestCase("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task InvalidOrExcessiveApiKey_ReturnsUnauthorized(string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/__test/authorization/read");
        request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationDefaults.HeaderName, key);

        using var response = await client.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task DuplicateApiKeyHeaders_ReturnUnauthorized()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/__test/authorization/read");
        request.Headers.TryAddWithoutValidation(
            ApiKeyAuthenticationDefaults.HeaderName,
            [OperationalKey, OperationalKey]);

        using var response = await client.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ApiKeyInQueryOrCookie_IsNotAccepted()
    {
        using var queryResponse = await client.GetAsync(
            $"/__test/authorization/read?apiKey={Uri.EscapeDataString(OperationalKey)}");
        using var cookieRequest = new HttpRequestMessage(HttpMethod.Get, "/__test/authorization/read");
        cookieRequest.Headers.Add("Cookie", $"{ApiKeyAuthenticationDefaults.HeaderName}={OperationalKey}");
        using var cookieResponse = await client.SendAsync(cookieRequest);

        Assert.That(queryResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(cookieResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(string.Join(Environment.NewLine, factory.LogMessages), Does.Not.Contain(OperationalKey));
    }

    [Test]
    public async Task OperationalKey_GrantsReadAndIngestButNotWrite()
    {
        using var read = await SendAuthorizedAsync("read", OperationalKey);
        using var ingest = await SendAuthorizedAsync("ingest", OperationalKey);
        using var write = await SendAuthorizedAsync("write", OperationalKey);

        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(ingest.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(write.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        var forbiddenBody = await write.Content.ReadAsStringAsync();
        Assert.That(write.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        Assert.That(forbiddenBody, Does.Not.Contain(OperationalKey));
    }

    [Test]
    public async Task AdministrativeKey_GrantsReadIngestAndWrite()
    {
        using var read = await SendAuthorizedAsync("read", AdministrativeKey);
        using var ingest = await SendAuthorizedAsync("ingest", AdministrativeKey);
        using var write = await SendAuthorizedAsync("write", AdministrativeKey);

        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(ingest.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(write.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = await write.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("fiscal-documents:administrative"));
        Assert.That(body, Does.Not.Contain(AdministrativeKey));
    }

    [Test]
    public async Task ClientIdentityHeaders_CannotChangeServerIssuedActorOrPermissions()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/__test/authorization/write");
        request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationDefaults.HeaderName, OperationalKey);
        request.Headers.TryAddWithoutValidation("X-Actor", "forged-administrator");
        request.Headers.TryAddWithoutValidation("X-Profile", "administrative");
        request.Headers.TryAddWithoutValidation("X-Permissions", ApiKeyAuthenticationDefaults.WritePermission);

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(body, Does.Not.Contain("forged-administrator"));
        Assert.That(body, Does.Not.Contain(OperationalKey));
    }

    [Test]
    public async Task AuthenticatedRequest_ProvidesStableServerIdentityToCurrentActor()
    {
        using var response = await SendAuthorizedAsync("read", OperationalKey);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(
            body.RootElement.GetProperty("actorId").GetString(),
            Is.EqualTo("fiscal-documents:operational"));
        Assert.That(
            body.RootElement.GetProperty("profile").GetString(),
            Is.EqualTo(ApiKeyAuthenticationDefaults.OperationalProfile));
        Assert.That(body.RootElement.GetRawText(), Does.Not.Contain(OperationalKey));
    }

    [Test]
    public async Task AnonymousEndpoint_HasNoCurrentActor()
    {
        using var response = await client.GetAsync("/__test/authorization/anonymous-actor");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.RootElement.GetProperty("actorId").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task FallbackPolicy_RequiresAuthenticationForUnmarkedEndpoints()
    {
        using var anonymous = await client.GetAsync("/__test/authorization/fallback");
        using var authorized = await SendAuthorizedAsync("fallback", OperationalKey);

        Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(authorized.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task HealthChecksRemainAnonymous()
    {
        using var response = await client.GetAsync("/health/live");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SwaggerDocumentsApiKeyWithoutPersistingAuthorization()
    {
        using var documentResponse = await client.GetAsync("/swagger/v1/swagger.json");
        using var document = JsonDocument.Parse(await documentResponse.Content.ReadAsStringAsync());
        var securitySchemes = document.RootElement
            .GetProperty("components")
            .GetProperty("securitySchemes");
        var apiKeyScheme = securitySchemes.GetProperty(ApiKeyAuthenticationDefaults.Scheme);
        using var uiResponse = await client.GetAsync("/swagger/index.html");
        var ui = await uiResponse.Content.ReadAsStringAsync();

        Assert.That(documentResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(apiKeyScheme.GetProperty("type").GetString(), Is.EqualTo("apiKey"));
        Assert.That(apiKeyScheme.GetProperty("name").GetString(), Is.EqualTo(ApiKeyAuthenticationDefaults.HeaderName));
        Assert.That(apiKeyScheme.GetProperty("in").GetString(), Is.EqualTo("header"));
        Assert.That(document.RootElement.GetProperty("security").GetArrayLength(), Is.EqualTo(1));
        Assert.That(uiResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(ui, Does.Not.Contain("persistAuthorization: true"));
    }

    [Test]
    public async Task Swagger_IsNotServedOutsideDevelopment()
    {
        using var productionFactory = new FiscalDocumentsApiFactory(
            ConnectionString,
            OperationalKey,
            AdministrativeKey,
            "Production");
        using var productionClient = productionFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/swagger/v1/swagger.json");
        request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationDefaults.HeaderName, AdministrativeKey);
        using var response = await productionClient.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public void MissingApiKeyConfiguration_FailsStartupWithoutRevealingConfiguration()
    {
        using var invalidFactory = new FiscalDocumentsApiFactory(ConnectionString, null, null);

        var exception = Assert.Throws<OptionsValidationException>(() => invalidFactory.CreateClient());

        Assert.That(exception!.ToString(), Does.Contain("API key authentication configuration is invalid."));
        Assert.That(exception.ToString(), Does.Not.Contain(OperationalKey));
    }

    [Test]
    public void InvalidApiKeyConfiguration_FailsStartupWithoutRevealingConfiguration()
    {
        const string invalidKey = "not-a-random-api-key";
        using var invalidFactory = new FiscalDocumentsApiFactory(ConnectionString, invalidKey, AdministrativeKey);

        var exception = Assert.Throws<OptionsValidationException>(() => invalidFactory.CreateClient());

        Assert.That(exception!.ToString(), Does.Contain("API key authentication configuration is invalid."));
        Assert.That(exception.ToString(), Does.Not.Contain(invalidKey));
    }

    [Test]
    public void DuplicateProfileKeys_FailStartup()
    {
        using var invalidFactory = new FiscalDocumentsApiFactory(ConnectionString, OperationalKey, OperationalKey);

        var exception = Assert.Throws<OptionsValidationException>(() => invalidFactory.CreateClient());

        Assert.That(exception!.ToString(), Does.Contain("API key authentication configuration is invalid."));
        Assert.That(exception.ToString(), Does.Not.Contain(OperationalKey));
    }

    [Test]
    public async Task CancelledRequestAuthentication_ReturnsNoResult()
    {
        using var scope = factory.Services.CreateScope();
        var schemeProvider = scope.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>();
        var handlerProvider = scope.ServiceProvider.GetRequiredService<IAuthenticationHandlerProvider>();
        var scheme = await schemeProvider.GetSchemeAsync(ApiKeyAuthenticationDefaults.Scheme);
        var context = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider
        };
        context.RequestAborted = new CancellationToken(canceled: true);

        var handler = await handlerProvider.GetHandlerAsync(context, scheme!.Name);
        var result = await handler!.AuthenticateAsync();

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.None, Is.True);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(string endpoint, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/__test/authorization/{endpoint}");
        request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationDefaults.HeaderName, key);
        return await client.SendAsync(request);
    }
}

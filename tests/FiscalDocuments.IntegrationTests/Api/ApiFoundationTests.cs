using System.Security.Claims;
using System.Text.Json;
using FiscalDocuments.Api.Errors;
using FiscalDocuments.Api.Health;
using FiscalDocuments.Api.Security;
using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Infrastructure.Messaging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FiscalDocuments.IntegrationTests.Api;

[TestFixture]
[NonParallelizable]
public sealed class ApiFoundationTests
{
    private FiscalDocumentsApiFactory factory = null!;
    private HttpClient client = null!;

    [OneTimeSetUp]
    public void StartApi()
    {
        factory = new FiscalDocumentsApiFactory(
            "Host=127.0.0.1;Port=1;Database=fiscal_test;Username=fiscal_test;Password=synthetic");
        client = factory.CreateClient();
    }

    [OneTimeTearDown]
    public void StopApi()
    {
        client.Dispose();
        factory.Dispose();
    }

    [Test]
    public async Task LiveHealthCheck_DoesNotRequireDatabase()
    {
        using var response = await client.GetAsync("/health/live");

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        Assert.That(body.RootElement.GetProperty("status").GetString(), Is.EqualTo("Healthy"));
    }

    [Test]
    public async Task ReadyHealthCheck_ReturnsSanitizedUnavailableStatus()
    {
        using var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.ServiceUnavailable));
        Assert.That(body, Does.Contain("Unhealthy"));
        Assert.That(body, Does.Not.Contain("127.0.0.1"));
        Assert.That(body, Does.Not.Contain("synthetic"));
    }

    [Test]
    public void ReadinessHealthCheck_PropagatesRequestCancellation()
    {
        var check = new PostgreSqlReadinessHealthCheck(factory.Services.GetRequiredService<IServiceScopeFactory>());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await check.CheckHealthAsync(new HealthCheckContext(), cancellation.Token));
    }

    [Test]
    public async Task Swagger_IsAvailableInDevelopmentAndDocumentsAllImplementedBusinessRoutes()
    {
        using var response = await client.GetAsync("/swagger/v1/swagger.json");
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
        Assert.That(body, Does.Contain("\"title\": \"Fiscal Documents API\""));
        Assert.That(body, Does.Contain("\"/api/v1/fiscal-documents\""));
        Assert.That(body, Does.Contain("\"multipart/form-data\""));
        Assert.That(body, Does.Contain("\"format\": \"binary\""));

        var itemPath = document.RootElement.GetProperty("paths")
            .GetProperty("/api/v1/fiscal-documents/{id}");
        var put = itemPath.GetProperty("put");
        var delete = itemPath.GetProperty("delete");
        var ifMatch = put.GetProperty("parameters").EnumerateArray()
            .Single(parameter => parameter.GetProperty("name").GetString() == "If-Match");
        var updateSchemaReference = put.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");
        Assert.That(updateSchemaReference.GetProperty("$ref").GetString(),
            Is.EqualTo("#/components/schemas/FiscalDocumentUpdateRequest"));
        var updateSchema = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("FiscalDocumentUpdateRequest");
        var requiredUpdateFields = updateSchema.GetProperty("required")
            .EnumerateArray().Select(property => property.GetString()).ToArray();
        Assert.That(updateSchema.GetProperty("additionalProperties").GetBoolean(), Is.False);

        Assert.That(put.GetProperty("description").GetString(),
            Does.Contain("Operação administrativa destinada ao suporte interno"));
        Assert.That(put.GetProperty("description").GetString(), Does.Contain("FiscalDocuments.Write"));
        Assert.That(ifMatch.GetProperty("required").GetBoolean(), Is.True);
        Assert.That(requiredUpdateFields, Is.EquivalentTo(new[]
        {
            "issuerTaxId", "issuedAt", "recipientTaxId", "stateCode", "totalAmount", "description", "reason"
        }));
        Assert.That(put.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .TryGetProperty("ETag", out _),
            Is.True);
        Assert.That(put.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .GetProperty("Cache-Control").GetProperty("description").GetString(),
            Does.Contain("no-store"));
        Assert.That(delete.GetProperty("responses").TryGetProperty("204", out _), Is.True);
        Assert.That(delete.GetProperty("description").GetString(), Does.Contain("Não exige justificativa"));
        Assert.That(delete.GetProperty("parameters").EnumerateArray()
                .Single(parameter => parameter.GetProperty("name").GetString() == "If-Match")
                .GetProperty("required").GetBoolean(),
            Is.True);
    }

    [Test]
    public async Task UnknownRoute_ReturnsProblemDetailsWithoutQueryString()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/synthetic-missing?token=synthetic-secret");
        request.Headers.TryAddWithoutValidation(
            ApiKeyAuthenticationDefaults.HeaderName,
            ApiKeyAuthenticationTests.OperationalKey);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.NotFound));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("not_found"));
        Assert.That(problem.RootElement.GetProperty("instance").GetString(), Is.EqualTo("/synthetic-missing"));
        Assert.That(problem.RootElement.GetProperty("traceId").GetString(), Is.Not.Empty);
        Assert.That(body, Does.Not.Contain("synthetic-secret"));
    }

    [Test]
    public void ApiBehavior_ReturnsValidationDetailsWithoutEchoingModelState()
    {
        var behavior = factory.Services.GetRequiredService<IOptions<ApiBehaviorOptions>>().Value;
        var httpContext = new DefaultHttpContext();
        httpContext.TraceIdentifier = "synthetic-validation-trace";
        httpContext.Request.Path = "/synthetic-validation";
        var actionContext = new ActionContext(
            httpContext,
            new RouteData(),
            new ActionDescriptor());
        actionContext.ModelState.AddModelError("apiKey", "synthetic-secret");

        var result = behavior.InvalidModelStateResponseFactory(actionContext);
        var body = JsonSerializer.Serialize(((ObjectResult)result).Value);

        Assert.That(result, Is.TypeOf<BadRequestObjectResult>());
        Assert.That(body, Does.Contain("invalid_request"));
        Assert.That(body, Does.Contain("synthetic-validation-trace"));
        Assert.That(body, Does.Contain("/synthetic-validation"));
        Assert.That(body, Does.Not.Contain("apiKey"));
        Assert.That(body, Does.Not.Contain("synthetic-secret"));
    }

    [Test]
    public async Task ExceptionHandler_ReturnsSanitizedProblemDetails()
    {
        var responseBody = new MemoryStream();
        var context = new DefaultHttpContext();
        context.TraceIdentifier = "synthetic-trace-id";
        context.Request.Path = "/synthetic-failure";
        context.Request.QueryString = new QueryString("?secret=synthetic-secret");
        context.Response.Body = responseBody;
        var handler = new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance);

        var handled = await handler.TryHandleAsync(
            context,
            new InvalidOperationException("synthetic exception details"),
            CancellationToken.None);
        responseBody.Position = 0;
        using var problem = JsonDocument.Parse(responseBody);
        var body = problem.RootElement.GetRawText();

        Assert.That(handled, Is.True);
        Assert.That(context.Response.StatusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("internal_error"));
        Assert.That(problem.RootElement.GetProperty("instance").GetString(), Is.EqualTo("/synthetic-failure"));
        Assert.That(problem.RootElement.GetProperty("traceId").GetString(), Is.EqualTo("synthetic-trace-id"));
        Assert.That(body, Does.Not.Contain("synthetic-secret"));
        Assert.That(body, Does.Not.Contain("synthetic exception details"));
    }

    [Test]
    public void ApiComposition_DoesNotRegisterRabbitMqOrWorkerHostedServices()
    {
        var hostedServiceAssemblies = factory.Services.GetServices<IHostedService>()
            .Select(service => service.GetType().Assembly.GetName().Name)
            .ToArray();

        Assert.That(factory.Services.GetService<IFiscalDocumentEventPublisher>(), Is.Null);
        Assert.That(factory.Services.GetService<RabbitMqEventPublisher>(), Is.Null);
        Assert.That(hostedServiceAssemblies, Does.Not.Contain("FiscalDocuments.Worker"));
    }

    [Test]
    public void CurrentActor_ReturnsNoIdentityForAnonymousRequests()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Actor"] = "client-supplied-identity";
        var actor = new HttpContextCurrentActor(new HttpContextAccessor { HttpContext = context });

        Assert.That(actor.ActorId, Is.Null);
    }

    [Test]
    public void CurrentActor_UsesOnlyAuthenticatedPrincipalIdentity()
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "server-issued-subject")],
            authenticationType: "test");
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity)
        };
        var actor = new HttpContextCurrentActor(new HttpContextAccessor { HttpContext = context });

        Assert.That(actor.ActorId, Is.EqualTo("server-issued-subject"));
    }

    [TestCase(ApplicationError.InvalidInput, 400, "invalid_input")]
    [TestCase(ApplicationError.EmptyDocument, 400, "empty_document")]
    [TestCase(ApplicationError.DocumentTooLarge, 413, "document_too_large")]
    [TestCase(ApplicationError.InvalidXml, 400, "invalid_xml")]
    [TestCase(ApplicationError.UnsupportedDocumentType, 400, "unsupported_document_type")]
    [TestCase(ApplicationError.DocumentNotFound, 404, "document_not_found")]
    [TestCase(ApplicationError.FiscalIdentityConflict, 409, "fiscal_identity_conflict")]
    [TestCase(ApplicationError.ConcurrencyConflict, 412, "concurrency_conflict")]
    [TestCase(ApplicationError.UnauthorizedAdministrativeOperation, 403, "forbidden")]
    public void ApplicationErrorMapper_MapsApprovedHttpResults(
        ApplicationError error,
        int statusCode,
        string code)
    {
        var mapping = ApplicationErrorHttpMapper.Map(error);

        Assert.That(mapping, Is.Not.Null);
        Assert.That(mapping!.StatusCode, Is.EqualTo(statusCode));
        Assert.That(mapping.Code, Is.EqualTo(code));
    }

    [Test]
    public void ApplicationErrorMapper_MapsNonIncreasingTimestampToSanitizedInternalError()
    {
        var mapping = ApplicationErrorHttpMapper.Map(ApplicationError.TimestampNotIncreasing);

        Assert.That(mapping, Is.Not.Null);
        Assert.That(mapping!.StatusCode, Is.EqualTo(StatusCodes.Status500InternalServerError));
        Assert.That(mapping.Code, Is.EqualTo("internal_error"));
        Assert.That(mapping.Detail, Is.EqualTo("An unexpected error occurred."));
    }
}

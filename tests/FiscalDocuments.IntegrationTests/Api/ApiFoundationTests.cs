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
    public async Task HealthChecks_AllowGetAndHeadAndRejectOtherMethodsAnonymously()
    {
        using var get = await client.GetAsync("/health/live");
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/health/live"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/health/live");
        using var post = await client.SendAsync(request);
        using var optionsRequest = new HttpRequestMessage(HttpMethod.Options, "/health/live");
        using var options = await client.SendAsync(optionsRequest);

        Assert.Multiple(() =>
        {
            Assert.That(get.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
            Assert.That(head.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
            Assert.That(post.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.MethodNotAllowed));
            Assert.That(options.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.MethodNotAllowed));
        });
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
    public async Task Swagger_DocumentsImplementedRoutesAndTheirSecurityContracts()
    {
        using var response = await client.GetAsync("/swagger/v1/swagger.json");
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var paths = root.GetProperty("paths");

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
        Assert.That(root.GetProperty("info").GetProperty("title").GetString(), Is.EqualTo("Fiscal Documents API"));
        Assert.That(root.GetProperty("info").GetProperty("version").GetString(), Is.EqualTo("v1"));
        Assert.That(paths.EnumerateObject().Select(path => path.Name), Is.EquivalentTo(new[]
        {
            "/api/v1/fiscal-documents",
            "/api/v1/fiscal-documents/{id}",
            "/health/live",
            "/health/ready"
        }));
        Assert.That(GetMethods(paths, "/api/v1/fiscal-documents"), Is.EquivalentTo(new[] { "get", "post" }));
        Assert.That(GetMethods(paths, "/api/v1/fiscal-documents/{id}"),
            Is.EquivalentTo(new[] { "delete", "get", "put" }));
        Assert.That(GetMethods(paths, "/health/live"), Is.EquivalentTo(new[] { "get", "head" }));
        Assert.That(GetMethods(paths, "/health/ready"), Is.EquivalentTo(new[] { "get", "head" }));
        Assert.That(root.GetProperty("security").GetArrayLength(), Is.EqualTo(1));
        var apiKeyScheme = root.GetProperty("components").GetProperty("securitySchemes")
            .GetProperty(ApiKeyAuthenticationDefaults.Scheme);
        Assert.That(apiKeyScheme.GetProperty("type").GetString(), Is.EqualTo("apiKey"));
        Assert.That(apiKeyScheme.GetProperty("name").GetString(), Is.EqualTo("X-Api-Key"));
        Assert.That(apiKeyScheme.GetProperty("in").GetString(), Is.EqualTo("header"));

        var live = paths.GetProperty("/health/live").GetProperty("get");
        var ready = paths.GetProperty("/health/ready").GetProperty("get");
        var liveHead = paths.GetProperty("/health/live").GetProperty("head");
        var readyHead = paths.GetProperty("/health/ready").GetProperty("head");
        Assert.That(live.GetProperty("tags")[0].GetString(), Is.EqualTo("Health"));
        Assert.That(ready.GetProperty("tags")[0].GetString(), Is.EqualTo("Health"));
        Assert.That(live.GetProperty("security").GetArrayLength(), Is.Zero);
        Assert.That(ready.GetProperty("security").GetArrayLength(), Is.Zero);
        Assert.That(liveHead.GetProperty("responses").GetProperty("200").TryGetProperty("content", out _), Is.False);
        Assert.That(readyHead.GetProperty("responses").GetProperty("503").TryGetProperty("content", out _), Is.False);
        Assert.That(live.GetProperty("responses").TryGetProperty("200", out _), Is.True);
        Assert.That(live.GetProperty("responses").TryGetProperty("503", out _), Is.False);
        Assert.That(ready.GetProperty("responses").TryGetProperty("503", out _), Is.True);
        Assert.That(ready.GetProperty("description").GetString(), Does.Contain("Não depende do RabbitMQ"));

        var collectionPath = paths.GetProperty("/api/v1/fiscal-documents");
        var post = collectionPath.GetProperty("post");
        var list = collectionPath.GetProperty("get");
        var fileSchema = post.GetProperty("requestBody").GetProperty("content")
            .GetProperty("multipart/form-data").GetProperty("schema");
        Assert.That(post.GetProperty("tags")[0].GetString(), Is.EqualTo("Fiscal Documents"));
        Assert.That(post.GetProperty("tags").GetArrayLength(), Is.EqualTo(1));
        Assert.That(fileSchema.GetProperty("required").EnumerateArray()
                .Select(property => property.GetString()),
            Is.EqualTo(new[] { "file" }));
        Assert.That(fileSchema.GetProperty("properties").GetProperty("file").GetProperty("format").GetString(),
            Is.EqualTo("binary"));
        Assert.That(post.GetProperty("responses").EnumerateObject().Select(response => response.Name),
            Is.EquivalentTo(new[] { "201", "200", "400", "401", "403", "409", "413", "415", "500" }));
        Assert.That(post.GetProperty("responses").GetProperty("201").GetProperty("headers")
                .TryGetProperty("Location", out _),
            Is.True);
        Assert.That(post.GetProperty("description").GetString(), Does.Contain("FiscalDocuments.Ingest"));
        Assert.That(post.GetProperty("description").GetString(), Does.Contain("5 MiB + 64 KiB"));
        Assert.That(post.GetProperty("description").GetString(), Does.Contain("reenvio idêntico retorna 200"));

        var queryParameters = list.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString())
            .ToArray();
        Assert.That(queryParameters, Is.EquivalentTo(new[]
        {
            "pageNumber", "pageSize", "issuedFrom", "issuedBefore", "taxId", "stateCode", "type"
        }));
        Assert.That(list.GetProperty("tags")[0].GetString(), Is.EqualTo("Fiscal Documents"));
        Assert.That(list.GetProperty("tags").GetArrayLength(), Is.EqualTo(1));
        Assert.That(list.GetProperty("description").GetString(), Does.Contain("totalCount"));
        Assert.That(list.GetProperty("description").GetString(), Does.Contain("\"items\""));
        Assert.That(list.GetProperty("description").GetString(), Does.Contain("FiscalDocuments.Read"));
        Assert.That(list.GetProperty("responses").EnumerateObject().Select(response => response.Name),
            Is.EquivalentTo(new[] { "200", "400", "401", "403", "500" }));

        var itemPath = document.RootElement.GetProperty("paths")
            .GetProperty("/api/v1/fiscal-documents/{id}");
        var details = itemPath.GetProperty("get");
        var put = itemPath.GetProperty("put");
        var delete = itemPath.GetProperty("delete");
        Assert.That(details.GetProperty("tags")[0].GetString(), Is.EqualTo("Fiscal Documents"));
        Assert.That(details.GetProperty("tags").GetArrayLength(), Is.EqualTo(1));
        Assert.That(details.GetProperty("responses").EnumerateObject().Select(response => response.Name),
            Is.EquivalentTo(new[] { "200", "400", "401", "403", "404", "500" }));
        Assert.That(details.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .TryGetProperty("ETag", out _),
            Is.True);
        Assert.That(details.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .GetProperty("Cache-Control").GetProperty("description").GetString(),
            Does.Contain("no-store"));

        var listResponseSchema = ResolveSchema(root, list.GetProperty("responses")
            .GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema"));
        var listItemReference = listResponseSchema.GetProperty("properties").GetProperty("items")
            .GetProperty("items");
        var listItemSchema = ResolveSchema(root, listItemReference);
        Assert.That(listItemSchema.GetProperty("properties").TryGetProperty("issuerTaxId", out _), Is.False);
        Assert.That(listItemSchema.GetProperty("properties").TryGetProperty("recipientTaxId", out _), Is.False);

        var detailsSchema = ResolveSchema(root, details.GetProperty("responses")
            .GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema"));
        Assert.That(detailsSchema.GetProperty("properties").TryGetProperty("xml", out _), Is.False);
        Assert.That(detailsSchema.GetProperty("properties").TryGetProperty("contentHash", out _), Is.False);
        Assert.That(detailsSchema.GetProperty("properties").TryGetProperty("version", out _), Is.False);
        var problemSchema = root.GetProperty("components").GetProperty("schemas").GetProperty("ProblemDetails");
        Assert.That(problemSchema.GetProperty("properties").TryGetProperty("code", out _), Is.True);
        Assert.That(problemSchema.GetProperty("properties").TryGetProperty("traceId", out _), Is.True);
        Assert.That(problemSchema.GetProperty("description").GetString(), Does.Contain("synthetic-trace-id"));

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
            Does.Contain("Operação administrativa destinada ao suporte interno para corrigir dados administrativos"));
        Assert.That(put.GetProperty("description").GetString(), Does.Contain("preservando o XML fiscal original"));
        Assert.That(put.GetProperty("description").GetString(), Does.Contain("FiscalDocuments.Write"));
        Assert.That(put.GetProperty("tags").GetArrayLength(), Is.EqualTo(1));
        Assert.That(ifMatch.GetProperty("required").GetBoolean(), Is.True);
        Assert.That(requiredUpdateFields, Is.EquivalentTo(new[]
        {
            "issuerTaxId", "issuedAt", "recipientTaxId", "stateCode", "totalAmount", "description", "reason"
        }));
        var updateProperties = updateSchema.GetProperty("properties");
        Assert.That(SchemaAllowsNull(updateProperties.GetProperty("issuerTaxId")), Is.False);
        Assert.That(SchemaAllowsNull(updateProperties.GetProperty("issuedAt")), Is.False);
        Assert.That(SchemaAllowsNull(updateProperties.GetProperty("reason")), Is.False);
        Assert.That(SchemaAllowsNull(updateProperties.GetProperty("recipientTaxId")), Is.True,
            updateProperties.GetProperty("recipientTaxId").GetRawText());
        Assert.That(SchemaAllowsNull(updateProperties.GetProperty("stateCode")), Is.True);
        Assert.That(SchemaAllowsNull(updateProperties.GetProperty("totalAmount")), Is.True);
        Assert.That(SchemaAllowsNull(updateProperties.GetProperty("description")), Is.True);
        Assert.That(updateProperties.GetProperty("reason").GetProperty("description").GetString(),
            Does.Contain("auditoria"));
        Assert.That(put.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .TryGetProperty("ETag", out _),
            Is.True);
        Assert.That(put.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .GetProperty("Cache-Control").GetProperty("description").GetString(),
            Does.Contain("no-store"));
        Assert.That(delete.GetProperty("responses").TryGetProperty("204", out _), Is.True);
        Assert.That(delete.GetProperty("responses").EnumerateObject().Select(response => response.Name),
            Is.EquivalentTo(new[] { "204", "400", "401", "403", "404", "412", "428", "500" }));
        Assert.That(put.GetProperty("responses").EnumerateObject().Select(response => response.Name),
            Is.EquivalentTo(new[] { "200", "400", "401", "403", "404", "412", "415", "428", "500" }));
        Assert.That(delete.GetProperty("description").GetString(), Does.Contain("Não exige justificativa"));
        Assert.That(delete.TryGetProperty("requestBody", out _), Is.False);
        Assert.That(delete.GetProperty("responses").GetProperty("204").TryGetProperty("content", out _), Is.False);
        Assert.That(delete.GetProperty("parameters").EnumerateArray()
                .Single(parameter => parameter.GetProperty("name").GetString() == "If-Match")
                .GetProperty("required").GetBoolean(),
            Is.True);
        Assert.That(body, Does.Not.Contain(ApiKeyAuthenticationTests.OperationalKey));
        Assert.That(body, Does.Not.Contain(ApiKeyAuthenticationTests.AdministrativeKey));
    }

    private static JsonElement ResolveSchema(JsonElement root, JsonElement schema)
    {
        var reference = schema.GetProperty("$ref").GetString()
            ?? throw new AssertionException("OpenAPI schema reference was empty.");
        var schemaName = reference[(reference.LastIndexOf('/') + 1)..];
        return root.GetProperty("components").GetProperty("schemas").GetProperty(schemaName);
    }

    private static IEnumerable<string> GetMethods(JsonElement paths, string path) =>
        paths.GetProperty(path).EnumerateObject().Select(operation => operation.Name);

    private static bool SchemaAllowsNull(JsonElement schema)
    {
        if (schema.TryGetProperty("nullable", out var nullable))
        {
            return nullable.GetBoolean();
        }

        if (!schema.TryGetProperty("type", out var type))
        {
            return false;
        }

        return type.ValueKind switch
        {
            JsonValueKind.String => type.GetString() == "null",
            JsonValueKind.Array => type.EnumerateArray().Any(
                item => item.ValueKind == JsonValueKind.String && item.GetString() == "null"),
            _ => false
        };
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

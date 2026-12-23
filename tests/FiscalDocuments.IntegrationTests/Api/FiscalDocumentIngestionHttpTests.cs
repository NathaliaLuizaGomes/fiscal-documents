using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDocuments.Api.Security;
using FiscalDocuments.Api.Uploads;
using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Documents.Update;
using FiscalDocuments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;

namespace FiscalDocuments.IntegrationTests.Api;

[TestFixture]
[Category("PostgreSql")]
[NonParallelizable]
public sealed class FiscalDocumentIngestionHttpTests
{
    private const int MaximumXmlBytes = 5 * 1024 * 1024;
    private const int MaximumMultipartOverheadBytes = 64 * 1024;
    private const string Boundary = "fiscal-documents-test-boundary";

    private PostgreSqlContainer database = null!;
    private FiscalDocumentsApiFactory factory = null!;
    private HttpClient client = null!;
    private string connectionString = null!;

    [OneTimeSetUp]
    public async Task StartApiWithPostgreSql()
    {
        database = new PostgreSqlBuilder("postgres:17.12-bookworm")
            .WithDatabase("fiscal_http_test")
            .WithUsername("fiscal_http_test")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .WithCreateParameterModifier(parameters =>
            {
                var bindings = parameters.HostConfig?.PortBindings
                    ?? throw new InvalidOperationException("The PostgreSQL port binding is missing.");
                foreach (var binding in bindings.Values.SelectMany(value => value))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            .WithLabel("fiscaldocuments.phase6b", "true")
            .Build();

        try
        {
            await database.StartAsync();
            connectionString = database.GetConnectionString();
            var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
                .UseNpgsql(connectionString)
                .Options;
            await using (var context = new FiscalDocumentsDbContext(options))
            {
                await context.Database.MigrateAsync();
            }

            factory = new FiscalDocumentsApiFactory(connectionString);
            client = factory.CreateClient();
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    [OneTimeTearDown]
    public async Task StopApiAndDatabase()
    {
        client?.Dispose();
        factory?.Dispose();
        if (database is not null)
        {
            await database.DisposeAsync();
        }
    }

    [SetUp]
    public async Task ClearDatabaseAndLogs()
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE fiscal_document_inbox, fiscal_document_summaries, fiscal_document_contents, " +
            "fiscal_documents, administrative_audits, outbox_messages");
        factory.LogMessages.Clear();
    }

    [TestCase("nfe", "nfe.xml", 1)]
    [TestCase("cte", "cte.xml", 2)]
    [TestCase("nfse", "nfse-nacional.xml", 3)]
    public async Task UploadSupportedXml_ReturnsCreatedAndPersistsOriginalAndOutbox(
        string folder,
        string filename,
        int documentType)
    {
        var xml = await ReadSampleAsync(folder, filename);

        using var response = await PostUploadAsync(xml, filename: "synthetic-upload.xml");
        var body = await ReadBodyAsync(response);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(body.RootElement.EnumerateObject().Select(property => property.Name), Is.EqualTo(["id"]));
        var id = body.RootElement.GetProperty("id").GetGuid();
        Assert.That(id, Is.Not.EqualTo(Guid.Empty));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo($"/api/v1/fiscal-documents/{id:D}"));
        Assert.That(body.RootElement.GetRawText(), Does.Not.Contain("synthetic-upload.xml"));
        Assert.That(body.RootElement.GetRawText(), Does.Not.Contain("00000000000000"));
        Assert.That(body.RootElement.GetRawText(), Does.Not.Contain(Convert.ToHexStringLower(SHA256.HashData(xml))));

        await using var context = CreateContext();
        var document = await context.FiscalDocuments.SingleAsync();
        var content = await context.FiscalDocumentContents.SingleAsync();
        var outboxMessage = await context.OutboxMessages.SingleAsync();
        Assert.That(document.Id, Is.EqualTo(id));
        Assert.That(document.DocumentType, Is.EqualTo(documentType));
        Assert.That(document.ContentHash, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(xml))));
        Assert.That(content.OriginalContent, Is.EqualTo(xml));
        Assert.That(outboxMessage.DocumentId, Is.EqualTo(id));
        AssertNoSensitiveLogs(xml);
    }

    [Test]
    public async Task RepeatedIdenticalUpload_ReturnsSameIdWithoutCreatingAnotherEvent()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");

        using var created = await PostUploadAsync(xml);
        using var repeated = await PostUploadAsync(xml);
        using var createdBody = await ReadBodyAsync(created);
        using var repeatedBody = await ReadBodyAsync(repeated);

        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(repeated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(
            repeatedBody.RootElement.GetProperty("id").GetGuid(),
            Is.EqualTo(createdBody.RootElement.GetProperty("id").GetGuid()));
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
        Assert.That(await context.FiscalDocumentContents.CountAsync(), Is.EqualTo(1));
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task ConcurrentIdenticalUploads_PersistOneDocumentAndOneOutboxEvent()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        using var first = CreateUploadRequest(xml);
        using var second = CreateUploadRequest(xml);

        var responses = await Task.WhenAll(client.SendAsync(first), client.SendAsync(second));
        try
        {
            Assert.That(responses.Select(response => response.StatusCode),
                Is.EquivalentTo([HttpStatusCode.Created, HttpStatusCode.OK]));
            var ids = new List<Guid>();
            foreach (var response in responses)
            {
                using var body = await ReadBodyAsync(response);
                ids.Add(body.RootElement.GetProperty("id").GetGuid());
            }

            Assert.That(ids.Distinct().Count(), Is.EqualTo(1));
            await using var context = CreateContext();
            Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
            Assert.That(await context.FiscalDocumentContents.CountAsync(), Is.EqualTo(1));
            Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Test]
    public async Task SameFiscalIdentityWithDifferentBytes_ReturnsConflictAndPreservesOriginal()
    {
        var original = await ReadSampleAsync("nfe", "nfe.xml");
        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(original) + "\n<!-- synthetic change -->");

        using var created = await PostUploadAsync(original);
        using var conflict = await PostUploadAsync(changed);
        using var problem = await ReadBodyAsync(conflict);

        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(conflict.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("fiscal_identity_conflict"));
        Assert.That(problem.RootElement.GetRawText(), Does.Not.Contain("00000000000000"));
        Assert.That(problem.RootElement.GetRawText(), Does.Not.Contain(Convert.ToHexStringLower(SHA256.HashData(original))));
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
        Assert.That((await context.FiscalDocumentContents.SingleAsync()).OriginalContent, Is.EqualTo(original));
    }

    [Test]
    public async Task DistinctFiscalDocuments_ArePersistedIndependently()
    {
        var files = new[]
        {
            await ReadSampleAsync("nfe", "nfe.xml"),
            await ReadSampleAsync("cte", "cte.xml"),
            await ReadSampleAsync("nfse", "nfse-nacional.xml")
        };
        var responses = new List<HttpResponseMessage>();
        try
        {
            foreach (var file in files)
            {
                responses.Add(await PostUploadAsync(file));
            }

            Assert.That(responses.Select(response => response.StatusCode),
                Is.All.EqualTo(HttpStatusCode.Created));
            await using var context = CreateContext();
            Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(3));
            Assert.That(await context.FiscalDocumentContents.CountAsync(), Is.EqualTo(3));
            Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(3));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Test]
    public async Task Upload_RequiresAuthenticationAndIngestPermission()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        using var anonymous = await PostUploadAsync(xml, apiKey: null);
        using var invalidKey = await PostUploadAsync(xml, apiKey: "invalid-synthetic-key");
        using var noPermissionFactory = new FiscalDocumentsApiFactory(
            connectionString,
            removeIngestPermission: true);
        using var noPermissionClient = noPermissionFactory.CreateClient();
        using var noPermissionRequest = CreateUploadRequest(xml);
        noPermissionRequest.Headers.Remove(ApiKeyAuthenticationDefaults.HeaderName);
        noPermissionRequest.Headers.TryAddWithoutValidation(
            ApiKeyAuthenticationDefaults.HeaderName,
            ApiKeyAuthenticationTests.OperationalKey);
        using var forbidden = await noPermissionClient.SendAsync(noPermissionRequest);

        Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(anonymous.Headers.WwwAuthenticate, Has.Some.Matches<AuthenticationHeaderValue>(
            challenge => challenge.Scheme == ApiKeyAuthenticationDefaults.Scheme));
        Assert.That(invalidKey.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(forbidden.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.Zero);
        Assert.That(await context.OutboxMessages.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task OperationalAndAdministrativeProfiles_CanIngest()
    {
        var operationalXml = await ReadSampleAsync("nfe", "nfe.xml");
        var administrativeXml = await ReadSampleAsync("cte", "cte.xml");

        using var operational = await PostUploadAsync(
            operationalXml,
            apiKey: ApiKeyAuthenticationTests.OperationalKey);
        using var administrative = await PostUploadAsync(
            administrativeXml,
            apiKey: ApiKeyAuthenticationTests.AdministrativeKey);

        Assert.That(operational.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(administrative.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task ApiPersistsOutboxWithoutRegisteringOrRequiringRabbitMq()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");

        Assert.That(factory.Services.GetService<IFiscalDocumentEventPublisher>(), Is.Null);
        Assert.That(
            factory.Services.GetServices<IHostedService>().Select(service => service.GetType().Assembly.GetName().Name),
            Does.Not.Contain("FiscalDocuments.Worker"));
        using var response = await PostUploadAsync(xml);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task MultipartUploadWithoutContentLength_IsAccepted()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        var payload = BuildMultipartBody(Boundary, xml);
        using var content = new UnbufferedMultipartContent(payload, Boundary);
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task XmlAtExactFiveMibLimit_IsAcceptedWithoutChangingBytes()
    {
        var xml = await CreatePaddedXmlAsync(MaximumXmlBytes);

        using var response = await PostUploadAsync(xml);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await using var context = CreateContext();
        var content = await context.FiscalDocumentContents.SingleAsync();
        Assert.That(content.OriginalContent, Is.EqualTo(xml));
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task XmlAboveFiveMibLimit_Returns413AndPersistsNothing()
    {
        var xml = await CreatePaddedXmlAsync(MaximumXmlBytes + 1);

        using var response = await PostUploadAsync(xml);
        using var problem = await ReadBodyAsync(response);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("document_too_large"));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task MultipartOverheadAboveSixtyFourKib_Returns413()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        var additionalSection =
            $"--{Boundary}\r\nContent-Disposition: form-data; name=\"extra\"\r\n\r\n";
        var payload = BuildMultipartBody(
            Boundary,
            xml,
            additionalSection: additionalSection,
            additionalSectionContent: new string('p', MaximumMultipartOverheadBytes + 1));
        using var content = new UnbufferedMultipartContent(payload, Boundary);
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task MultipartRequestAboveTotalLimitWithoutContentLength_Returns413()
    {
        var oversizedBody = new byte[MaximumXmlBytes + MaximumMultipartOverheadBytes + 1];
        using var content = new UnbufferedMultipartContent(oversizedBody, Boundary);
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task MultipartRequestWithContentLengthAboveTotalLimit_Returns413()
    {
        var oversizedBody = new byte[MaximumXmlBytes + MaximumMultipartOverheadBytes + 1];
        using var content = new ByteArrayContent(oversizedBody);
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
        content.Headers.ContentType.Parameters.Add(new NameValueHeaderValue("boundary", Boundary));
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task MultipartWithoutBoundary_ReturnsBadRequest()
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var problem = await ReadBodyAsync(response);
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("invalid_request"));
    }

    [Test]
    public async Task InvalidBoundary_ReturnsBadRequest()
    {
        using var content = new UnbufferedMultipartContent([], "invalid@boundary");
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task NonMultipartContentType_ReturnsUnsupportedMediaType()
    {
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("<NFe/>"));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        using var problem = await ReadBodyAsync(response);
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("unsupported_media_type"));
    }

    [Test]
    public async Task EmptyMultipartBody_ReturnsBadRequest()
    {
        using var content = new UnbufferedMultipartContent(
            Encoding.ASCII.GetBytes($"--{Boundary}--\r\n"),
            Boundary);
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task EmptyFile_ReturnsBadRequest()
    {
        using var response = await PostUploadAsync([]);
        using var problem = await ReadBodyAsync(response);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("empty_document"));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task MissingOrIncorrectFileField_ReturnsBadRequest()
    {
        var payload = BuildMultipartBody(
            Boundary,
            await ReadSampleAsync("nfe", "nfe.xml"),
            fieldName: "document");
        using var content = new UnbufferedMultipartContent(payload, Boundary);
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task AdditionalMultipartSections_AreRejectedBeforeIngestion()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        var payload = BuildMultipartBody(
            Boundary,
            xml,
            additionalSection: $"--{Boundary}\r\nContent-Disposition: form-data; name=\"extra\"\r\n\r\nvalue\r\n");
        using var content = new UnbufferedMultipartContent(payload, Boundary);
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task TruncatedMultipartBody_ReturnsBadRequestWithoutPersistence()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        var payload = BuildMultipartBody(Boundary, xml, includeClosingBoundary: false);
        using var content = new UnbufferedMultipartContent(payload, Boundary);
        using var response = await PostContentAsync(content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        await AssertNoDocumentOrOutboxAsync();
    }

    [TestCase("<NFe>")]
    [TestCase("<!DOCTYPE a [<!ENTITY x SYSTEM 'file:///synthetic-not-present'>]><a>&x;</a>")]
    public async Task MalformedOrUnsafeXml_ReturnsSanitizedBadRequest(string xml)
    {
        using var response = await PostUploadAsync(Encoding.UTF8.GetBytes(xml));
        var responseBody = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(responseBody, Does.Not.Contain(xml));
        Assert.That(responseBody, Does.Not.Contain("synthetic-not-present"));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task UnsupportedXmlProfile_ReturnsBadRequestWithoutPersistence()
    {
        const string unsupportedXml = "<SyntheticUnsupportedFiscalDocument />";
        using var response = await PostUploadAsync(Encoding.UTF8.GetBytes(unsupportedXml));
        using var problem = await ReadBodyAsync(response);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(
            problem.RootElement.GetProperty("code").GetString(),
            Is.EqualTo("unsupported_document_type"));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task Swagger_DescribesMultipartBinaryFieldAndEndpointResponses()
    {
        using var response = await client.GetAsync("/swagger/v1/swagger.json");
        using var document = await ReadBodyAsync(response);
        var operation = document.RootElement
            .GetProperty("paths")
            .GetProperty("/api/v1/fiscal-documents")
            .GetProperty("post");
        var requestBody = operation.GetProperty("requestBody");
        var schema = requestBody
            .GetProperty("content")
            .GetProperty("multipart/form-data")
            .GetProperty("schema");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(requestBody.GetProperty("required").GetBoolean(), Is.True);
        Assert.That(schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()),
            Does.Contain("file"));
        Assert.That(schema.GetProperty("properties").GetProperty("file").GetProperty("type").GetString(),
            Is.EqualTo("string"));
        Assert.That(schema.GetProperty("properties").GetProperty("file").GetProperty("format").GetString(),
            Is.EqualTo("binary"));
        foreach (var statusCode in new[] { "200", "201", "400", "401", "403", "409", "413", "415", "500" })
        {
            Assert.That(operation.GetProperty("responses").TryGetProperty(statusCode, out _), Is.True);
        }

        Assert.That(operation.GetProperty("description").GetString(), Does.Contain("assinatura digital"));
        Assert.That(operation.GetProperty("description").GetString(), Does.Contain("assincronamente"));
    }

    [Test]
    public async Task IngestionLocationResolvesToDetailsWithEtag()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        using var response = await PostUploadAsync(xml);
        using var ingestionBody = await ReadBodyAsync(response);
        var id = ingestionBody.RootElement.GetProperty("id").GetGuid();
        var location = response.Headers.Location?.OriginalString
            ?? throw new AssertionException("The new document response did not contain a Location header.");
        using var details = await GetRequestAsync(location);
        using var detailsBody = await ReadBodyAsync(details);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(location, Is.EqualTo($"/api/v1/fiscal-documents/{id:D}"));
        Assert.That(details.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(detailsBody.RootElement.GetProperty("id").GetGuid(), Is.EqualTo(id));
        Assert.That(detailsBody.RootElement.GetProperty("type").GetString(), Is.EqualTo("NFe"));
        Assert.That(detailsBody.RootElement.GetProperty("issuerTaxId").GetString(), Is.EqualTo("00000000000000"));
        Assert.That(detailsBody.RootElement.GetProperty("stateCode").GetString(), Is.EqualTo("SP"));
        Assert.That(detailsBody.RootElement.GetProperty("totalAmount").GetDecimal(), Is.EqualTo(123.45m));
        AssertStrongEntityTag(details);
    }

    [Test]
    public async Task ListWithoutDocuments_ReturnsEmptyPageWithConsistentMetadata()
    {
        using var response = await GetRequestAsync("/api/v1/fiscal-documents");
        using var body = await ReadBodyAsync(response);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.RootElement.GetProperty("items").GetArrayLength(), Is.Zero);
        Assert.That(body.RootElement.GetProperty("totalCount").GetInt64(), Is.Zero);
        Assert.That(body.RootElement.GetProperty("pageNumber").GetInt32(), Is.EqualTo(1));
        Assert.That(body.RootElement.GetProperty("pageSize").GetInt32(), Is.EqualTo(20));
        Assert.That(body.RootElement.GetProperty("totalPages").GetInt64(), Is.Zero);
        AssertNoStore(response);
    }

    [Test]
    public async Task ListUsesDefaultAndExplicitPaginationAndReturnsPublicTypeNames()
    {
        var ids = await IngestSamplesAsync();

        using var defaultResponse = await GetRequestAsync("/api/v1/fiscal-documents");
        using var defaultBody = await ReadBodyAsync(defaultResponse);
        var defaultRoot = defaultBody.RootElement;
        var items = defaultRoot.GetProperty("items").EnumerateArray().ToArray();

        Assert.That(defaultResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(defaultRoot.GetProperty("totalCount").GetInt64(), Is.EqualTo(3));
        Assert.That(defaultRoot.GetProperty("pageNumber").GetInt32(), Is.EqualTo(1));
        Assert.That(defaultRoot.GetProperty("pageSize").GetInt32(), Is.EqualTo(20));
        Assert.That(defaultRoot.GetProperty("totalPages").GetInt64(), Is.EqualTo(1));
        Assert.That(items.Select(item => item.GetProperty("type").GetString()),
            Is.EquivalentTo(["NFe", "CTe", "NFSe"]));
        Assert.That(items.Select(item => item.GetProperty("id").GetGuid()),
            Is.EqualTo(ids.OrderBy(id => id)));
        var itemsById = items.ToDictionary(item => item.GetProperty("id").GetGuid());
        Assert.That(itemsById[ids[0]].GetProperty("issuedAt").GetDateTimeOffset().Offset,
            Is.EqualTo(TimeSpan.FromHours(-3)));
        Assert.That(itemsById[ids[1]].GetProperty("issuedAt").GetDateTimeOffset().Offset,
            Is.EqualTo(TimeSpan.Zero));
        Assert.That(itemsById[ids[2]].GetProperty("issuedAt").GetDateTimeOffset().Offset,
            Is.EqualTo(TimeSpan.FromHours(-3)));
        Assert.That(items.All(item =>
                !item.TryGetProperty("issuerTaxId", out _)
                && !item.TryGetProperty("recipientTaxId", out _)),
            Is.True);
        AssertNoStore(defaultResponse);

        using var firstPage = await GetRequestAsync("/api/v1/fiscal-documents?pageNumber=1&pageSize=2");
        using var firstBody = await ReadBodyAsync(firstPage);
        using var secondPage = await GetRequestAsync("/api/v1/fiscal-documents?pageNumber=2&pageSize=2");
        using var secondBody = await ReadBodyAsync(secondPage);
        using var beyondPage = await GetRequestAsync("/api/v1/fiscal-documents?pageNumber=3&pageSize=2");
        using var beyondBody = await ReadBodyAsync(beyondPage);
        using var maximumPageSize = await GetRequestAsync("/api/v1/fiscal-documents?pageSize=100");
        using var maximumBody = await ReadBodyAsync(maximumPageSize);

        Assert.That(firstBody.RootElement.GetProperty("items").GetArrayLength(), Is.EqualTo(2));
        Assert.That(secondBody.RootElement.GetProperty("items").GetArrayLength(), Is.EqualTo(1));
        Assert.That(beyondPage.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(beyondBody.RootElement.GetProperty("items").GetArrayLength(), Is.Zero);
        Assert.That(beyondBody.RootElement.GetProperty("totalCount").GetInt64(), Is.EqualTo(3));
        Assert.That(beyondBody.RootElement.GetProperty("pageNumber").GetInt32(), Is.EqualTo(3));
        Assert.That(maximumBody.RootElement.GetProperty("pageSize").GetInt32(), Is.EqualTo(100));
    }

    [Test]
    public async Task ListRejectsInvalidPaginationWithoutOverflowing()
    {
        var invalidQueries = new[]
        {
            "pageNumber=0",
            "pageNumber=-1",
            "pageNumber=not-a-number",
            "pageNumber=2147483648",
            "pageNumber=2147483647&pageSize=100",
            "pageSize=0",
            "pageSize=-1",
            "pageSize=101",
            "pageSize=not-a-number",
            "pageSize=2147483648"
        };

        foreach (var query in invalidQueries)
        {
            using var response = await GetRequestAsync($"/api/v1/fiscal-documents?{query}");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), query);
            using var body = await ReadBodyAsync(response);
            Assert.That(body.RootElement.GetProperty("type").GetString(), Does.Contain("about:blank"));
        }
    }

    [Test]
    public async Task ListAppliesExactTaxIdStateAndTypeFiltersAndCombinesThem()
    {
        var ids = await IngestSamplesAsync();
        using var issuerFilter = await GetRequestAsync(
            "/api/v1/fiscal-documents?taxId=00000000000000");
        using var issuerBody = await ReadBodyAsync(issuerFilter);
        using var recipientFilter = await GetRequestAsync(
            "/api/v1/fiscal-documents?taxId=00000000000");
        using var recipientBody = await ReadBodyAsync(recipientFilter);
        using var trimmedIssuerFilter = await GetRequestAsync(
            "/api/v1/fiscal-documents?taxId=%2000000000000000%20");
        using var trimmedIssuerBody = await ReadBodyAsync(trimmedIssuerFilter);
        using var exactMiss = await GetRequestAsync(
            "/api/v1/fiscal-documents?taxId=0000000000000");
        using var exactMissBody = await ReadBodyAsync(exactMiss);
        using var stateFilter = await GetRequestAsync(
            "/api/v1/fiscal-documents?stateCode=%20sp%20");
        using var stateBody = await ReadBodyAsync(stateFilter);
        using var typeFilter = await GetRequestAsync(
            "/api/v1/fiscal-documents?type=nFe");
        using var typeBody = await ReadBodyAsync(typeFilter);
        using var combined = await GetRequestAsync(
            "/api/v1/fiscal-documents?stateCode=sp&type=NFE&taxId=00000000000000" +
            "&issuedFrom=2025-01-02T10:30:00-03:00&issuedBefore=2025-01-02T13:30:01Z");
        using var combinedBody = await ReadBodyAsync(combined);

        Assert.That(issuerBody.RootElement.GetProperty("items").GetArrayLength(), Is.EqualTo(3));
        Assert.That(trimmedIssuerBody.RootElement.GetProperty("items").GetArrayLength(), Is.EqualTo(3));
        Assert.That(recipientBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Does.Contain(ids[0]));
        Assert.That(exactMissBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Does.Not.Contain(ids[0]));
        Assert.That(stateBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("type").GetString()),
            Is.EquivalentTo(["NFe"]));
        Assert.That(typeBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("type").GetString()),
            Is.EquivalentTo(["NFe"]));
        Assert.That(combinedBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Is.EquivalentTo([ids[0]]));
        var logs = string.Join(Environment.NewLine, factory.LogMessages);
        Assert.That(logs, Does.Not.Contain("00000000000000"));
        Assert.That(logs, Does.Not.Contain("00000000000"));
    }

    [Test]
    public async Task TaxIdFilterPreservesAlphanumericValuesAndExactComparison()
    {
        var xml = Encoding.UTF8.GetString(await ReadSampleAsync("nfe", "nfe.xml"))
            .Replace(
                "<CNPJ>00000000000000</CNPJ>",
                "<CNPJ>0000A000000000</CNPJ>",
                StringComparison.Ordinal);
        using var created = await PostUploadAsync(Encoding.UTF8.GetBytes(xml));
        using var createdBody = await ReadBodyAsync(created);
        var id = createdBody.RootElement.GetProperty("id").GetGuid();
        using var exact = await GetRequestAsync("/api/v1/fiscal-documents?taxId=0000A000000000");
        using var exactBody = await ReadBodyAsync(exact);
        using var differentCase = await GetRequestAsync("/api/v1/fiscal-documents?taxId=0000a000000000");
        using var differentCaseBody = await ReadBodyAsync(differentCase);

        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(exactBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Is.EquivalentTo([id]));
        Assert.That(differentCaseBody.RootElement.GetProperty("items").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task ListComparesUtcInstantsAndRequiresExplicitTemporalOffsets()
    {
        var ids = await IngestSamplesAsync();
        using var allResponse = await GetRequestAsync("/api/v1/fiscal-documents");
        using var allBody = await ReadBodyAsync(allResponse);
        var issuedAt = DateTimeOffset.Parse(
            allBody.RootElement.GetProperty("items").EnumerateArray().First()
                .GetProperty("issuedAt").GetString()!,
            CultureInfo.InvariantCulture);
        var equivalentFrom = issuedAt.ToOffset(TimeSpan.FromHours(2)).ToString("O", CultureInfo.InvariantCulture);
        var upperBound = issuedAt.ToUniversalTime().AddSeconds(1).ToString("O", CultureInfo.InvariantCulture);
        var exclusiveBefore = issuedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var inclusiveFrom = Uri.EscapeDataString(issuedAt.ToString("O", CultureInfo.InvariantCulture));
        var minutePrecision = issuedAt.ToString("yyyy-MM-dd'T'HH:mmzzz", CultureInfo.InvariantCulture);

        using var equivalent = await GetRequestAsync(
            $"/api/v1/fiscal-documents?issuedFrom={Uri.EscapeDataString(equivalentFrom)}" +
            $"&issuedBefore={Uri.EscapeDataString(upperBound)}");
        using var equivalentBody = await ReadBodyAsync(equivalent);
        using var fromOnly = await GetRequestAsync(
            $"/api/v1/fiscal-documents?issuedFrom={Uri.EscapeDataString(minutePrecision)}");
        using var fromOnlyBody = await ReadBodyAsync(fromOnly);
        using var beforeOnly = await GetRequestAsync(
            $"/api/v1/fiscal-documents?issuedBefore={Uri.EscapeDataString(upperBound)}");
        using var beforeOnlyBody = await ReadBodyAsync(beforeOnly);
        using var before = await GetRequestAsync(
            $"/api/v1/fiscal-documents?issuedFrom={Uri.EscapeDataString(issuedAt.AddSeconds(-1).ToString("O", CultureInfo.InvariantCulture))}" +
            $"&issuedBefore={Uri.EscapeDataString(exclusiveBefore)}");
        using var beforeBody = await ReadBodyAsync(before);
        using var missingOffset = await GetRequestAsync(
            "/api/v1/fiscal-documents?issuedFrom=2025-01-02T10:30:00");
        using var invalidDate = await GetRequestAsync(
            "/api/v1/fiscal-documents?issuedBefore=not-a-timestamp");
        using var equalBounds = await GetRequestAsync(
            $"/api/v1/fiscal-documents?issuedFrom={inclusiveFrom}&issuedBefore={Uri.EscapeDataString(issuedAt.ToString("O", CultureInfo.InvariantCulture))}");
        using var reversedBounds = await GetRequestAsync(
            $"/api/v1/fiscal-documents?issuedFrom={Uri.EscapeDataString(upperBound)}&issuedBefore={Uri.EscapeDataString(exclusiveBefore)}");

        Assert.That(equivalentBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Does.Contain(ids[0]));
        Assert.That(fromOnlyBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Does.Contain(ids[0]));
        Assert.That(beforeOnlyBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Does.Contain(ids[0]));
        Assert.That(beforeBody.RootElement.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()),
            Does.Not.Contain(ids[0]));
        Assert.That(missingOffset.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(invalidDate.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(equalBounds.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(reversedBounds.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task ListRejectsUnknownOrRepeatedTypesAndInvalidUfsWithoutEchoingInput()
    {
        const string privateSyntheticValue = "synthetic-sensitive-query-value";
        var invalidPaths = new[]
        {
            "/api/v1/fiscal-documents?type=2",
            "/api/v1/fiscal-documents?type=unknown",
            "/api/v1/fiscal-documents?type=NFe&type=CTe",
            "/api/v1/fiscal-documents?stateCode=ZZ",
            $"/api/v1/fiscal-documents?taxId={privateSyntheticValue}&type=unknown",
            $"/api/v1/fiscal-documents?taxId={new string('x', 65)}"
        };

        foreach (var path in invalidPaths)
        {
            using var response = await GetRequestAsync(path);
            var responseText = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), path);
            Assert.That(responseText, Does.Not.Contain(privateSyntheticValue));
        }

        var logs = string.Join(Environment.NewLine, factory.LogMessages);
        Assert.That(logs, Does.Not.Contain(privateSyntheticValue));
        Assert.That(logs, Does.Not.Contain(ApiKeyAuthenticationTests.OperationalKey));
    }

    [Test]
    public async Task DetailsReturnsCurrentAdministrativeDataStrongEtagAndNoInternalFields()
    {
        var ids = await IngestSamplesAsync();
        var location = $"/api/v1/fiscal-documents/{ids[0]:D}";
        using var response = await GetRequestAsync(location);
        using var body = await ReadBodyAsync(response);
        var root = body.RootElement;

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(root.GetProperty("id").GetGuid(), Is.EqualTo(ids[0]));
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("NFe"));
        Assert.That(root.GetProperty("issuerTaxId").GetString(), Is.EqualTo("00000000000000"));
        Assert.That(root.GetProperty("recipientTaxId").GetString(), Is.EqualTo("00000000000"));
        Assert.That(root.GetProperty("stateCode").GetString(), Is.EqualTo("SP"));
        Assert.That(root.GetProperty("issuedAt").GetDateTimeOffset().Offset, Is.EqualTo(TimeSpan.FromHours(-3)));
        Assert.That(root.TryGetProperty("version", out _), Is.False);
        Assert.That(root.TryGetProperty("contentHash", out _), Is.False);
        Assert.That(root.TryGetProperty("identity", out _), Is.False);
        Assert.That(root.TryGetProperty("originalContent", out _), Is.False);
        Assert.That(root.TryGetProperty("outbox", out _), Is.False);
        Assert.That(root.TryGetProperty("inbox", out _), Is.False);
        Assert.That(body.RootElement.GetRawText(), Does.Not.Contain("<NFe"));
        AssertStrongEntityTag(response);
        AssertNoStore(response);

        using var repeated = await GetRequestAsync(location);
        Assert.That(repeated.Headers.ETag?.ToString(), Is.EqualTo(response.Headers.ETag?.ToString()));
    }

    [Test]
    public async Task DetailsReturnsBadRequestForMalformedOrEmptyIdAndNotFoundForMissingDocument()
    {
        using var malformed = await GetRequestAsync("/api/v1/fiscal-documents/not-a-uuid");
        using var malformedBody = await ReadBodyAsync(malformed);
        using var empty = await GetRequestAsync(
            "/api/v1/fiscal-documents/00000000-0000-0000-0000-000000000000");
        using var emptyBody = await ReadBodyAsync(empty);
        using var missing = await GetRequestAsync(
            "/api/v1/fiscal-documents/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        using var missingBody = await ReadBodyAsync(missing);

        Assert.That(malformed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(malformedBody.RootElement.GetProperty("code").GetString(), Is.EqualTo("invalid_input"));
        Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(emptyBody.RootElement.GetProperty("code").GetString(), Is.EqualTo("invalid_input"));
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(missingBody.RootElement.GetProperty("code").GetString(), Is.EqualTo("document_not_found"));
    }

    [Test]
    public async Task StrongEtagChangesAfterAdministrativeUpdateThroughExistingUseCase()
    {
        var ids = await IngestSamplesAsync();
        using var before = await GetRequestAsync($"/api/v1/fiscal-documents/{ids[0]:D}");
        using var beforeBody = await ReadBodyAsync(before);
        var beforeEtag = before.Headers.ETag?.Tag
            ?? throw new AssertionException("The detail response did not contain an ETag.");
        var details = beforeBody.RootElement;

        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFiscalDocumentAdministrativeStore>();
        var handler = new UpdateFiscalDocumentCommandHandler(
            store,
            new StaticCurrentActor("synthetic-query-test-actor"),
            TimeProvider.System);
        var result = await handler.Handle(
            new UpdateFiscalDocumentCommand(
                ids[0],
                beforeEtag.Trim('"'),
                details.GetProperty("issuerTaxId").GetString(),
                details.GetProperty("issuedAt").GetDateTimeOffset(),
                details.GetProperty("recipientTaxId").GetString(),
                details.GetProperty("stateCode").GetString(),
                details.GetProperty("totalAmount").GetDecimal(),
                "Synthetic administrative correction",
                "Synthetic ETag integration test"),
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value.Changed, Is.True);
        using var after = await GetRequestAsync($"/api/v1/fiscal-documents/{ids[0]:D}");
        using var afterBody = await ReadBodyAsync(after);

        Assert.That(after.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(after.Headers.ETag?.IsWeak, Is.False);
        Assert.That(after.Headers.ETag?.Tag, Is.Not.EqualTo(beforeEtag));
        Assert.That(afterBody.RootElement.GetProperty("description").GetString(),
            Is.EqualTo("Synthetic administrative correction"));
    }

    [Test]
    public async Task ReadEndpointsRequireAuthenticationAndAllowBothProfiles()
    {
        var ids = await IngestSamplesAsync();
        var detailPath = $"/api/v1/fiscal-documents/{ids[0]:D}";
        using var anonymousList = await GetRequestAsync("/api/v1/fiscal-documents", apiKey: null);
        using var anonymousDetails = await GetRequestAsync(detailPath, apiKey: null);
        using var invalidKeyList = await GetRequestAsync(
            "/api/v1/fiscal-documents",
            apiKey: "invalid-synthetic-key");

        Assert.That(anonymousList.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(anonymousDetails.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(invalidKeyList.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var logs = string.Join(Environment.NewLine, factory.LogMessages);
        Assert.That(logs, Does.Not.Contain(ApiKeyAuthenticationTests.OperationalKey));
        Assert.That(logs, Does.Not.Contain("invalid-synthetic-key"));

        foreach (var apiKey in new[]
                 {
                     ApiKeyAuthenticationTests.OperationalKey,
                     ApiKeyAuthenticationTests.AdministrativeKey
                 })
        {
            using var list = await GetRequestAsync("/api/v1/fiscal-documents", apiKey);
            using var detail = await GetRequestAsync(detailPath, apiKey);
            Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.OK), apiKey);
            Assert.That(detail.StatusCode, Is.EqualTo(HttpStatusCode.OK), apiKey);
        }

        using var noPermissionFactory = new FiscalDocumentsApiFactory(
            connectionString,
            removeReadPermission: true);
        using var noPermissionClient = noPermissionFactory.CreateClient();
        using var request = CreateReadRequest("/api/v1/fiscal-documents", ApiKeyAuthenticationTests.OperationalKey);
        using var forbidden = await noPermissionClient.SendAsync(request);
        Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task SwaggerDocumentsQueryContractsAndEntityTag()
    {
        using var response = await client.GetAsync("/swagger/v1/swagger.json");
        using var document = await ReadBodyAsync(response);
        var paths = document.RootElement.GetProperty("paths");
        var list = paths.GetProperty("/api/v1/fiscal-documents").GetProperty("get");
        var details = paths.GetProperty("/api/v1/fiscal-documents/{id}").GetProperty("get");
        var listParameters = list.GetProperty("parameters").EnumerateArray()
            .ToDictionary(parameter => parameter.GetProperty("name").GetString()!, StringComparer.Ordinal);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(listParameters.Keys, Is.EquivalentTo(
            ["pageNumber", "pageSize", "issuedFrom", "issuedBefore", "taxId", "stateCode", "type"]));
        Assert.That(listParameters["pageNumber"].GetProperty("schema").GetProperty("default").GetInt32(),
            Is.EqualTo(1));
        Assert.That(listParameters["pageSize"].GetProperty("schema").GetProperty("default").GetInt32(),
            Is.EqualTo(20));
        Assert.That(listParameters["pageNumber"].GetProperty("description").GetString(), Does.Contain("Padrão: 1"));
        Assert.That(listParameters["taxId"].GetProperty("description").GetString(), Does.Contain("Não valida CNPJ"));
        Assert.That(listParameters["issuedBefore"].GetProperty("description").GetString(), Does.Contain("exclusivo"));
        Assert.That(list.GetProperty("description").GetString(), Does.Contain("FiscalDocuments.Read"));
        Assert.That(details.GetProperty("description").GetString(), Does.Contain("If-Match"));
        Assert.That(list.GetProperty("description").GetString(), Does.Contain("type=NFe"));
        Assert.That(details.GetProperty("parameters").EnumerateArray()
                .Single(parameter => parameter.GetProperty("name").GetString() == "id")
                .GetProperty("schema").GetProperty("type").GetString(),
            Is.EqualTo("string"));
        Assert.That(details.GetProperty("parameters").EnumerateArray()
                .Single(parameter => parameter.GetProperty("name").GetString() == "id")
                .GetProperty("schema").GetProperty("format").GetString(),
            Is.EqualTo("uuid"));
        Assert.That(listParameters["issuedFrom"].GetProperty("schema").GetProperty("format").GetString(),
            Is.EqualTo("date-time"));
        Assert.That(details.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .TryGetProperty("ETag", out _),
            Is.True);
        Assert.That(details.GetProperty("responses").GetProperty("200").GetProperty("headers")
                .GetProperty("Cache-Control").GetProperty("description").GetString(),
            Does.Contain("no-store"));
    }

    private async Task<HttpResponseMessage> PostUploadAsync(
        byte[] file,
        string filename = "synthetic.xml",
        string contentType = "application/octet-stream",
        string? apiKey = ApiKeyAuthenticationTests.OperationalKey)
    {
        using var request = CreateUploadRequest(file, filename, contentType, apiKey);
        return await client.SendAsync(request);
    }

    private async Task<IReadOnlyList<Guid>> IngestSamplesAsync()
    {
        var samples = new[]
        {
            ("nfe", "nfe.xml"),
            ("cte", "cte.xml"),
            ("nfse", "nfse-nacional.xml")
        };
        var ids = new List<Guid>(samples.Length);
        foreach (var (folder, filename) in samples)
        {
            using var response = await PostUploadAsync(await ReadSampleAsync(folder, filename), filename);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), filename);
            using var body = await ReadBodyAsync(response);
            ids.Add(body.RootElement.GetProperty("id").GetGuid());
        }

        return ids;
    }

    private async Task<HttpResponseMessage> GetRequestAsync(
        string path,
        string? apiKey = ApiKeyAuthenticationTests.OperationalKey)
    {
        using var request = CreateReadRequest(path, apiKey);
        return await client.SendAsync(request);
    }

    private static HttpRequestMessage CreateReadRequest(string path, string? apiKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationDefaults.HeaderName, apiKey);
        }

        return request;
    }

    private static void AssertStrongEntityTag(HttpResponseMessage response)
    {
        var entityTag = response.Headers.ETag;
        Assert.That(entityTag, Is.Not.Null);
        Assert.That(entityTag!.IsWeak, Is.False);
        Assert.That(entityTag.Tag, Does.StartWith("\"").And.EndWith("\""));
        Assert.That(Guid.TryParseExact(entityTag.Tag.Trim('"'), "D", out var version), Is.True);
        Assert.That(version, Is.Not.EqualTo(Guid.Empty));
        Assert.That(entityTag.Tag, Is.EqualTo($"\"{version:D}\""));
    }

    private static void AssertNoStore(HttpResponseMessage response) =>
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);

    private static HttpRequestMessage CreateUploadRequest(
        byte[] file,
        string filename = "synthetic.xml",
        string contentType = "application/octet-stream",
        string? apiKey = ApiKeyAuthenticationTests.OperationalKey)
    {
        var multipart = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(file);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        multipart.Add(fileContent, "file", filename);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/fiscal-documents")
        {
            Content = multipart
        };
        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationDefaults.HeaderName, apiKey);
        }

        return request;
    }

    private async Task<HttpResponseMessage> PostContentAsync(HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/fiscal-documents")
        {
            Content = content
        };
        request.Headers.TryAddWithoutValidation(
            ApiKeyAuthenticationDefaults.HeaderName,
            ApiKeyAuthenticationTests.OperationalKey);
        return await client.SendAsync(request);
    }

    private static byte[] BuildMultipartBody(
        string boundary,
        byte[] file,
        byte[]? preamble = null,
        string fieldName = "file",
        string? additionalSection = null,
        string additionalSectionContent = "value",
        bool includeClosingBoundary = true,
        byte[]? epilogue = null)
    {
        using var body = new MemoryStream();
        if (preamble is not null)
        {
            body.Write(preamble);
        }

        WriteAscii(body,
            $"--{boundary}\r\n" +
            $"Content-Disposition: form-data; name=\"{fieldName}\"; filename=\"synthetic.xml\"\r\n" +
            "Content-Type: application/octet-stream\r\n\r\n");
        body.Write(file);
        WriteAscii(body, "\r\n");
        if (additionalSection is not null)
        {
            WriteAscii(body, additionalSection);
            WriteAscii(body, $"{additionalSectionContent}\r\n");
        }

        if (includeClosingBoundary)
        {
            WriteAscii(body, $"--{boundary}--\r\n");
        }

        if (epilogue is not null)
        {
            body.Write(epilogue);
        }

        return body.ToArray();
    }

    private static void WriteAscii(Stream stream, string value) =>
        stream.Write(Encoding.ASCII.GetBytes(value));

    private async Task<byte[]> ReadSampleAsync(string folder, string filename) =>
        await File.ReadAllBytesAsync(Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "samples",
            "xml",
            folder,
            filename));

    private async Task<byte[]> CreatePaddedXmlAsync(int length)
    {
        var sample = await ReadSampleAsync("nfe", "nfe.xml");
        Assert.That(sample.Length, Is.LessThan(length));
        var xml = new byte[length];
        sample.CopyTo(xml, 0);
        Array.Fill(xml, (byte)' ', sample.Length, length - sample.Length);
        return xml;
    }

    private FiscalDocumentsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new FiscalDocumentsDbContext(options);
    }

    private async Task AssertNoDocumentOrOutboxAsync()
    {
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.Zero);
        Assert.That(await context.FiscalDocumentContents.CountAsync(), Is.Zero);
        Assert.That(await context.OutboxMessages.CountAsync(), Is.Zero);
    }

    private void AssertNoSensitiveLogs(byte[] xml)
    {
        var logs = string.Join(Environment.NewLine, factory.LogMessages);
        Assert.That(logs, Does.Not.Contain(Encoding.UTF8.GetString(xml)));
        Assert.That(logs, Does.Not.Contain("00000000000000"));
        Assert.That(logs, Does.Not.Contain("synthetic-upload.xml"));
        Assert.That(logs, Does.Not.Contain(ApiKeyAuthenticationTests.OperationalKey));
        Assert.That(logs, Does.Not.Contain(Convert.ToHexStringLower(SHA256.HashData(xml))));
    }

    private sealed record StaticCurrentActor(string? ActorId) : ICurrentActor;

    private static async Task<JsonDocument> ReadBodyAsync(HttpResponseMessage response) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

    private sealed class UnbufferedMultipartContent : HttpContent
    {
        private readonly byte[] body;

        public UnbufferedMultipartContent(byte[] body, string boundary)
        {
            this.body = body;
            Headers.ContentType = MediaTypeHeaderValue.Parse(
                $"multipart/form-data; boundary=\"{boundary}\"");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(body, 0, body.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

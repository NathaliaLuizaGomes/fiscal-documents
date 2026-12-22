using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDocuments.Api.Security;
using FiscalDocuments.Api.Uploads;
using FiscalDocuments.Application.Abstractions.Messaging;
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
    public async Task LocationPointsToApprovedButNotYetImplementedIndividualRoute()
    {
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        using var response = await PostUploadAsync(xml);
        var location = response.Headers.Location?.OriginalString
            ?? throw new AssertionException("The new document response did not contain a Location header.");
        using var request = new HttpRequestMessage(HttpMethod.Get, location);
        request.Headers.TryAddWithoutValidation(
            ApiKeyAuthenticationDefaults.HeaderName,
            ApiKeyAuthenticationTests.OperationalKey);
        using var details = await client.SendAsync(request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(location, Does.StartWith("/api/v1/fiscal-documents/"));
        Assert.That(details.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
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

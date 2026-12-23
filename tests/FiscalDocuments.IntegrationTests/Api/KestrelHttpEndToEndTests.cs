using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Outbox;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Models;
using FiscalDocuments.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace FiscalDocuments.IntegrationTests.Api;

[TestFixture]
[Category("Kestrel")]
[NonParallelizable]
public sealed class KestrelHttpEndToEndTests
{
    private const int MaximumXmlBytes = 5 * 1024 * 1024;
    private const int MaximumMultipartOverheadBytes = 64 * 1024;
    private const long MaximumRequestBytes = MaximumXmlBytes + MaximumMultipartOverheadBytes;
    private const string Boundary = "fiscal-documents-kestrel-test-boundary";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string operationalKey = NewApiKey();
    private string administrativeKey = NewApiKey();
    private readonly string brokerPassword = "synthetic-" + Guid.NewGuid().ToString("N");
    private PostgreSqlContainer database = null!;
    private RabbitMqContainer broker = null!;
    private KestrelApiProcess api = null!;
    private HttpClient client = null!;
    private string connectionString = null!;
    private bool brokerStarted;

    [OneTimeSetUp]
    public async Task StartKestrelAndPostgreSql()
    {
        while (StringComparer.Ordinal.Equals(operationalKey, administrativeKey))
        {
            administrativeKey = NewApiKey();
        }

        database = CreatePostgreSqlContainer();
        broker = CreateRabbitMqContainer();

        try
        {
            await database.StartAsync();
            connectionString = database.GetConnectionString();
            await using (var context = CreateContext())
            {
                await context.Database.MigrateAsync();
            }

            api = await KestrelApiProcess.StartAsync(connectionString, operationalKey, administrativeKey);
            client = new HttpClient
            {
                BaseAddress = api.Address,
                Timeout = TimeSpan.FromSeconds(30)
            };
        }
        catch
        {
            client?.Dispose();
            if (api is not null)
            {
                await api.DisposeAsync();
            }

            await broker.DisposeAsync();
            await database.DisposeAsync();
            throw;
        }
    }

    [OneTimeTearDown]
    public async Task StopKestrelAndContainers()
    {
        client?.Dispose();
        if (api is not null)
        {
            await api.DisposeAsync();
            var output = api.CapturedOutput;
            Assert.Multiple(() =>
            {
                Assert.That(output, Does.Not.Contain(operationalKey));
                Assert.That(output, Does.Not.Contain(administrativeKey));
                Assert.That(output, Does.Not.Contain("Synthetic Kestrel audit reason"));
                Assert.That(output, Does.Not.Contain("synthetic-query-marker-6f"));
                Assert.That(output, Does.Not.Contain("forged-client-identity"));
                Assert.That(output, Does.Not.Contain("<NFe"));
                Assert.That(output, Does.Not.Contain("00000000000000"));
            });
        }

        if (broker is not null)
        {
            await broker.DisposeAsync();
        }

        if (database is not null)
        {
            await database.DisposeAsync();
        }
    }

    [SetUp]
    public async Task ClearDatabase()
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE fiscal_document_inbox, fiscal_document_summaries, fiscal_document_contents, " +
            "fiscal_documents, administrative_audits, outbox_messages");
    }

    [Test]
    public async Task HealthChecks_UseKestrelMethodsAndRemainAnonymous()
    {
        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/health/live"));
        using var post = await client.PostAsync("/health/live", content: null);
        using var optionsRequest = new HttpRequestMessage(HttpMethod.Options, "/health/ready");
        using var options = await client.SendAsync(optionsRequest);
        var rawPost = await SendRawRequestAsync(
            $"POST /health/live HTTP/1.1\r\nHost: {api.Address.Authority}\r\nConnection: close\r\n\r\n");
        var postHasAllow = post.Headers.TryGetValues("Allow", out var postAllow)
            || post.Content.Headers.TryGetValues("Allow", out postAllow);
        var optionsHasAllow = options.Headers.TryGetValues("Allow", out var optionsAllow)
            || options.Content.Headers.TryGetValues("Allow", out optionsAllow);

        Assert.Multiple(() =>
        {
            Assert.That(live.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(ready.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(head.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(post.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
            Assert.That(options.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
            Assert.That(postHasAllow, Is.True,
                $"{post.Headers}{post.Content.Headers} raw={rawPost}");
            Assert.That(optionsHasAllow, Is.True,
                $"{options.Headers}{options.Content.Headers}");
            Assert.That(postAllow, Is.EquivalentTo(["GET", "HEAD"]));
            Assert.That(optionsAllow, Is.EquivalentTo(["GET", "HEAD"]));
            Assert.That(rawPost, Does.Contain("Allow: GET, HEAD"));
        });
        Assert.That(await head.Content.ReadAsByteArrayAsync(), Is.Empty);
    }

    [Test]
    public async Task Swagger_IsServedOnlyInDevelopmentOverKestrel()
    {
        using var development = await client.GetAsync("/swagger/v1/swagger.json");
        using var developmentUi = await client.GetAsync("/");
        using var developmentScript = await client.GetAsync("/app.js");
        await using var productionApi = await KestrelApiProcess.StartAsync(
            connectionString, operationalKey, administrativeKey, environment: "Production");
        using var productionClient = new HttpClient
        {
            BaseAddress = productionApi.Address,
            Timeout = TimeSpan.FromSeconds(15)
        };
        using var productionRequest = new HttpRequestMessage(HttpMethod.Get, "/swagger/v1/swagger.json");
        productionRequest.Headers.TryAddWithoutValidation("X-Api-Key", operationalKey);
        using var production = await productionClient.SendAsync(productionRequest);
        using var productionUi = await productionClient.GetAsync("/");
        using var productionScript = await productionClient.GetAsync("/app.js");
        using var protectedApi = await productionClient.GetAsync("/api/v1/fiscal-documents");
        using var authorizedUiRequest = new HttpRequestMessage(HttpMethod.Get, "/");
        authorizedUiRequest.Headers.TryAddWithoutValidation("X-Api-Key", operationalKey);
        using var authorizedUi = await productionClient.SendAsync(authorizedUiRequest);
        using var authorizedScriptRequest = new HttpRequestMessage(HttpMethod.Get, "/app.js");
        authorizedScriptRequest.Headers.TryAddWithoutValidation("X-Api-Key", operationalKey);
        using var authorizedScript = await productionClient.SendAsync(authorizedScriptRequest);

        Assert.That(development.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(developmentUi.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(developmentScript.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(
            developmentUi.Headers.GetValues("Content-Security-Policy").Single(),
            Does.Contain("frame-ancestors 'none'"));
        Assert.That(developmentUi.Headers.CacheControl?.ToString(), Is.EqualTo("no-store"));
        Assert.That(production.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(productionUi.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(productionScript.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(authorizedUi.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(authorizedScript.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(protectedApi.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Upload_AcceptsContentLengthAndHttp11ChunkedBodiesAndPreservesBytes()
    {
        var nfe = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        var cte = await ReadSyntheticXmlAsync("cte", "cte.xml");

        using var contentLengthResponse = await PostUploadAsync(nfe);
        using var chunkedResponse = await PostUploadAsync(cte, useChunkedTransfer: true);

        Assert.That(contentLengthResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        Assert.That(chunkedResponse.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        await using var context = CreateContext();
        var contents = await context.FiscalDocumentContents.OrderBy(x => x.DocumentId).ToArrayAsync();
        Assert.That(contents.Select(x => x.OriginalContent), Is.EquivalentTo([nfe, cte]));
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(2));
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task Upload_AcceptsExactXmlLimitAndRejectsOversizeContentLengthAndChunkedXml()
    {
        var xml = await CreatePaddedXmlAsync(MaximumXmlBytes);
        var exactBody = BuildMultipartBody(xml);
        var oversizedXml = await CreatePaddedUtf8XmlAsync(MaximumXmlBytes + 1);
        var oversizedBody = BuildMultipartBody(oversizedXml);
        Assert.That(exactBody.Length, Is.LessThan(MaximumRequestBytes));
        Assert.That(oversizedBody.Length, Is.LessThan(MaximumRequestBytes));

        using var exact = await PostMultipartBodyAsync(exactBody, useChunkedTransfer: false);
        Assert.That(exact.StatusCode, Is.EqualTo(HttpStatusCode.Created),
            await exact.Content.ReadAsStringAsync());

        using var oversized = await PostMultipartBodyAsync(oversizedBody, useChunkedTransfer: true);
        Assert.That(oversized.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        var declaredOversize = await SendRawRequestAsync(
            $"POST /api/v1/fiscal-documents HTTP/1.1\r\n" +
            $"Host: {api.Address.Authority}\r\n" +
            $"X-Api-Key: {operationalKey}\r\n" +
            $"Content-Type: multipart/form-data; boundary={Boundary}\r\n" +
            $"Content-Length: {MaximumRequestBytes + 1}\r\n" +
            "Connection: close\r\n\r\n");
        Assert.That(ReadStatusCode(declaredOversize), Is.EqualTo(413), declaredOversize);
        await AssertOnlyExactLimitDocumentPersistedAsync(xml);
    }

    [Test]
    public async Task Upload_RejectsMalformedMultipartHeadersAndUnsupportedMediaWithoutPersistence()
    {
        var xml = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        var malformedHeaders = Enumerable.Range(0, 15)
            .Select(index => $"X-Synthetic-{index}: value")
            .ToArray();
        var invalidHeaderBody = BuildMultipartBody(xml, sectionHeaders: malformedHeaders);
        var wrongFieldBody = BuildMultipartBody(xml, fieldName: "document");
        var multipleFilesBody = BuildMultipartBody(
            xml,
            additionalSection:
                $"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"second.xml\"\r\n\r\nx\r\n");
        var excessiveOverheadBody = BuildMultipartBody(
            xml,
            additionalSection:
                $"--{Boundary}\r\nContent-Disposition: form-data; name=\"extra\"\r\n\r\n" +
                new string('x', MaximumMultipartOverheadBytes + 1));

        using var unauthorized = await PostMultipartBodyAsync(
            BuildMultipartBody(xml), useChunkedTransfer: false, includeApiKey: false);
        using var invalidCredential = await PostUploadWithKeyAsync(xml, "invalid-synthetic-key");
        using var wrongMediaType = await PostMultipartBodyAsync(
            xml,
            useChunkedTransfer: false,
            contentType: "application/xml");
        using var invalidBoundary = await PostMultipartBodyAsync(
            [],
            useChunkedTransfer: false,
            contentType: "multipart/form-data; boundary=invalid@boundary");
        using var wrongField = await PostMultipartBodyAsync(wrongFieldBody, useChunkedTransfer: false);
        using var multipleFiles = await PostMultipartBodyAsync(multipleFilesBody, useChunkedTransfer: false);
        using var excessiveOverhead = await PostMultipartBodyAsync(excessiveOverheadBody, useChunkedTransfer: true);
        using var excessiveHeaders = await PostMultipartBodyAsync(invalidHeaderBody, useChunkedTransfer: false);
        using var invalidXml = await PostUploadAsync(Encoding.UTF8.GetBytes("<NFe>"));

        Assert.Multiple(() =>
        {
            Assert.That(unauthorized.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(invalidCredential.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(wrongMediaType.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
            Assert.That(invalidBoundary.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(wrongField.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(multipleFiles.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(excessiveOverhead.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
            Assert.That(excessiveHeaders.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(invalidXml.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        });

        var invalidXmlBody = await invalidXml.Content.ReadAsStringAsync();
        Assert.That(invalidXmlBody, Does.Not.Contain("<NFe>"));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task Kestrel_RejectsMalformedHttpFramingBeforeApplicationProblemDetails()
    {
        var rawResponse = await SendRawRequestAsync(
            $"POST /api/v1/fiscal-documents HTTP/1.1\r\n" +
            $"Host: {api.Address.Authority}\r\n" +
            "Content-Type: multipart/form-data; boundary=test\r\n" +
            "Content-Length: 0\r\n" +
            "Content-Length: 1\r\n" +
            "Connection: close\r\n\r\n");

        Assert.That(ReadStatusCode(rawResponse), Is.EqualTo(400), rawResponse);
        Assert.That(rawResponse, Does.Not.Contain("application/problem+json"));
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task PhysicalDisconnectDuringIncompleteMultipartDoesNotPersistDocumentOrOutbox()
    {
        var xml = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        var incompleteBody = BuildMultipartBody(xml, includeClosingBoundary: false);
        var declaredLength = incompleteBody.Length + 1;
        var requestHeaders =
            $"POST /api/v1/fiscal-documents HTTP/1.1\r\n" +
            $"Host: {api.Address.Authority}\r\n" +
            $"X-Api-Key: {operationalKey}\r\n" +
            $"Content-Type: multipart/form-data; boundary={Boundary}\r\n" +
            $"Content-Length: {declaredLength}\r\n" +
            "Connection: close\r\n\r\n";

        var rawResponse = await SendRawRequestAsync(
            requestHeaders, incompleteBody, halfCloseAfterWrite: true);

        Assert.That(rawResponse, Is.Empty,
            "The client disconnected before sending the declared Content-Length; Kestrel closed without a response.");
        await AssertNoDocumentOrOutboxAsync();
    }

    [Test]
    public async Task CommittedUploadWithUnreadResponse_IsRecoveredByIdempotentHttpReplay()
    {
        var xml = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        var body = BuildMultipartBody(xml);
        var requestHeaders =
            $"POST /api/v1/fiscal-documents HTTP/1.1\r\n" +
            $"Host: {api.Address.Authority}\r\n" +
            $"X-Api-Key: {operationalKey}\r\n" +
            $"Content-Type: multipart/form-data; boundary={Boundary}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: keep-alive\r\n\r\n";

        using var socket = await SendCompleteRequestWithoutReadingResponseAsync(requestHeaders, body);
        var committed = await WaitForDocumentByHashAsync(Convert.ToHexStringLower(SHA256.HashData(xml)));
        socket.Dispose();

        using var replay = await PostUploadAsync(xml);
        using var replayBody = await ReadJsonAsync(replay);
        Assert.Multiple(() =>
        {
            Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(replayBody.RootElement.GetProperty("id").GetGuid(), Is.EqualTo(committed.Id));
        });
        await using var context = CreateContext();
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task IfMatch_UsesKestrelValuesAndPreservesConditionalUpdateStatuses()
    {
        var xml = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        using var created = await PostUploadAsync(xml);
        using var createdBody = await ReadJsonAsync(created);
        var id = createdBody.RootElement.GetProperty("id").GetGuid();
        using var detailsResponse = await SendGetAsync($"/api/v1/fiscal-documents/{id:D}", operationalKey);
        using var details = await ReadJsonAsync(detailsResponse);
        var etag = detailsResponse.Headers.ETag?.ToString()
            ?? throw new AssertionException("Kestrel GET did not return an ETag.");
        var updateBody = CreateUpdateBody(
            details.RootElement, description: "Synthetic changed description");

        using var absent = await SendUpdateAsync(id, null, updateBody, administrativeKey);
        var emptyRaw = await SendRawUpdateAsync(id, string.Empty, updateBody);
        var whitespaceRaw = await SendRawUpdateAsync(id, "   ", updateBody);
        using var malformed = await SendUpdateAsync(id, "not-an-etag", updateBody, administrativeKey);
        var duplicateRaw = await SendRawUpdateAsync(id, [etag, etag], updateBody);
        using var multiple = await SendUpdateAsync(id, $"{etag}, {etag}", updateBody, administrativeKey);
        using var wildcard = await SendUpdateAsync(id, "*", updateBody, administrativeKey);
        using var weak = await SendUpdateAsync(id, $"W/{etag}", updateBody, administrativeKey);
        using var stale = await SendUpdateAsync(
            id, "\"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa\"", updateBody, administrativeKey);
        using var operationalPut = await SendUpdateAsync(id, etag, updateBody, operationalKey);
        using var operationalDelete = await SendDeleteAsync(id, etag, operationalKey);

        Assert.Multiple(() =>
        {
            Assert.That(absent.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionRequired));
            Assert.That(ReadStatusCode(emptyRaw), Is.EqualTo(400), emptyRaw);
            Assert.That(ReadStatusCode(whitespaceRaw), Is.EqualTo(400), whitespaceRaw);
            Assert.That(malformed.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(ReadStatusCode(duplicateRaw), Is.EqualTo(400), duplicateRaw);
            Assert.That(multiple.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(wildcard.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(weak.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
            Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
            Assert.That(operationalPut.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(operationalDelete.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        });

        using var updated = await SendUpdateAsync(id, etag, updateBody, administrativeKey);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertNoStore(updated);
        Assert.That(updated.Headers.ETag, Is.Not.Null);
        Assert.That(updated.Headers.ETag!.ToString(), Is.Not.EqualTo(etag));
    }

    [Test]
    public async Task HttpPipeline_ProcessesAllFiscalTypesAndPreservesOriginalDataAcrossAdministration()
    {
        await StartBrokerAsync();
        var rabbitOptions = CreateRabbitMqOptions();
        var host = CreateWorkerHost(rabbitOptions);
        await host.StartAsync();
        try
        {
            var cases = new[]
            {
                new FiscalSample("nfe", "nfe.xml", FiscalDocumentType.NFe, "SP", 123.45m,
                    DateTimeOffset.Parse("2025-01-02T10:30:00-03:00", CultureInfo.InvariantCulture)),
                new FiscalSample("cte", "cte.xml", FiscalDocumentType.CTe, "RJ", 25.50m,
                    DateTimeOffset.Parse("2025-01-02T13:30:00+00:00", CultureInfo.InvariantCulture)),
                new FiscalSample("nfse", "nfse-nacional.xml", FiscalDocumentType.NFSe, null, 87.25m,
                    DateTimeOffset.Parse("2025-01-02T10:30:00-03:00", CultureInfo.InvariantCulture))
            };

            Guid nfeId = Guid.Empty;
            string nfeEtag = string.Empty;
            byte[] nfeBytes = [];
            string? nfeIdentity = null;
            DateTimeOffset nfeIssuedAt = default;
            string? nfeStateCode = null;
            decimal? nfeTotalAmount = null;
            foreach (var sample in cases)
            {
                var xml = await ReadSyntheticXmlAsync(sample.Folder, sample.File);
                var parsed = await host.Services.GetRequiredService<IFiscalDocumentXmlProcessor>()
                    .ProcessAsync(xml, CancellationToken.None);
                Assert.That(parsed.Error, Is.Null, sample.File);
                Assert.That(parsed.Identity, Is.Not.Null, sample.File);
                Assert.That(parsed.AdministrativeData, Is.Not.Null, sample.File);
                Assert.That(parsed.Identity!.Type, Is.EqualTo(sample.Type));
                Assert.That(parsed.AdministrativeData!.StateCode, Is.EqualTo(sample.StateCode));
                Assert.That(parsed.AdministrativeData.TotalAmount, Is.EqualTo(sample.TotalAmount));
                Assert.That(parsed.AdministrativeData.IssuedAt, Is.EqualTo(sample.IssuedAt));

                using var created = await PostUploadAsync(xml);
                using var createdBody = await ReadJsonAsync(created);
                Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created), sample.File);
                var id = createdBody.RootElement.GetProperty("id").GetGuid();
                Assert.That(created.Headers.Location?.OriginalString, Is.EqualTo($"/api/v1/fiscal-documents/{id:D}"));

                using var detailsResponse = await SendGetAsync(
                    created.Headers.Location!.OriginalString, operationalKey);
                using var details = await ReadJsonAsync(detailsResponse);
                Assert.That(detailsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                AssertNoStore(detailsResponse);
                Assert.That(details.RootElement.GetProperty("issuerTaxId").GetString(),
                    Is.EqualTo(parsed.AdministrativeData.IssuerTaxId));
                Assert.That(details.RootElement.GetProperty("recipientTaxId").GetString(),
                    Is.EqualTo(parsed.AdministrativeData.RecipientTaxId));
                Assert.That(details.RootElement.GetProperty("stateCode").GetString(),
                    Is.EqualTo(parsed.AdministrativeData.StateCode));
                Assert.That(details.RootElement.GetProperty("totalAmount").GetDecimal(),
                    Is.EqualTo(parsed.AdministrativeData.TotalAmount));
                Assert.That(details.RootElement.GetProperty("issuedAt").GetDateTimeOffset(),
                    Is.EqualTo(parsed.AdministrativeData.IssuedAt));
                var currentEtag = detailsResponse.Headers.ETag?.ToString()
                    ?? throw new AssertionException("Kestrel GET did not return an ETag.");

                using var duplicate = await PostUploadAsync(xml);
                using var duplicateBody = await ReadJsonAsync(duplicate);
                Assert.That(duplicate.StatusCode, Is.EqualTo(HttpStatusCode.OK), sample.File);
                Assert.That(duplicateBody.RootElement.GetProperty("id").GetGuid(), Is.EqualTo(id));

                var changedXml = AppendSyntheticComment(sample.Folder, xml);
                using var conflict = await PostUploadAsync(changedXml);
                Assert.That(conflict.StatusCode, Is.EqualTo(HttpStatusCode.Conflict), sample.File);

                await WaitForPipelineAsync(id);
                await AssertPersistedPipelineAsync(
                    id, xml, parsed.Identity.CanonicalValue, sample, parsed.AdministrativeData);

                if (sample.Type == FiscalDocumentType.NFe)
                {
                    nfeId = id;
                    nfeEtag = currentEtag;
                    nfeBytes = xml;
                    nfeIdentity = parsed.Identity.CanonicalValue;
                    nfeIssuedAt = parsed.AdministrativeData.IssuedAt;
                    nfeStateCode = parsed.AdministrativeData.StateCode;
                    nfeTotalAmount = parsed.AdministrativeData.TotalAmount;
                }
            }

            Assert.That(nfeIdentity, Is.Not.Null);
            await AssertDocumentCountsAsync(expectedDocuments: 3, expectedOutbox: 3, expectedInbox: 3);

            using (var filtered = await SendGetAsync(
                       "/api/v1/fiscal-documents?taxId=synthetic-query-marker-6f", operationalKey))
            {
                Assert.That(filtered.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            }

            var reason = "Synthetic Kestrel audit reason";
            var administrativeBody = CreateUpdateBody(
                issuerTaxId: "0000A000000000",
                issuedAt: nfeIssuedAt.AddDays(1),
                recipientTaxId: "00000000000098",
                stateCode: "RJ",
                totalAmount: 999.99m,
                description: "Synthetic administrative correction",
                reason);
            using var update = await SendUpdateAsync(
                nfeId, nfeEtag, administrativeBody, administrativeKey, includeForgedActor: true);
            using var updatedBody = await ReadJsonAsync(update);
            Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            AssertNoStore(update);
            Assert.That(updatedBody.RootElement.GetProperty("issuerTaxId").GetString(),
                Is.EqualTo("0000A000000000"));
            Assert.That(updatedBody.RootElement.GetProperty("issuedAt").GetDateTimeOffset(),
                Is.EqualTo(nfeIssuedAt.AddDays(1)));
            Assert.That(updatedBody.RootElement.GetProperty("recipientTaxId").GetString(),
                Is.EqualTo("00000000000098"));
            Assert.That(updatedBody.RootElement.GetProperty("stateCode").GetString(), Is.EqualTo("RJ"));
            Assert.That(updatedBody.RootElement.GetProperty("totalAmount").GetDecimal(), Is.EqualTo(999.99m));
            Assert.That(updatedBody.RootElement.GetProperty("description").GetString(),
                Is.EqualTo("Synthetic administrative correction"));
            Assert.That(updatedBody.RootElement.TryGetProperty("reason", out _), Is.False);
            Assert.That(updatedBody.RootElement.TryGetProperty("contentHash", out _), Is.False);
            var updatedEtag = update.Headers.ETag?.ToString()
                ?? throw new AssertionException("Kestrel PUT did not return an ETag.");

            using var staleUpdate = await SendUpdateAsync(nfeId, nfeEtag, administrativeBody, administrativeKey);
            Assert.That(staleUpdate.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

            await AssertOriginalContentAndSummaryAsync(
                nfeId,
                nfeBytes,
                nfeIdentity!,
                nfeIssuedAt,
                nfeStateCode,
                nfeTotalAmount);
            await AssertAuditAsync(nfeId, reason);

            using var deleted = await SendDeleteAsync(nfeId, updatedEtag, administrativeKey);
            using var getDeleted = await SendGetAsync(
                $"/api/v1/fiscal-documents/{nfeId:D}", operationalKey);
            Assert.Multiple(() =>
            {
                Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
                AssertNoStore(deleted);
                Assert.That(getDeleted.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            });
            await AssertDeletedStateAsync(nfeId);
            await AssertDocumentCountsAsync(expectedDocuments: 2, expectedOutbox: 3, expectedInbox: 3);
        }
        finally
        {
            await StopWorkerHostAsync(host);
        }
    }

    [Test]
    public async Task IngestionSucceedsWithoutRabbitMqAndPendingOutboxIsProcessedWhenItReturns()
    {
        await using var delayedBroker = CreateRabbitMqContainer();
        var xml = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        using var created = await PostUploadAsync(xml);
        using var createdBody = await ReadJsonAsync(created);
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var id = createdBody.RootElement.GetProperty("id").GetGuid();
        await using (var context = CreateContext())
        {
            var outbox = await context.OutboxMessages.SingleAsync(x => x.DocumentId == id);
            Assert.That(outbox.ProcessedAtUtcTicks, Is.Null);
            Assert.That(await context.FiscalDocumentInbox.AnyAsync(x => x.DocumentId == id), Is.False);
        }

        await delayedBroker.StartAsync();
        var worker = CreateWorkerHost(CreateRabbitMqOptions(delayedBroker));
        try
        {
            await worker.StartAsync();
            var parsed = await worker.Services.GetRequiredService<IFiscalDocumentXmlProcessor>()
                .ProcessAsync(xml, CancellationToken.None);
            Assert.That(parsed.Error, Is.Null);
            Assert.That(parsed.Identity, Is.Not.Null);
            await WaitForPipelineAsync(id);
            await AssertPersistedPipelineAsync(
                id,
                xml,
                parsed.Identity!.CanonicalValue,
                new FiscalSample(
                    "nfe",
                    "nfe.xml",
                    FiscalDocumentType.NFe,
                    "SP",
                    123.45m,
                    DateTimeOffset.Parse("2025-01-02T10:30:00-03:00", CultureInfo.InvariantCulture)),
                parsed.AdministrativeData!);
        }
        finally
        {
            await StopWorkerHostAsync(worker);
        }
    }

    [Test]
    public async Task ConcurrentIdenticalUploadsOverKestrelCreateOneDocumentAndOutboxEvent()
    {
        var xml = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTask = SendAfterGateAsync(gate.Task, xml);
        var secondTask = SendAfterGateAsync(gate.Task, xml);
        gate.SetResult();
        var responses = await Task.WhenAll(firstTask, secondTask);
        try
        {
            var ids = new List<Guid>();
            foreach (var response in responses)
            {
                using (response)
                using (var body = await ReadJsonAsync(response))
                {
                    ids.Add(body.RootElement.GetProperty("id").GetGuid());
                }
            }

            Assert.Multiple(() =>
            {
                Assert.That(responses.Select(x => x.StatusCode),
                    Is.EquivalentTo([HttpStatusCode.Created, HttpStatusCode.OK]));
                Assert.That(ids.Distinct().Count(), Is.EqualTo(1));
            });
            await AssertDocumentCountsAsync(expectedDocuments: 1, expectedOutbox: 1, expectedInbox: 0);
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
    [Explicit("Executa os exemplos curl do README contra PostgreSQL e Kestrel descartáveis.")]
    [Category("CurlExamples")]
    public async Task ReadmeCurlFlow_RunsAgainstRealKestrel()
    {
        var root = new Uri(client.BaseAddress!, "/");
        var live = await RunCurlAsync(["--fail-with-body", $"{root}health/live"]);
        var ready = await RunCurlAsync(["--fail-with-body", $"{root}health/ready"]);
        var swagger = await RunCurlAsync(["--fail-with-body", $"{root}swagger/v1/swagger.json"]);
        Assert.Multiple(() =>
        {
            Assert.That(ReadCurlStatus(live), Is.EqualTo(200));
            Assert.That(ReadCurlStatus(ready), Is.EqualTo(200));
            Assert.That(ReadCurlStatus(swagger), Is.EqualTo(200));
        });

        var samplePath = Path.Combine(
            TestContext.CurrentContext.TestDirectory, "samples", "xml", "nfe", "nfe.xml");
        var collection = new Uri(root, "api/v1/fiscal-documents");
        var uploadArgs = new[]
        {
            "--fail-with-body", "--include", "--request", "POST", collection.ToString(),
            "--form", $"file=@{samplePath};type=application/xml"
        };
        var first = await RunCurlAsync(uploadArgs, operationalKey);
        var duplicate = await RunCurlAsync(uploadArgs, operationalKey);
        Assert.That(ReadCurlStatus(first), Is.EqualTo(201));
        Assert.That(ReadCurlStatus(duplicate), Is.EqualTo(200));
        var location = GetCurlHeader(first, "Location");
        Assert.That(location, Is.Not.Null);
        using var firstBody = JsonDocument.Parse(GetCurlBody(first));
        using var duplicateBody = JsonDocument.Parse(GetCurlBody(duplicate));
        var id = firstBody.RootElement.GetProperty("id").GetGuid();
        Assert.That(duplicateBody.RootElement.GetProperty("id").GetGuid(), Is.EqualTo(id));

        var list = await RunCurlAsync(
            ["--fail-with-body", new Uri(collection, "?pageNumber=1&pageSize=20").ToString()],
            operationalKey);
        var filtered = await RunCurlAsync(
            ["--fail-with-body", new Uri(collection, "?type=NFe&stateCode=SP&taxId=00000000000000").ToString()],
            operationalKey);
        Assert.That(ReadCurlStatus(list), Is.EqualTo(200));
        Assert.That(ReadCurlStatus(filtered), Is.EqualTo(200));

        var detailsUrl = new Uri(collection, $"/api/v1/fiscal-documents/{id:D}");
        var details = await RunCurlAsync(["--fail-with-body", "--include", detailsUrl.ToString()], operationalKey);
        var etag = GetCurlHeader(details, "ETag")
            ?? throw new AssertionException("The documented GET did not return an ETag.");
        Assert.That(ReadCurlStatus(details), Is.EqualTo(200));

        var updateBody =
            "{\"issuerTaxId\":\"00000000000000\",\"issuedAt\":\"2025-01-02T10:30:00-03:00\"," +
            "\"recipientTaxId\":null,\"stateCode\":\"SP\",\"totalAmount\":125.50," +
            "\"description\":\"Correção cadastral sintética\",\"reason\":\"Chamado sintético 123\"}";
        var put = await RunCurlAsync(
            [
                "--fail-with-body", "--include", "--request", "PUT", detailsUrl.ToString(),
                "--header", $"If-Match: {etag}",
                "--header", "Content-Type: application/json",
                "--data-raw", updateBody
            ],
            administrativeKey);
        Assert.That(ReadCurlStatus(put), Is.EqualTo(200));
        var updatedEtag = GetCurlHeader(put, "ETag")
            ?? throw new AssertionException("The documented PUT did not return an ETag.");

        var updatedDetails = await RunCurlAsync(
            ["--fail-with-body", "--include", detailsUrl.ToString()], operationalKey);
        Assert.That(ReadCurlStatus(updatedDetails), Is.EqualTo(200));
        var delete = await RunCurlAsync(
            [
                "--fail-with-body", "--request", "DELETE", detailsUrl.ToString(),
                "--header", $"If-Match: {updatedEtag}"
            ],
            administrativeKey);
        Assert.That(ReadCurlStatus(delete), Is.EqualTo(204));

        var missing = await RunCurlAsync(
            ["--include", "--output", "-", detailsUrl.ToString()], operationalKey);
        Assert.That(ReadCurlStatus(missing), Is.EqualTo(404));
    }

    private async Task<HttpResponseMessage> SendAfterGateAsync(Task gate, byte[] xml)
    {
        await gate;
        return await PostUploadAsync(xml);
    }

    private async Task<HttpResponseMessage> PostUploadAsync(
        byte[] xml,
        string? apiKey = null,
        bool useChunkedTransfer = false)
    {
        var body = BuildMultipartBody(xml);
        return await PostMultipartBodyAsync(
            body,
            useChunkedTransfer,
            apiKey: apiKey ?? operationalKey);
    }

    private Task<HttpResponseMessage> PostUploadWithKeyAsync(byte[] xml, string apiKey) =>
        PostMultipartBodyAsync(BuildMultipartBody(xml), useChunkedTransfer: false, apiKey: apiKey);

    private async Task<HttpResponseMessage> PostMultipartBodyAsync(
        byte[] body,
        bool useChunkedTransfer,
        string? apiKey = null,
        string contentType = $"multipart/form-data; boundary={Boundary}",
        bool includeApiKey = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/fiscal-documents")
        {
            Content = useChunkedTransfer
                ? new UnbufferedContent(body)
                : new ByteArrayContent(body),
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        if (includeApiKey)
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey ?? operationalKey);
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private async Task<HttpResponseMessage> SendGetAsync(string path, string apiKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private async Task<HttpResponseMessage> SendUpdateAsync(
        Guid id,
        string? etag,
        object body,
        string? apiKey = null,
        bool includeForgedActor = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/fiscal-documents/{id:D}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, WebJson), Encoding.UTF8, "application/json")
        };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        }

        if (includeForgedActor)
        {
            request.Headers.TryAddWithoutValidation("X-Actor", "forged-client-identity");
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private async Task<HttpResponseMessage> SendDeleteAsync(Guid id, string etag, string apiKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/fiscal-documents/{id:D}");
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private async Task<string> SendRawUpdateAsync(Guid id, string? ifMatch, object body)
    {
        var serializedBody = JsonSerializer.SerializeToUtf8Bytes(body, WebJson);
        var ifMatchHeader = ifMatch is null ? string.Empty : $"If-Match: {ifMatch}\r\n";
        var headers =
            $"PUT /api/v1/fiscal-documents/{id:D} HTTP/1.1\r\n" +
            $"Host: {api.Address.Authority}\r\n" +
            $"X-Api-Key: {administrativeKey}\r\n" +
            ifMatchHeader +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {serializedBody.Length}\r\n" +
            "Connection: close\r\n\r\n";
        return await SendRawRequestAsync(headers, serializedBody);
    }

    private async Task<string> SendRawUpdateAsync(Guid id, IReadOnlyList<string> ifMatchValues, object body)
    {
        var serializedBody = JsonSerializer.SerializeToUtf8Bytes(body, WebJson);
        var headers =
            $"PUT /api/v1/fiscal-documents/{id:D} HTTP/1.1\r\n" +
            $"Host: {api.Address.Authority}\r\n" +
            $"X-Api-Key: {administrativeKey}\r\n" +
            string.Join(string.Empty, ifMatchValues.Select(value => $"If-Match: {value}\r\n")) +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {serializedBody.Length}\r\n" +
            "Connection: close\r\n\r\n";
        return await SendRawRequestAsync(headers, serializedBody);
    }

    private async Task<string> SendRawRequestAsync(
        string headers,
        byte[]? body = null,
        bool halfCloseAfterWrite = false)
    {
        using var socket = new TcpClient(AddressFamily.InterNetwork);
        await socket.ConnectAsync(IPAddress.Loopback, api.Address.Port);
        await using var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
        if (body is { Length: > 0 })
        {
            await stream.WriteAsync(body);
        }

        await stream.FlushAsync();
        if (halfCloseAfterWrite)
        {
            socket.Client.Shutdown(SocketShutdown.Send);
        }

        using var response = new MemoryStream();
        var buffer = new byte[4096];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            if (read == 0)
            {
                break;
            }

            response.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(response.ToArray());
    }

    private async Task<TcpClient> SendCompleteRequestWithoutReadingResponseAsync(string headers, byte[] body)
    {
        var socket = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, api.Address.Port);
            var stream = socket.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
            await stream.WriteAsync(body);
            await stream.FlushAsync();
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<FiscalDocumentRecord> WaitForDocumentByHashAsync(string contentHash)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var document = await context.FiscalDocuments
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.ContentHash == contentHash, timeout.Token);
            if (document is not null)
            {
                return document;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private async Task WaitForPipelineAsync(Guid documentId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var outbox = await context.OutboxMessages
                .AsNoTracking()
                .SingleOrDefaultAsync(x => x.DocumentId == documentId, timeout.Token);
            if (outbox?.ProcessedAtUtcTicks is not null
                && await context.FiscalDocumentInbox.AnyAsync(x => x.EventId == outbox.EventId, timeout.Token)
                && await context.FiscalDocumentSummaries.AnyAsync(x => x.DocumentId == documentId, timeout.Token))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private async Task AssertPersistedPipelineAsync(
        Guid id,
        byte[] originalXml,
        string expectedIdentity,
        FiscalSample sample,
        FiscalDocumentAdministrativeData expectedAdministrativeData)
    {
        await using var context = CreateContext();
        var document = await context.FiscalDocuments.SingleAsync(x => x.Id == id);
        var content = await context.FiscalDocumentContents.SingleAsync(x => x.DocumentId == id);
        var outbox = await context.OutboxMessages.SingleAsync(x => x.DocumentId == id);
        var inbox = await context.FiscalDocumentInbox.SingleAsync(x => x.EventId == outbox.EventId);
        var summary = await context.FiscalDocumentSummaries.SingleAsync(x => x.DocumentId == id);
        Assert.Multiple(() =>
        {
            Assert.That(document.DocumentType, Is.EqualTo((int)sample.Type));
            Assert.That(document.FiscalIdentity, Is.EqualTo(expectedIdentity));
            Assert.That(document.IssuerTaxId, Is.EqualTo(expectedAdministrativeData.IssuerTaxId));
            Assert.That(document.RecipientTaxId, Is.EqualTo(expectedAdministrativeData.RecipientTaxId));
            Assert.That(document.ContentHash, Is.EqualTo(
                Convert.ToHexStringLower(SHA256.HashData(originalXml))));
            Assert.That(document.IssuedAtUtcTicks, Is.EqualTo(sample.IssuedAt.UtcTicks));
            Assert.That(document.IssuedAtOffsetMinutes, Is.EqualTo((short)sample.IssuedAt.Offset.TotalMinutes));
            Assert.That(document.StateCode, Is.EqualTo(sample.StateCode));
            Assert.That(document.TotalAmount, Is.EqualTo(sample.TotalAmount));
            Assert.That(document.Description, Is.EqualTo(expectedAdministrativeData.Description));
            Assert.That(content.OriginalContent, Is.EqualTo(originalXml));
            Assert.That(outbox.ProcessedAtUtcTicks, Is.Not.Null);
            Assert.That(outbox.AttemptCount, Is.EqualTo(1));
            Assert.That(inbox.DocumentId, Is.EqualTo(id));
            Assert.That(inbox.EventId, Is.EqualTo(outbox.EventId));
            Assert.That(summary.DocumentType, Is.EqualTo((int)sample.Type));
            Assert.That(summary.IssuedAtUtcTicks, Is.EqualTo(sample.IssuedAt.UtcTicks));
            Assert.That(summary.IssuedAtOffsetMinutes, Is.EqualTo((short)sample.IssuedAt.Offset.TotalMinutes));
            Assert.That(summary.TotalAmount, Is.EqualTo(sample.TotalAmount));
            Assert.That(summary.StateCode, Is.EqualTo(sample.StateCode));
        });
    }

    private async Task AssertOriginalContentAndSummaryAsync(
        Guid id,
        byte[] originalXml,
        string originalIdentity,
        DateTimeOffset originalIssuedAt,
        string? originalStateCode,
        decimal? originalTotalAmount)
    {
        await using var context = CreateContext();
        var document = await context.FiscalDocuments.SingleAsync(x => x.Id == id);
        var content = await context.FiscalDocumentContents.SingleAsync(x => x.DocumentId == id);
        var outboxCount = await context.OutboxMessages.CountAsync(x => x.DocumentId == id);
        var summary = await context.FiscalDocumentSummaries.SingleAsync(x => x.DocumentId == id);
        Assert.Multiple(() =>
        {
            Assert.That(document.FiscalIdentity, Is.EqualTo(originalIdentity));
            Assert.That(document.ContentHash, Is.EqualTo(
                Convert.ToHexStringLower(SHA256.HashData(originalXml))));
            Assert.That(content.OriginalContent, Is.EqualTo(originalXml));
            Assert.That(summary.IssuedAtUtcTicks, Is.EqualTo(originalIssuedAt.UtcTicks));
            Assert.That(summary.IssuedAtOffsetMinutes, Is.EqualTo((short)originalIssuedAt.Offset.TotalMinutes));
            Assert.That(summary.TotalAmount, Is.EqualTo(originalTotalAmount));
            Assert.That(summary.StateCode, Is.EqualTo(originalStateCode));
            Assert.That(outboxCount, Is.EqualTo(1));
        });
    }

    private async Task AssertAuditAsync(Guid id, string reason)
    {
        await using var context = CreateContext();
        var audit = await context.AdministrativeAudits.SingleAsync(x => x.DocumentId == id);
        Assert.Multiple(() =>
        {
            Assert.That(audit.ChangedBy, Is.EqualTo("fiscal-documents:administrative"));
            Assert.That(audit.Reason, Is.EqualTo(reason));
            Assert.That(audit.ChangedFields, Is.Not.Empty);
        });
    }

    private async Task AssertDeletedStateAsync(Guid id)
    {
        await using var context = CreateContext();
        var inbox = await context.FiscalDocumentInbox.SingleAsync(x => x.DocumentId == id);
        var outbox = await context.OutboxMessages.SingleAsync(x => x.DocumentId == id);
        var documentExists = await context.FiscalDocuments.AnyAsync(x => x.Id == id);
        var contentExists = await context.FiscalDocumentContents.AnyAsync(x => x.DocumentId == id);
        var summaryExists = await context.FiscalDocumentSummaries.AnyAsync(x => x.DocumentId == id);
        var auditCount = await context.AdministrativeAudits.CountAsync(x => x.DocumentId == id);
        Assert.Multiple(() =>
        {
            Assert.That(documentExists, Is.False);
            Assert.That(contentExists, Is.False);
            Assert.That(summaryExists, Is.False);
            Assert.That(auditCount, Is.EqualTo(1));
            Assert.That(inbox.EventId, Is.EqualTo(outbox.EventId));
            Assert.That(outbox.ProcessedAtUtcTicks, Is.Not.Null);
            Assert.That(outbox.AttemptCount, Is.EqualTo(1));
        });
    }

    private async Task AssertOnlyExactLimitDocumentPersistedAsync(byte[] expectedXml)
    {
        await using var context = CreateContext();
        var documents = await context.FiscalDocuments.ToArrayAsync();
        var contents = await context.FiscalDocumentContents.ToArrayAsync();
        var outboxCount = await context.OutboxMessages.CountAsync();
        Assert.Multiple(() =>
        {
            Assert.That(documents, Has.Length.EqualTo(1));
            Assert.That(contents, Has.Length.EqualTo(1));
            Assert.That(contents[0].OriginalContent, Is.EqualTo(expectedXml));
            Assert.That(outboxCount, Is.EqualTo(1));
        });
    }

    private async Task AssertNoDocumentOrOutboxAsync()
    {
        await using var context = CreateContext();
        Assert.Multiple(() =>
        {
            Assert.That(context.FiscalDocuments.Count(), Is.Zero);
            Assert.That(context.FiscalDocumentContents.Count(), Is.Zero);
            Assert.That(context.OutboxMessages.Count(), Is.Zero);
        });
    }

    private async Task AssertDocumentCountsAsync(int expectedDocuments, int expectedOutbox, int expectedInbox)
    {
        await using var context = CreateContext();
        Assert.Multiple(() =>
        {
            Assert.That(context.FiscalDocuments.Count(), Is.EqualTo(expectedDocuments));
            Assert.That(context.OutboxMessages.Count(), Is.EqualTo(expectedOutbox));
            Assert.That(context.FiscalDocumentInbox.Count(), Is.EqualTo(expectedInbox));
        });
    }

    private static void AssertNoStore(HttpResponseMessage response) =>
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);

    private static int? ReadStatusCode(string response)
    {
        var statusLine = response.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        if (statusLine is null || !statusLine.StartsWith("HTTP/", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && int.TryParse(parts[1], out var status) ? status : null;
    }

    private static async Task<string> RunCurlAsync(IReadOnlyCollection<string> arguments, string? apiKey = null)
    {
        var startInfo = new ProcessStartInfo("curl")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = apiKey is not null,
            CreateNoWindow = true
        };
        if (apiKey is not null)
        {
            startInfo.ArgumentList.Add("--config");
            startInfo.ArgumentList.Add("-");
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add("--silent");
        startInfo.ArgumentList.Add("--show-error");
        startInfo.ArgumentList.Add("--max-time");
        startInfo.ArgumentList.Add("20");
        startInfo.ArgumentList.Add("--write-out");
        startInfo.ArgumentList.Add("\n__HTTP_STATUS__:%{http_code}\n");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The curl process could not be started.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        if (apiKey is not null)
        {
            await process.StandardInput.WriteLineAsync($"header = \"X-Api-Key: {EscapeCurlConfig(apiKey)}\"");
            process.StandardInput.Close();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException exception)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync();
            await Task.WhenAll(standardOutput, standardError);
            throw new TimeoutException("The curl process exceeded its 25-second deadline.", exception);
        }

        var output = await standardOutput;
        var error = await standardError;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"curl failed with exit code {process.ExitCode}: {error}");
        }

        return output;
    }

    private static string EscapeCurlConfig(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static int? ReadCurlStatus(string output)
    {
        const string marker = "__HTTP_STATUS__:";
        var markerIndex = output.LastIndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return null;
        }

        var status = output[(markerIndex + marker.Length)..]
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return int.TryParse(status, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string? GetCurlHeader(string output, string name)
    {
        var responseHeaders = output[..Math.Max(0, output.LastIndexOf("\r\n\r\n", StringComparison.Ordinal))];
        foreach (var line in responseHeaders.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator > 0 && StringComparer.OrdinalIgnoreCase.Equals(line[..separator], name))
            {
                return line[(separator + 1)..].Trim();
            }
        }

        return null;
    }

    private static string GetCurlBody(string output)
    {
        var statusIndex = output.LastIndexOf("\n__HTTP_STATUS__:", StringComparison.Ordinal);
        if (statusIndex >= 0)
        {
            output = output[..statusIndex];
        }

        var headerEnd = output.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headerEnd < 0)
        {
            headerEnd = output.IndexOf("\n\n", StringComparison.Ordinal);
            return headerEnd < 0 ? output : output[(headerEnd + 2)..];
        }

        return output[(headerEnd + 4)..];
    }

    private async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

    private static object CreateUpdateBody(JsonElement details, string? description = null) =>
        new
        {
            issuerTaxId = details.GetProperty("issuerTaxId").GetString(),
            issuedAt = details.GetProperty("issuedAt").GetDateTimeOffset().ToString("O", CultureInfo.InvariantCulture),
            recipientTaxId = details.GetProperty("recipientTaxId").GetString(),
            stateCode = details.GetProperty("stateCode").GetString(),
            totalAmount = details.GetProperty("totalAmount").GetDecimal(),
            description = description ?? details.GetProperty("description").GetString(),
            reason = "Synthetic Kestrel audit reason"
        };

    private static object CreateUpdateBody(
        string issuerTaxId,
        DateTimeOffset issuedAt,
        string? recipientTaxId,
        string? stateCode,
        decimal? totalAmount,
        string? description,
        string reason) =>
        new
        {
            issuerTaxId,
            issuedAt = issuedAt.ToString("O", CultureInfo.InvariantCulture),
            recipientTaxId,
            stateCode,
            totalAmount,
            description,
            reason
        };

    private async Task<byte[]> ReadSyntheticXmlAsync(string folder, string file)
    {
        var xml = await File.ReadAllTextAsync(Path.Combine(
            TestContext.CurrentContext.TestDirectory, "samples", "xml", folder, file));
        var encoding = folder == "nfse" ? Encoding.Unicode : Encoding.UTF8;
        if (folder == "nfse")
        {
            xml = xml.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.Ordinal);
        }

        return encoding.GetPreamble().Concat(encoding.GetBytes(xml)).ToArray();
    }

    private async Task<byte[]> CreatePaddedXmlAsync(int length)
    {
        var sample = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        var xmlText = Encoding.UTF8.GetString(sample.AsSpan(Encoding.UTF8.GetPreamble().Length))
            .Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.Ordinal);
        var encoding = Encoding.Unicode;
        var encoded = encoding.GetPreamble().Concat(encoding.GetBytes(xmlText)).ToArray();
        Assert.That(encoded.Length, Is.LessThan(length));
        var padded = new byte[length];
        encoded.CopyTo(padded, 0);
        for (var index = encoded.Length; index < padded.Length; index += 2)
        {
            padded[index] = 0x20;
            padded[index + 1] = 0;
        }

        return padded;
    }

    private async Task<byte[]> CreatePaddedUtf8XmlAsync(int length)
    {
        var sample = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
        Assert.That(sample.Length, Is.LessThan(length));
        var padded = new byte[length];
        sample.CopyTo(padded, 0);
        Array.Fill(padded, (byte)' ', sample.Length, length - sample.Length);
        return padded;
    }

    private static byte[] AppendSyntheticComment(string folder, byte[] original)
    {
        var encoding = folder == "nfse" ? Encoding.Unicode : Encoding.UTF8;
        return original.Concat(encoding.GetBytes("\n<!-- synthetic content change -->")).ToArray();
    }

    private static byte[] BuildMultipartBody(
        byte[] xml,
        string fieldName = "file",
        IEnumerable<string>? sectionHeaders = null,
        string? additionalSection = null,
        bool includeClosingBoundary = true,
        byte[]? epilogue = null)
    {
        using var body = new MemoryStream();
        WriteAscii(body, $"--{Boundary}\r\n");
        WriteAscii(body, $"Content-Disposition: form-data; name=\"{fieldName}\"; filename=\"synthetic.xml\"\r\n");
        WriteAscii(body, "Content-Type: application/octet-stream\r\n");
        if (sectionHeaders is not null)
        {
            foreach (var header in sectionHeaders)
            {
                WriteAscii(body, $"{header}\r\n");
            }
        }

        WriteAscii(body, "\r\n");
        body.Write(xml);
        if (additionalSection is not null)
        {
            WriteAscii(body, $"\r\n{additionalSection}");
        }

        if (includeClosingBoundary)
        {
            WriteAscii(body, $"\r\n--{Boundary}--\r\n");
        }

        if (epilogue is not null)
        {
            body.Write(epilogue);
        }

        return body.ToArray();
    }

    private static void WriteAscii(Stream stream, string value) =>
        stream.Write(Encoding.ASCII.GetBytes(value));

    private FiscalDocumentsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new FiscalDocumentsDbContext(options);
    }

    private async Task StartBrokerAsync()
    {
        if (!brokerStarted)
        {
            await broker.StartAsync();
            brokerStarted = true;
        }
    }

    private RabbitMqOptions CreateRabbitMqOptions(RabbitMqContainer? targetBroker = null)
    {
        var selectedBroker = targetBroker ?? broker;
        return new RabbitMqOptions
        {
            Host = selectedBroker.Hostname,
            Port = selectedBroker.GetMappedPublicPort(5672),
            VirtualHost = "fiscal_test",
            UserName = "fiscal_test",
            Password = brokerPassword,
            Exchange = "fiscal.test." + Guid.NewGuid().ToString("N"),
            Queue = "fiscal.test." + Guid.NewGuid().ToString("N"),
            RoutingKey = "fiscal_document_ingested",
            RejectedExchange = "fiscal.test.dead." + Guid.NewGuid().ToString("N"),
            RejectedQueue = "fiscal.test.rejected." + Guid.NewGuid().ToString("N"),
            RejectedRoutingKey = "fiscal_document_ingested.rejected",
            Timeout = TimeSpan.FromSeconds(2)
        };
    }

    private IHost CreateWorkerHost(RabbitMqOptions rabbitOptions)
    {
        var dispatcher = new OutboxDispatcherOptions
        {
            Enabled = true,
            PollInterval = TimeSpan.FromMilliseconds(25),
            BatchSize = 10,
            LeaseDuration = TimeSpan.FromSeconds(20),
            InitialRetryDelay = TimeSpan.FromMilliseconds(50),
            MaximumRetryDelay = TimeSpan.FromMilliseconds(150),
            RetryJitterRatio = 0,
            FinalizationTimeout = TimeSpan.FromSeconds(1),
            LeaseSafetyMargin = TimeSpan.FromSeconds(1),
            ShutdownTimeout = TimeSpan.FromSeconds(10)
        };
        var consumer = new FiscalDocumentConsumerOptions
        {
            Enabled = true,
            MaximumMessageBytes = 64 * 1024,
            InitialRetryDelay = TimeSpan.FromMilliseconds(25),
            MaximumRetryDelay = TimeSpan.FromMilliseconds(100),
            InitialReconnectDelay = TimeSpan.FromMilliseconds(25),
            MaximumReconnectDelay = TimeSpan.FromMilliseconds(100),
            RetryJitterRatio = 0,
            ShutdownTimeout = TimeSpan.FromSeconds(10)
        };
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:FiscalDocuments"] = connectionString,
            ["RabbitMq:Host"] = rabbitOptions.Host,
            ["RabbitMq:Port"] = rabbitOptions.Port.ToString(CultureInfo.InvariantCulture),
            ["RabbitMq:VirtualHost"] = rabbitOptions.VirtualHost,
            ["RabbitMq:UserName"] = rabbitOptions.UserName,
            ["RabbitMq:Password"] = rabbitOptions.Password,
            ["RabbitMq:Exchange"] = rabbitOptions.Exchange,
            ["RabbitMq:Queue"] = rabbitOptions.Queue,
            ["RabbitMq:RoutingKey"] = rabbitOptions.RoutingKey,
            ["RabbitMq:RejectedExchange"] = rabbitOptions.RejectedExchange,
            ["RabbitMq:RejectedQueue"] = rabbitOptions.RejectedQueue,
            ["RabbitMq:RejectedRoutingKey"] = rabbitOptions.RejectedRoutingKey,
            ["RabbitMq:Timeout"] = rabbitOptions.Timeout.ToString("c", CultureInfo.InvariantCulture),
            ["OutboxDispatcher:Enabled"] = dispatcher.Enabled.ToString(),
            ["OutboxDispatcher:PollInterval"] = dispatcher.PollInterval.ToString("c", CultureInfo.InvariantCulture),
            ["OutboxDispatcher:BatchSize"] = dispatcher.BatchSize.ToString(CultureInfo.InvariantCulture),
            ["OutboxDispatcher:LeaseDuration"] = dispatcher.LeaseDuration.ToString("c", CultureInfo.InvariantCulture),
            ["OutboxDispatcher:InitialRetryDelay"] =
                dispatcher.InitialRetryDelay.ToString("c", CultureInfo.InvariantCulture),
            ["OutboxDispatcher:MaximumRetryDelay"] =
                dispatcher.MaximumRetryDelay.ToString("c", CultureInfo.InvariantCulture),
            ["OutboxDispatcher:RetryJitterRatio"] =
                dispatcher.RetryJitterRatio.ToString(CultureInfo.InvariantCulture),
            ["OutboxDispatcher:FinalizationTimeout"] =
                dispatcher.FinalizationTimeout.ToString("c", CultureInfo.InvariantCulture),
            ["OutboxDispatcher:LeaseSafetyMargin"] =
                dispatcher.LeaseSafetyMargin.ToString("c", CultureInfo.InvariantCulture),
            ["OutboxDispatcher:ShutdownTimeout"] =
                dispatcher.ShutdownTimeout.ToString("c", CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:Enabled"] = consumer.Enabled.ToString(),
            ["FiscalDocumentConsumer:MaximumMessageBytes"] =
                consumer.MaximumMessageBytes.ToString(CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:InitialRetryDelay"] =
                consumer.InitialRetryDelay.ToString("c", CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:MaximumRetryDelay"] =
                consumer.MaximumRetryDelay.ToString("c", CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:InitialReconnectDelay"] =
                consumer.InitialReconnectDelay.ToString("c", CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:MaximumReconnectDelay"] =
                consumer.MaximumReconnectDelay.ToString("c", CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:RetryJitterRatio"] =
                consumer.RetryJitterRatio.ToString(CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:ShutdownTimeout"] =
                consumer.ShutdownTimeout.ToString("c", CultureInfo.InvariantCulture)
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.AddFiscalDocumentsWorker(configuration))
            .Build();
    }

    private static async Task StopWorkerHostAsync(IHost host)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await host.StopAsync(timeout.Token);
        host.Dispose();
    }

    private static string NewApiKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static PostgreSqlContainer CreatePostgreSqlContainer() =>
        new PostgreSqlBuilder("postgres:17.12-bookworm")
            .WithDatabase("fiscal_kestrel_test")
            .WithUsername("fiscal_kestrel_test")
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
            .WithLabel("fiscaldocuments.phase6f", "true")
            .Build();

    private RabbitMqContainer CreateRabbitMqContainer() =>
        new RabbitMqBuilder("rabbitmq:4.4.2-management-alpine")
            .WithUsername("fiscal_test")
            .WithPassword(brokerPassword)
            .WithEnvironment("RABBITMQ_DEFAULT_VHOST", "fiscal_test")
            .WithPortBinding(5672, true)
            .WithCreateParameterModifier(parameters =>
            {
                var bindings = parameters.HostConfig?.PortBindings
                    ?? throw new InvalidOperationException("The RabbitMQ port binding is missing.");
                foreach (var binding in bindings.Values.SelectMany(value => value))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            .WithLabel("fiscaldocuments.phase6f", "true")
            .Build();

    private sealed record FiscalSample(
        string Folder,
        string File,
        FiscalDocumentType Type,
        string? StateCode,
        decimal TotalAmount,
        DateTimeOffset IssuedAt);

    private sealed class UnbufferedContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(body, 0, body.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class KestrelApiProcess : IAsyncDisposable
    {
        private readonly Process process;
        private readonly ConcurrentQueue<string> output = new();
        private readonly TaskCompletionSource<Uri> addressSource =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task standardOutputPump;
        private readonly Task standardErrorPump;

        private KestrelApiProcess(Process process)
        {
            this.process = process;
            standardOutputPump = PumpOutputAsync(process.StandardOutput);
            standardErrorPump = PumpOutputAsync(process.StandardError);
        }

        public Uri Address { get; private set; } = null!;

        public string CapturedOutput => string.Join(Environment.NewLine, output);

        public static async Task<KestrelApiProcess> StartAsync(
            string connectionString,
            string operationalKey,
            string administrativeKey,
            string environment = "Development")
        {
            var assemblyPath = typeof(Program).Assembly.Location;
            var workingDirectory = Path.GetDirectoryName(assemblyPath)
                ?? throw new InvalidOperationException("The API assembly directory is unavailable.");
            var startInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(assemblyPath);
            startInfo.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
            startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
            startInfo.Environment["ConnectionStrings__FiscalDocuments"] = connectionString;
            startInfo.Environment["ApiKeyAuthentication__OperationalKey"] = operationalKey;
            startInfo.Environment["ApiKeyAuthentication__AdministrativeKey"] = administrativeKey;
            startInfo.Environment["Logging__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics"] = "Warning";

            var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("The Kestrel API process could not be started.");
            var host = new KestrelApiProcess(process);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                host.Address = await host.addressSource.Task.WaitAsync(timeout.Token);
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(standardOutputPump, standardErrorPump);
            process.Dispose();
        }

        private async Task PumpOutputAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                output.Enqueue(line);
                const string listeningMarker = "Now listening on: ";
                var markerIndex = line.IndexOf(listeningMarker, StringComparison.Ordinal);
                if (markerIndex >= 0
                    && Uri.TryCreate(line[(markerIndex + listeningMarker.Length)..], UriKind.Absolute, out var address))
                {
                    addressSource.TrySetResult(address);
                }
            }

            if (!addressSource.Task.IsCompleted && process.HasExited)
            {
                addressSource.TrySetException(
                    new InvalidOperationException($"Kestrel exited during startup with code {process.ExitCode}."));
            }
        }
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDocuments.Api.Security;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace FiscalDocuments.IntegrationTests.Api;

[TestFixture]
[Category("PostgreSql")]
[NonParallelizable]
public sealed class FiscalDocumentAdministrativeHttpTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private PostgreSqlContainer database = null!;
    private FiscalDocumentsApiFactory factory = null!;
    private HttpClient client = null!;
    private string connectionString = null!;

    [OneTimeSetUp]
    public async Task StartApiWithPostgreSql()
    {
        database = new PostgreSqlBuilder("postgres:17.12-bookworm")
            .WithDatabase("fiscal_admin_http_test")
            .WithUsername("fiscal_admin_http_test")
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
            .WithLabel("fiscaldocuments.phase6d", "true")
            .Build();

        try
        {
            await database.StartAsync();
            connectionString = database.GetConnectionString();
            await using (var context = CreateContext())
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

    [Test]
    public async Task AdministrativeFlow_UpdatesWithAuditAndEtagThenDeletesWithoutRecreatingData()
    {
        var (id, xml, details, originalEtag) = await CreateDocumentAsync();
        await SeedSummaryAndInboxAsync(id);
        string originalIdentity;
        int originalType;
        long originalCreatedAt;
        long originalIssuedAt;
        short originalIssuedAtOffset;
        decimal? originalTotalAmount;
        string? originalStateCode;
        await using (var initial = CreateContext())
        {
            var original = await initial.FiscalDocuments.SingleAsync(x => x.Id == id);
            originalIdentity = original.FiscalIdentity;
            originalType = original.DocumentType;
            originalCreatedAt = original.CreatedAtUtcTicks;
            originalIssuedAt = original.IssuedAtUtcTicks;
            originalIssuedAtOffset = original.IssuedAtOffsetMinutes;
            originalTotalAmount = original.TotalAmount;
            originalStateCode = original.StateCode;
        }

        var updateBody = ReadUpdateBody(details) with
        {
            IssuerTaxId = "0000A000000000",
            IssuedAt = details.GetProperty("issuedAt").GetDateTimeOffset().AddDays(1).ToString("O"),
            RecipientTaxId = "00000000000098",
            StateCode = "RJ",
            TotalAmount = 999.99m,
            Description = "Synthetic administrative correction",
            Reason = "Synthetic support ticket 123"
        };

        using var update = await SendUpdateAsync(
            id,
            originalEtag,
            updateBody,
            headers: new Dictionary<string, string> { ["X-Actor"] = "forged-client-identity" });
        using var updateJson = await ReadJsonAsync(update);

        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertNoStore(update);
        AssertStrongEntityTag(update);
        Assert.That(updateJson.RootElement.GetProperty("description").GetString(),
            Is.EqualTo(updateBody.Description));
        Assert.That(updateJson.RootElement.GetProperty("issuerTaxId").GetString(), Is.EqualTo("0000A000000000"));
        Assert.That(updateJson.RootElement.GetProperty("stateCode").GetString(), Is.EqualTo("RJ"));
        Assert.That(updateJson.RootElement.GetProperty("totalAmount").GetDecimal(), Is.EqualTo(999.99m));
        Assert.That(updateJson.RootElement.GetProperty("recipientTaxId").GetString(), Is.EqualTo("00000000000098"));
        Assert.That(updateJson.RootElement.GetProperty("updatedAt").ValueKind, Is.EqualTo(JsonValueKind.String));
        Assert.That(updateJson.RootElement.TryGetProperty("reason", out _), Is.False);
        Assert.That(updateJson.RootElement.TryGetProperty("version", out _), Is.False);
        Assert.That(updateJson.RootElement.TryGetProperty("contentHash", out _), Is.False);
        Assert.That(updateJson.RootElement.GetRawText(), Does.Not.Contain("<NFe"));

        var updatedEtag = update.Headers.ETag?.ToString()
            ?? throw new AssertionException("Successful PUT did not return an ETag.");
        using var getUpdated = await GetAsync(id);
        using var updatedDetails = await ReadJsonAsync(getUpdated);
        Assert.That(getUpdated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(getUpdated.Headers.ETag?.ToString(), Is.EqualTo(updatedEtag));
        Assert.That(updatedDetails.RootElement.GetProperty("description").GetString(),
            Is.EqualTo(updateBody.Description));
        AssertNoStore(getUpdated);

        using var staleUpdate = await SendUpdateAsync(
            id,
            originalEtag,
            updateBody with { Description = "Synthetic stale overwrite attempt" });
        using var staleDelete = await SendDeleteAsync(id, originalEtag);
        Assert.That(staleUpdate.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
        Assert.That(staleDelete.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));

        await using (var context = CreateContext())
        {
            var document = await context.FiscalDocuments.SingleAsync(x => x.Id == id);
            var content = await context.FiscalDocumentContents.SingleAsync(x => x.DocumentId == id);
            var summary = await context.FiscalDocumentSummaries.SingleAsync(x => x.DocumentId == id);
            var audit = await context.AdministrativeAudits.SingleAsync(x => x.DocumentId == id);

            Assert.That(content.OriginalContent, Is.EqualTo(xml));
            Assert.That(document.ContentHash, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(xml))));
            Assert.That(document.FiscalIdentity, Is.EqualTo(originalIdentity));
            Assert.That(document.DocumentType, Is.EqualTo(originalType));
            Assert.That(document.CreatedAtUtcTicks, Is.EqualTo(originalCreatedAt));
            Assert.That(document.IssuedAtUtcTicks, Is.Not.EqualTo(originalIssuedAt));
            Assert.That(document.IssuedAtOffsetMinutes, Is.EqualTo(originalIssuedAtOffset));
            Assert.That(document.Description, Is.EqualTo(updateBody.Description));
            Assert.That(document.StateCode, Is.EqualTo("RJ"));
            Assert.That(document.TotalAmount, Is.EqualTo(999.99m));
            Assert.That(summary.DocumentType, Is.EqualTo(originalType));
            Assert.That(summary.IssuedAtUtcTicks, Is.EqualTo(originalIssuedAt));
            Assert.That(summary.IssuedAtOffsetMinutes, Is.EqualTo(originalIssuedAtOffset));
            Assert.That(summary.TotalAmount, Is.EqualTo(originalTotalAmount));
            Assert.That(summary.StateCode, Is.EqualTo(originalStateCode));
            Assert.That(await context.OutboxMessages.CountAsync(x => x.DocumentId == id), Is.EqualTo(1));
            Assert.That(audit.ChangedBy, Is.EqualTo("fiscal-documents:administrative"));
            Assert.That(audit.Reason, Is.EqualTo(updateBody.Reason));
            Assert.That(await context.AdministrativeAudits.CountAsync(), Is.EqualTo(1));
        }

        using var delete = await SendDeleteAsync(id, updatedEtag);
        Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        AssertNoStore(delete);
        Assert.That(await delete.Content.ReadAsByteArrayAsync(), Is.Empty);

        using var deletedGet = await GetAsync(id);
        using var deletedProblem = await ReadJsonAsync(deletedGet);
        Assert.That(deletedGet.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(deletedProblem.RootElement.GetProperty("code").GetString(), Is.EqualTo("document_not_found"));

        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocuments.AnyAsync(x => x.Id == id), Is.False);
        Assert.That(await verify.FiscalDocumentContents.AnyAsync(x => x.DocumentId == id), Is.False);
        Assert.That(await verify.FiscalDocumentSummaries.AnyAsync(x => x.DocumentId == id), Is.False);
        Assert.That(await verify.FiscalDocumentInbox.CountAsync(x => x.DocumentId == id), Is.EqualTo(1));
        Assert.That(await verify.OutboxMessages.AnyAsync(x => x.DocumentId == id), Is.False);
        Assert.That(await verify.AdministrativeAudits.CountAsync(x => x.DocumentId == id), Is.EqualTo(1));

        var logs = string.Join(Environment.NewLine, factory.LogMessages);
        Assert.That(logs, Does.Not.Contain(updateBody.Reason));
        Assert.That(logs, Does.Not.Contain(ApiKeyAuthenticationTests.AdministrativeKey));
        Assert.That(logs, Does.Not.Contain(Encoding.UTF8.GetString(xml)));
    }

    [Test]
    public async Task PutAndDelete_RequireAdministrativePolicyAndAuthenticatedServerActor()
    {
        var (id, _, details, etag) = await CreateDocumentAsync();
        var body = ReadUpdateBody(details) with { Description = "Synthetic role check" };

        using var unauthenticatedPut = await SendUpdateAsync(id, etag, body, apiKey: null);
        using var invalidCredentialPut = await SendUpdateAsync(id, etag, body, apiKey: "invalid-synthetic-key");
        using var operationalPut = await SendUpdateAsync(
            id,
            etag,
            body,
            apiKey: ApiKeyAuthenticationTests.OperationalKey);
        using var unauthenticatedDelete = await SendDeleteAsync(id, etag, apiKey: null);
        using var operationalDelete = await SendDeleteAsync(
            id,
            etag,
            apiKey: ApiKeyAuthenticationTests.OperationalKey);

        Assert.That(unauthenticatedPut.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(invalidCredentialPut.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(operationalPut.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(unauthenticatedDelete.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(operationalDelete.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        await using var context = CreateContext();
        Assert.That(await context.AdministrativeAudits.CountAsync(), Is.Zero);
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Put_RequiresCompleteStrictJsonAndAllowsExplicitNullForOptionalFields()
    {
        var (id, _, details, etag) = await CreateDocumentAsync();
        var originalBody = ReadUpdateBody(details);
        var validJson = JsonSerializer.Serialize(originalBody, WebJson);
        var missingFieldJson = validJson.Replace(
            ",\"reason\":\"Synthetic administrative correction\"",
            string.Empty,
            StringComparison.Ordinal);
        var unknownFieldJson = validJson[..^1] + ",\"actorId\":\"forged-client-identity\"}";
        using var missing = await SendUpdateJsonAsync(id, etag, missingFieldJson);
        using var unknown = await SendUpdateJsonAsync(id, etag, unknownFieldJson);
        using var nullIssuedAt = await SendUpdateJsonAsync(
            id,
            etag,
            validJson.Replace($"\"issuedAt\":\"{originalBody.IssuedAt}\"", "\"issuedAt\":null", StringComparison.Ordinal));
        using var malformedId = await SendRawUpdateAsync("not-a-uuid", etag, validJson);
        using var unsupportedMediaTypeRequest = CreateUpdateRequest(id, etag, originalBody);
        unsupportedMediaTypeRequest.Content!.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        using var unsupportedMediaType = await client.SendAsync(unsupportedMediaTypeRequest);

        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(nullIssuedAt.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(malformedId.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(unsupportedMediaType.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
        AssertNoStore(missing);
        AssertNoStore(unknown);
        AssertNoStore(unsupportedMediaType);
        Assert.That(await unknown.Content.ReadAsStringAsync(), Does.Not.Contain("forged-client-identity"));

        using var explicitNulls = await SendUpdateAsync(
            id,
            etag,
            originalBody with
            {
                RecipientTaxId = null,
                StateCode = null,
                TotalAmount = null,
                Description = null,
                Reason = "Synthetic removal of optional values"
            });
        using var responseBody = await ReadJsonAsync(explicitNulls);
        Assert.That(explicitNulls.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(responseBody.RootElement.GetProperty("recipientTaxId").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(responseBody.RootElement.GetProperty("stateCode").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(responseBody.RootElement.GetProperty("totalAmount").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(responseBody.RootElement.GetProperty("description").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task PutWithNoEffectiveChange_PreservesVersionAndDoesNotCreateAudit()
    {
        var (id, _, details, etag) = await CreateDocumentAsync();
        var body = ReadUpdateBody(details) with { Reason = "Synthetic no-op update" };

        using var response = await SendUpdateAsync(id, etag, body);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Headers.ETag?.ToString(), Is.EqualTo(etag));
        await using var context = CreateContext();
        Assert.That(await context.AdministrativeAudits.CountAsync(), Is.Zero);
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
        Assert.That((await context.FiscalDocuments.SingleAsync()).UpdatedAtUtcTicks, Is.Null);
    }

    [Test]
    public async Task IfMatch_EnforcesRequiredSingleStrongBoundedTagAndPreconditionStatuses()
    {
        var (id, _, details, etag) = await CreateDocumentAsync();
        var body = ReadUpdateBody(details);

        using var missing = await SendUpdateAsync(id, null, body);
        using var empty = await SendUpdateAsync(id, string.Empty, body);
        using var weak = await SendUpdateAsync(id, $"W/{etag}", body);
        using var stale = await SendUpdateAsync(
            id,
            "\"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa\"",
            body);
        using var invalidId = await SendUpdateAsync(Guid.Empty, null, body);

        Assert.That(missing.StatusCode, Is.EqualTo((HttpStatusCode)428));
        Assert.That(empty.StatusCode, Is.EqualTo((HttpStatusCode)428));
        Assert.That(weak.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
        Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
        Assert.That(invalidId.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        AssertNoStore(missing);

        var invalidValues = new[]
        {
            "not-an-entity-tag",
            "\"\"",
            "*",
            $"{etag}, {etag}",
            new string('x', 129)
        };
        foreach (var invalidValue in invalidValues)
        {
            using var invalid = await SendUpdateAsync(id, invalidValue, body);
            Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), invalidValue);
        }

        using var duplicate = await SendUpdateWithIfMatchValuesAsync(id, [etag, etag], body);
        Assert.That(duplicate.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        await using var context = CreateContext();
        Assert.That(await context.AdministrativeAudits.CountAsync(), Is.Zero);
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Delete_RequiresIfMatchAndReturnsNotFoundForMissingOrRepeatedDeletion()
    {
        var (id, _, _, etag) = await CreateDocumentAsync();
        using var missing = await SendDeleteAsync(id, null);
        using var stale = await SendDeleteAsync(id, "\"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa\"");
        using var malformedId = await SendRawDeleteAsync("not-a-uuid", etag);

        Assert.That(missing.StatusCode, Is.EqualTo((HttpStatusCode)428));
        Assert.That(stale.StatusCode, Is.EqualTo(HttpStatusCode.PreconditionFailed));
        Assert.That(malformedId.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        using var deleted = await SendDeleteAsync(id, etag);
        using var repeated = await SendDeleteAsync(id, etag);
        using var missingDocument = await SendDeleteAsync(
            Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"),
            etag);

        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(repeated.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(missingDocument.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task PutAndDelete_ConcurrentRequestsUsingSameEtagCannotOverwriteEachOther()
    {
        var (id, _, details, etag) = await CreateDocumentAsync();
        var originalBody = ReadUpdateBody(details);
        using var firstRequest = CreateUpdateRequest(
            id,
            etag,
            originalBody with { Description = "Synthetic concurrent update A" });
        using var secondRequest = CreateUpdateRequest(
            id,
            etag,
            originalBody with { Description = "Synthetic concurrent update B" });

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTask = SendAfterGateAsync(firstRequest, gate.Task);
        var secondTask = SendAfterGateAsync(secondRequest, gate.Task);
        gate.SetResult();
        var responses = await Task.WhenAll(firstTask, secondTask);
        try
        {
            Assert.That(responses.Select(response => response.StatusCode),
                Is.EquivalentTo([HttpStatusCode.OK, HttpStatusCode.PreconditionFailed]));
            await using var context = CreateContext();
            Assert.That(await context.AdministrativeAudits.CountAsync(), Is.EqualTo(1));
            Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }

        var (secondId, _, secondDetails, secondEtag) = await CreateDocumentAsync("cte", "cte.xml");
        var secondBody = ReadUpdateBody(secondDetails) with { Description = "Synthetic update/delete race" };
        using var updateRequest = CreateUpdateRequest(secondId, secondEtag, secondBody);
        using var deleteRequest = CreateDeleteRequest(secondId, secondEtag);
        var raceGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updateTask = SendAfterGateAsync(updateRequest, raceGate.Task);
        var deleteTask = SendAfterGateAsync(deleteRequest, raceGate.Task);
        raceGate.SetResult();
        var raceResponses = await Task.WhenAll(updateTask, deleteTask);
        try
        {
            var statuses = raceResponses.Select(response => response.StatusCode).ToArray();
            Assert.That(
                (statuses.Contains(HttpStatusCode.OK) && statuses.Contains(HttpStatusCode.PreconditionFailed))
                || (statuses.Contains(HttpStatusCode.NoContent) && statuses.Contains(HttpStatusCode.NotFound)),
                Is.True);

            await using var verifyRace = CreateContext();
            if (statuses.Contains(HttpStatusCode.OK))
            {
                var persisted = await verifyRace.FiscalDocuments.SingleAsync(x => x.Id == secondId);
                Assert.That(persisted.Version.ToString("D"), Is.Not.EqualTo(secondEtag.Trim('"')));
                Assert.That(await verifyRace.AdministrativeAudits.CountAsync(x => x.DocumentId == secondId), Is.EqualTo(1));
                Assert.That(await verifyRace.OutboxMessages.CountAsync(x => x.DocumentId == secondId), Is.EqualTo(1));
            }
            else
            {
                Assert.That(await verifyRace.FiscalDocuments.AnyAsync(x => x.Id == secondId), Is.False);
                Assert.That(await verifyRace.OutboxMessages.AnyAsync(x => x.DocumentId == secondId), Is.False);
                Assert.That(await verifyRace.AdministrativeAudits.CountAsync(x => x.DocumentId == secondId), Is.Zero);
            }
        }
        finally
        {
            foreach (var response in raceResponses)
            {
                response.Dispose();
            }
        }
    }

    [Test]
    public async Task TimestampNotIncreasing_ReturnsSanitized500WithoutChangingDocumentOrAudit()
    {
        var fixedNow = new DateTimeOffset(2025, 1, 4, 0, 0, 0, TimeSpan.Zero);
        using var fixedFactory = new FiscalDocumentsApiFactory(connectionString, timeProvider: new FixedTimeProvider(fixedNow));
        using var fixedClient = fixedFactory.CreateClient();
        var xml = await ReadSampleAsync("nfe", "nfe.xml");
        using var created = await SendUploadAsync(fixedClient, xml);
        using var createdJson = await ReadJsonAsync(created);
        var id = createdJson.RootElement.GetProperty("id").GetGuid();
        using var detailsResponse = await SendGetAsync(fixedClient, id);
        using var details = await ReadJsonAsync(detailsResponse);
        var etag = detailsResponse.Headers.ETag?.ToString()
            ?? throw new AssertionException("The detail response did not contain an ETag.");
        var updateBody = ReadUpdateBody(details.RootElement) with
        {
            Description = "Synthetic timestamp failure",
            Reason = "Synthetic timestamp test"
        };

        using var update = await SendUpdateAsync(fixedClient, id, etag, updateBody);
        using var problem = await ReadJsonAsync(update);
        var body = problem.RootElement.GetRawText();

        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        Assert.That(problem.RootElement.GetProperty("code").GetString(), Is.EqualTo("internal_error"));
        Assert.That(problem.RootElement.GetProperty("detail").GetString(), Is.EqualTo("An unexpected error occurred."));
        Assert.That(body, Does.Not.Contain("timestamp"));
        Assert.That(body, Does.Not.Contain(updateBody.Reason));
        AssertNoStore(update);
        Assert.That(update.Headers.RetryAfter, Is.Null);

        await using var context = CreateContext();
        var document = await context.FiscalDocuments.SingleAsync(x => x.Id == id);
        Assert.That(document.Description, Is.Not.EqualTo(updateBody.Description));
        Assert.That(document.Version.ToString("D"), Is.EqualTo(etag.Trim('"')));
        Assert.That(document.UpdatedAtUtcTicks, Is.Null);
        Assert.That(await context.AdministrativeAudits.CountAsync(), Is.Zero);
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
    }

    private async Task<(Guid Id, byte[] Xml, JsonElement Details, string Etag)> CreateDocumentAsync(
        string folder = "nfe",
        string filename = "nfe.xml")
    {
        var xml = await ReadSampleAsync(folder, filename);
        using var created = await SendUploadAsync(client, xml);
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        using var createdBody = await ReadJsonAsync(created);
        var id = createdBody.RootElement.GetProperty("id").GetGuid();
        var location = created.Headers.Location?.OriginalString
            ?? throw new AssertionException("Ingestion did not return a Location.");
        Assert.That(location, Is.EqualTo($"/api/v1/fiscal-documents/{id:D}"));
        using var detailsResponse = await SendGetAsync(client, location);
        using var details = await ReadJsonAsync(detailsResponse);
        Assert.That(detailsResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        AssertStrongEntityTag(detailsResponse);
        return (
            id,
            xml,
            details.RootElement.Clone(),
            detailsResponse.Headers.ETag?.ToString()
                ?? throw new AssertionException("The detail response did not contain an ETag."));
    }

    private async Task SeedSummaryAndInboxAsync(Guid documentId)
    {
        await using var context = CreateContext();
        var document = await context.FiscalDocuments.SingleAsync(x => x.Id == documentId);
        var outbox = await context.OutboxMessages.SingleAsync(x => x.DocumentId == documentId);
        context.FiscalDocumentSummaries.Add(new FiscalDocumentSummaryRecord
        {
            DocumentId = documentId,
            DocumentType = document.DocumentType,
            IssuedAtUtcTicks = document.IssuedAtUtcTicks,
            IssuedAtOffsetMinutes = document.IssuedAtOffsetMinutes,
            TotalAmount = document.TotalAmount ?? 0m,
            StateCode = document.StateCode
        });
        context.FiscalDocumentInbox.Add(new FiscalDocumentInboxRecord
        {
            EventId = Guid.NewGuid(),
            DocumentId = documentId,
            EventType = outbox.EventType,
            DocumentType = document.DocumentType,
            EventVersion = outbox.EventVersion,
            OccurredAtUtcTicks = outbox.OccurredAtUtcTicks,
            PayloadFingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(outbox.Payload)),
            ProcessedAtUtcTicks = DateTimeOffset.UtcNow.UtcTicks,
            Outcome = 1
        });
        await context.SaveChangesAsync();
    }

    private async Task<HttpResponseMessage> SendUpdateAsync(
        Guid id,
        string? ifMatch,
        UpdateBody body,
        string? apiKey = ApiKeyAuthenticationTests.AdministrativeKey,
        IReadOnlyDictionary<string, string>? headers = null) =>
        await client.SendAsync(CreateUpdateRequest(id, ifMatch, body, apiKey, headers));

    private async Task<HttpResponseMessage> SendUpdateJsonAsync(Guid id, string? ifMatch, string json) =>
        await client.SendAsync(CreateUpdateRequest(id, ifMatch, json));

    private async Task<HttpResponseMessage> SendRawUpdateAsync(string id, string? ifMatch, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/fiscal-documents/{id}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        AddHeaders(request, ApiKeyAuthenticationTests.AdministrativeKey, ifMatch, null);
        return await client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendUpdateWithIfMatchValuesAsync(
        Guid id,
        IEnumerable<string> values,
        UpdateBody body)
    {
        var request = CreateUpdateRequest(id, null, body);
        request.Headers.TryAddWithoutValidation("If-Match", values);
        return await client.SendAsync(request);
    }

    private static HttpRequestMessage CreateUpdateRequest(
        Guid id,
        string? ifMatch,
        UpdateBody body,
        string? apiKey = ApiKeyAuthenticationTests.AdministrativeKey,
        IReadOnlyDictionary<string, string>? headers = null) =>
        CreateUpdateRequest(id, ifMatch, JsonSerializer.Serialize(body, WebJson), apiKey, headers);

    private static HttpRequestMessage CreateUpdateRequest(Guid id, string? ifMatch, string json) =>
        CreateUpdateRequest(id, ifMatch, json, ApiKeyAuthenticationTests.AdministrativeKey, null);

    private static HttpRequestMessage CreateUpdateRequest(
        Guid id,
        string? ifMatch,
        string json,
        string? apiKey,
        IReadOnlyDictionary<string, string>? headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/fiscal-documents/{id:D}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        AddHeaders(request, apiKey, ifMatch, headers);
        return request;
    }

    private async Task<HttpResponseMessage> SendDeleteAsync(
        Guid id,
        string? ifMatch,
        string? apiKey = ApiKeyAuthenticationTests.AdministrativeKey) =>
        await client.SendAsync(CreateDeleteRequest(id, ifMatch, apiKey));

    private async Task<HttpResponseMessage> SendRawDeleteAsync(string id, string? ifMatch) =>
        await client.SendAsync(CreateRawDeleteRequest(id, ifMatch));

    private static HttpRequestMessage CreateRawDeleteRequest(string id, string? ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/fiscal-documents/{id}");
        AddHeaders(request, ApiKeyAuthenticationTests.AdministrativeKey, ifMatch, null);
        return request;
    }

    private static HttpRequestMessage CreateDeleteRequest(
        Guid id,
        string? ifMatch,
        string? apiKey = ApiKeyAuthenticationTests.AdministrativeKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/fiscal-documents/{id:D}");
        AddHeaders(request, apiKey, ifMatch, null);
        return request;
    }

    private static void AddHeaders(
        HttpRequestMessage request,
        string? apiKey,
        string? ifMatch,
        IReadOnlyDictionary<string, string>? headers)
    {
        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationDefaults.HeaderName, apiKey);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (headers is not null)
        {
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Guid id) =>
        await SendGetAsync(client, id);

    private static Task<HttpResponseMessage> SendGetAsync(HttpClient httpClient, Guid id)
        => SendGetAsync(httpClient, $"/api/v1/fiscal-documents/{id:D}");

    private static Task<HttpResponseMessage> SendGetAsync(HttpClient httpClient, string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation(
            ApiKeyAuthenticationDefaults.HeaderName,
            ApiKeyAuthenticationTests.OperationalKey);
        return httpClient.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendUploadAsync(HttpClient httpClient, byte[] xml)
    {
        var multipart = new MultipartFormDataContent();
        var file = new ByteArrayContent(xml);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(file, "file", "synthetic.xml");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/fiscal-documents")
        {
            Content = multipart
        };
        request.Headers.TryAddWithoutValidation(
            ApiKeyAuthenticationDefaults.HeaderName,
            ApiKeyAuthenticationTests.AdministrativeKey);
        return await httpClient.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendUpdateAsync(
        HttpClient httpClient,
        Guid id,
        string etag,
        UpdateBody body)
    {
        using var request = CreateUpdateRequest(id, etag, body);
        return await httpClient.SendAsync(request);
    }

    private async Task<HttpResponseMessage> SendAfterGateAsync(
        HttpRequestMessage request,
        Task gate)
    {
        await gate;
        return await client.SendAsync(request);
    }

    private static UpdateBody ReadUpdateBody(JsonElement details) =>
        new(
            details.GetProperty("issuerTaxId").GetString(),
            details.GetProperty("issuedAt").GetString(),
            details.GetProperty("recipientTaxId").GetString(),
            details.GetProperty("stateCode").GetString(),
            details.GetProperty("totalAmount").ValueKind == JsonValueKind.Null
                ? null
                : details.GetProperty("totalAmount").GetDecimal(),
            details.GetProperty("description").GetString(),
            "Synthetic administrative correction");

    private async Task<byte[]> ReadSampleAsync(string folder, string filename) =>
        await File.ReadAllBytesAsync(Path.Combine(
            TestContext.CurrentContext.TestDirectory,
            "samples",
            "xml",
            folder,
            filename));

    private FiscalDocumentsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new FiscalDocumentsDbContext(options);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());

    private static void AssertStrongEntityTag(HttpResponseMessage response)
    {
        var entityTag = response.Headers.ETag;
        Assert.That(entityTag, Is.Not.Null);
        Assert.That(entityTag!.IsWeak, Is.False);
        Assert.That(Guid.TryParseExact(entityTag.Tag.Trim('"'), "D", out var version), Is.True);
        Assert.That(version, Is.Not.EqualTo(Guid.Empty));
        Assert.That(entityTag.Tag, Is.EqualTo($"\"{version:D}\""));
    }

    private static void AssertNoStore(HttpResponseMessage response) =>
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);

    private sealed record UpdateBody(
        string? IssuerTaxId,
        string? IssuedAt,
        string? RecipientTaxId,
        string? StateCode,
        decimal? TotalAmount,
        string? Description,
        string? Reason);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

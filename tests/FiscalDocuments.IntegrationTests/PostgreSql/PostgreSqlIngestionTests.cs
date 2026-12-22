using System.Text;
using System.Text.Json;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [TestCase(FiscalDocumentType.NFe)]
    [TestCase(FiscalDocumentType.CTe)]
    [TestCase(FiscalDocumentType.NFSe)]
    public async Task Ingestion_PersistsExactBytesMinimalEventAndCanonicalIdentity(FiscalDocumentType type)
    {
        var document = Document(11, 11, type, description: "synthetic-private-description");
        var expected = Encoding.UTF8.GetBytes("<synthetic>á</synthetic>\r\n");
        var bytes = expected.ToArray();
        var ingestionEvent = Event(document);
        await using var context = CreateContext();

        var result = await Create(context, document, bytes, ingestionEvent);
        Array.Fill(bytes, (byte)0);
        await using var verify = CreateContext();
        var record = await verify.FiscalDocuments.SingleAsync();
        var content = await verify.FiscalDocumentContents.SingleAsync();
        var message = await verify.OutboxMessages.SingleAsync();
        using var payload = JsonDocument.Parse(message.Payload);
        var store = new FiscalDocumentIngestionStore(verify);
        var byHash = await store.FindByHashAsync(document.ContentHash, CancellationToken.None);
        var byIdentity = await store.FindByIdentityAsync(document.Identity, CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(IngestionWriteStatus.Created));
        Assert.That(result.DocumentId, Is.EqualTo(document.Id));
        Assert.That(content.OriginalContent, Is.EqualTo(expected));
        Assert.That(record.DocumentType, Is.EqualTo((int)type));
        Assert.That(record.FiscalIdentity, Is.EqualTo(document.Identity.CanonicalValue));
        Assert.That(record.Version, Is.Not.EqualTo(Guid.Empty));
        Assert.That(byHash!.Id, Is.EqualTo(document.Id));
        Assert.That(byIdentity!.Id, Is.EqualTo(document.Id));
        Assert.That(message.EventId, Is.EqualTo(ingestionEvent.EventId));
        Assert.That(message.DocumentId, Is.EqualTo(document.Id));
        Assert.That(payload.RootElement.GetProperty("documentId").GetGuid(), Is.EqualTo(document.Id));
        Assert.That(payload.RootElement.GetProperty("eventId").GetGuid(), Is.EqualTo(ingestionEvent.EventId));
        Assert.That(payload.RootElement.GetProperty("documentType").GetInt32(), Is.EqualTo((int)type));
        Assert.That(payload.RootElement.GetProperty("eventVersion").GetInt32(), Is.EqualTo(1));
        Assert.That(payload.RootElement.GetProperty("occurredAt").GetDateTimeOffset().EqualsExact(document.CreatedAt), Is.True);
        Assert.That(payload.RootElement.EnumerateObject().Select(x => x.Name),
            Is.EquivalentTo(new[] { "eventId", "documentId", "documentType", "occurredAt", "eventVersion" }));
        Assert.That(message.Payload, Does.Not.Contain("synthetic-private-description")
            .And.Not.Contain("synthetic-issuer").And.Not.Contain("<synthetic>"));
    }

    [Test]
    public async Task Ingestion_DuplicatesAndConflictsPreserveOriginalAndPrioritizeHash()
    {
        var original = Document(1, 1);
        var other = Document(2, 2);
        var content = new byte[] { 1, 2, 3 };
        await using var context = CreateContext();
        await Create(context, original, content);
        await Create(context, other);

        var same = await Create(context, Document(1, 1), [9]);
        var sameHash = await Create(context, Document(3, 1), [9]);
        var conflict = await Create(context, Document(1, 3), [9]);
        var both = await Create(context, Document(1, 2), [9]);

        Assert.That(same, Is.EqualTo(new IngestionWriteResult(IngestionWriteStatus.AlreadyExists, original.Id)));
        Assert.That(sameHash, Is.EqualTo(new IngestionWriteResult(IngestionWriteStatus.AlreadyExists, original.Id)));
        Assert.That(conflict.Status, Is.EqualTo(IngestionWriteStatus.FiscalIdentityConflict));
        Assert.That(both, Is.EqualTo(new IngestionWriteResult(IngestionWriteStatus.AlreadyExists, other.Id)));
        Assert.That(context.ChangeTracker.Entries(), Is.Empty);
        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocuments.CountAsync(), Is.EqualTo(2));
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.EqualTo(2));
        Assert.That(await verify.OutboxMessages.CountAsync(), Is.EqualTo(2));
        Assert.That((await verify.FiscalDocumentContents.SingleAsync(x => x.DocumentId == original.Id)).OriginalContent,
            Is.EqualTo(content));
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public async Task Ingestion_ConcurrentContextsEnforceUniqueness(bool sameIdentity, bool sameHash)
    {
        var first = Document(1, 1);
        var second = Document(sameIdentity ? 1 : 2, sameHash ? 1 : 2);
        var barrier = new SaveChangesBarrier();
        await using var left = CreateContext(barrier);
        await using var right = CreateContext(barrier);

        var results = await Task.WhenAll(Create(left, first), Create(right, second));
        await using var verify = CreateContext();
        var expectedCount = sameIdentity ? 1 : 2;
        Assert.That(results.Count(x => x.Status == IngestionWriteStatus.Created), Is.EqualTo(expectedCount));
        if (sameIdentity)
        {
            Assert.That(results.Select(x => x.Status), Does.Contain(sameHash
                ? IngestionWriteStatus.AlreadyExists
                : IngestionWriteStatus.FiscalIdentityConflict));
            var rejected = results.Single(x => x.Status != IngestionWriteStatus.Created);
            Assert.That(rejected.DocumentId, Is.EqualTo(sameHash
                ? results.Single(x => x.Status == IngestionWriteStatus.Created).DocumentId
                : null));
        }

        var documentIds = await verify.FiscalDocuments.Select(x => x.Id).ToArrayAsync();
        var contentIds = await verify.FiscalDocumentContents.Select(x => x.DocumentId).ToArrayAsync();
        var eventIds = await verify.OutboxMessages.Select(x => x.DocumentId).ToArrayAsync();
        Assert.That(documentIds, Has.Length.EqualTo(expectedCount));
        Assert.That(results.Where(x => x.Status == IngestionWriteStatus.Created).Select(x => x.DocumentId),
            Is.EquivalentTo(documentIds.Select(x => (Guid?)x)));
        Assert.That(contentIds, Is.EquivalentTo(documentIds));
        Assert.That(eventIds, Is.EquivalentTo(documentIds));
    }

    [Test]
    public async Task Ingestion_FailedContentAndOutboxWritesRollbackAndContextCanBeReused()
    {
        var existing = Document(1, 1);
        var existingEvent = Event(existing);
        await using var context = CreateContext();
        await Create(context, existing, ingestionEvent: existingEvent);

        var contentFailure = Assert.ThrowsAsync<DbUpdateException>(async () => await Create(context, Document(2, 2), []));
        AssertPostgresFailure(contentFailure, PostgresErrorCodes.CheckViolation, "ck_fiscal_document_contents_nonempty");
        Assert.That(context.ChangeTracker.Entries(), Is.Empty);
        var candidate = Document(3, 3);
        var conflictingEvent = Event(candidate) with { EventId = existingEvent.EventId };
        var outboxFailure = Assert.ThrowsAsync<DbUpdateException>(async () =>
            await Create(context, candidate, ingestionEvent: conflictingEvent));
        AssertPostgresFailure(outboxFailure, PostgresErrorCodes.UniqueViolation, "pk_outbox_messages");
        Assert.That(context.ChangeTracker.Entries(), Is.Empty);
        Assert.That((await Create(context, Document(4, 4))).Status, Is.EqualTo(IngestionWriteStatus.Created));

        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocuments.CountAsync(), Is.EqualTo(2));
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.EqualTo(2));
        Assert.That(await verify.OutboxMessages.CountAsync(), Is.EqualTo(2));
        Assert.That(await verify.FiscalDocuments.AnyAsync(x => x.Id == candidate.Id), Is.False);
        Assert.That(await verify.OutboxMessages.AnyAsync(x => x.EventId == existingEvent.EventId), Is.True);
    }

    [Test]
    public async Task Ingestion_FailedDocumentInsertDoesNotLeavePartialWrites()
    {
        var existing = Document(1, 1);
        await using var context = CreateContext();
        await Create(context, existing);
        var candidate = FiscalDocument.Reconstitute(
            existing.Id, Document(2, 2).Identity, ContentHash.Create(2.ToString("x64")),
            FiscalDocumentAdministrativeData.Create("synthetic-new", Created), Created, null);

        var failure = Assert.ThrowsAsync<DbUpdateException>(async () => await Create(context, candidate));
        AssertPostgresFailure(failure, PostgresErrorCodes.UniqueViolation, "pk_fiscal_documents");
        Assert.That(context.ChangeTracker.Entries(), Is.Empty);
        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocuments.CountAsync(), Is.EqualTo(1));
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.EqualTo(1));
        Assert.That(await verify.OutboxMessages.CountAsync(), Is.EqualTo(1));
    }

    private FiscalDocuments.Infrastructure.Persistence.FiscalDocumentsDbContext CreateContext(IInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<FiscalDocuments.Infrastructure.Persistence.FiscalDocumentsDbContext>()
            .UseNpgsql(container.GetConnectionString())
            .AddInterceptors(interceptor)
            .Options;
        return new FiscalDocuments.Infrastructure.Persistence.FiscalDocumentsDbContext(options);
    }

    private sealed class SaveChangesBarrier : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref arrived) == 2)
            {
                ready.TrySetResult();
            }

            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return result;
        }
    }
}

using System.Text.Json;
using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.List;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiscalDocuments.IntegrationTests;

[TestFixture]
public sealed class PersistenceStoreTests
{
    [Test]
    public void AddInfrastructure_RegistersScopedStoresWithoutDuplicates()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure("Host=localhost;Database=fiscaldocuments");
        services.AddInfrastructure("Host=localhost;Database=fiscaldocuments");
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.Multiple(() =>
        {
            Assert.That(services.Count(x => x.ServiceType == typeof(IFiscalDocumentIngestionStore)), Is.EqualTo(1));
            Assert.That(services.Count(x => x.ServiceType == typeof(IFiscalDocumentReadStore)), Is.EqualTo(1));
            Assert.That(services.Count(x => x.ServiceType == typeof(IFiscalDocumentAdministrativeStore)), Is.EqualTo(1));
            Assert.That(services.Count(x => x.ServiceType == typeof(IOutboxDispatchStore)), Is.EqualTo(1));
            Assert.That(scope.ServiceProvider.GetRequiredService<IFiscalDocumentIngestionStore>(), Is.TypeOf<FiscalDocumentIngestionStore>());
            Assert.That(scope.ServiceProvider.GetRequiredService<IFiscalDocumentReadStore>(), Is.TypeOf<FiscalDocumentReadStore>());
            Assert.That(scope.ServiceProvider.GetRequiredService<IFiscalDocumentAdministrativeStore>(), Is.TypeOf<FiscalDocumentAdministrativeStore>());
            Assert.That(scope.ServiceProvider.GetRequiredService<IOutboxDispatchStore>(), Is.TypeOf<OutboxDispatchStore>());
            Assert.That(services.Single(x => x.ServiceType == typeof(FiscalDocumentsDbContext)).Lifetime, Is.EqualTo(ServiceLifetime.Scoped));
        });
    }

    [Test]
    public void Version_OnlyAcceptsCanonicalNonEmptyUuid()
    {
        var version = Guid.Parse("aabbccdd-1234-4567-89ab-abcdefabcdef");
        var canonical = PersistenceVersion.Format(version);

        Assert.That(PersistenceVersion.TryParse(canonical, out var parsed), Is.True);
        Assert.That(parsed, Is.EqualTo(version));
        Assert.That(PersistenceVersion.TryParse(canonical.ToUpperInvariant(), out _), Is.False);
        Assert.That(PersistenceVersion.TryParse($"{{{canonical}}}", out _), Is.False);
        Assert.That(PersistenceVersion.TryParse(Guid.Empty.ToString("D"), out _), Is.False);
        Assert.Throws<InvalidOperationException>(() => PersistenceVersion.Format(Guid.Empty));
    }

    [Test]
    public void OutboxMapping_UsesExplicitMinimalVersionedPayload()
    {
        var document = CreateDocument();
        var ingestionEvent = new FiscalDocumentIngested(Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);

        var record = OutboxMessageMapper.ToRecord(document, ingestionEvent);
        using var payload = JsonDocument.Parse(record.Payload);
        var json = payload.RootElement;

        Assert.Multiple(() =>
        {
            Assert.That(record.EventId, Is.EqualTo(ingestionEvent.EventId));
            Assert.That(record.DocumentId, Is.EqualTo(document.Id));
            Assert.That(record.EventType, Is.EqualTo("fiscal_document_ingested"));
            Assert.That(record.EventVersion, Is.EqualTo(1));
            Assert.That(record.OccurredAtUtcTicks, Is.EqualTo(document.CreatedAt.UtcTicks));
            Assert.That(record.ProcessedAtUtcTicks, Is.Null);
            Assert.That(json.EnumerateObject().Select(x => x.Name),
                Is.EquivalentTo(new[] { "eventId", "documentId", "documentType", "occurredAt", "eventVersion" }));
            Assert.That(json.GetProperty("eventId").GetGuid(), Is.EqualTo(ingestionEvent.EventId));
            Assert.That(json.GetProperty("documentId").GetGuid(), Is.EqualTo(document.Id));
            Assert.That(json.GetProperty("documentType").GetInt32(), Is.EqualTo((int)document.Type));
            Assert.That(json.GetProperty("occurredAt").GetDateTimeOffset().EqualsExact(document.CreatedAt), Is.True);
            Assert.That(json.GetProperty("eventVersion").GetInt32(), Is.EqualTo(1));
        });
    }

    [Test]
    public void OutboxMapping_EventForAnotherDocumentOrInvalidVersion_IsRejected()
    {
        var document = CreateDocument();
        var valid = new FiscalDocumentIngested(Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);

        Assert.Throws<ArgumentException>(() => OutboxMessageMapper.ToRecord(document, valid with { DocumentId = Guid.NewGuid() }));
        Assert.Throws<ArgumentException>(() => OutboxMessageMapper.ToRecord(document, valid with { EventVersion = 0 }));
        Assert.That(OutboxMessageMapper.ToRecord(document, valid with { EventVersion = 2 }).EventVersion, Is.EqualTo(2));
    }

    [Test]
    public void OutboxMapping_LegacyPayloadCanBeReadAndReserializedWithoutChangingContract()
    {
        const string legacy = """
            {"eventId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","documentId":"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb","documentType":2,"occurredAt":"2025-01-02T10:30:00.1234567+00:00","eventVersion":1}
            """;
        var ingestionEvent = JsonSerializer.Deserialize<FiscalDocumentIngested>(
            legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.That(ingestionEvent, Is.Not.Null);
        Assert.That(ingestionEvent!.EventId, Is.EqualTo(Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")));
        Assert.That(ingestionEvent.DocumentId, Is.EqualTo(Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")));
        Assert.That(ingestionEvent.DocumentType, Is.EqualTo(FiscalDocumentType.CTe));
        Assert.That(ingestionEvent.OccurredAt.EqualsExact(
            new DateTimeOffset(2025, 1, 2, 10, 30, 0, TimeSpan.Zero).AddTicks(1_234_567)), Is.True);
        Assert.That(ingestionEvent.EventVersion, Is.EqualTo(1));
        using var expected = JsonDocument.Parse(legacy);
        using var actual = JsonDocument.Parse(FiscalDocumentIngestedJson.Serialize(ingestionEvent));
        Assert.That(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), Is.True);

        var stored = new OutboxMessageRecord
        {
            EventId = ingestionEvent.EventId,
            DocumentId = ingestionEvent.DocumentId,
            EventType = OutboxMessageMapper.IngestedEventType,
            EventVersion = ingestionEvent.EventVersion,
            OccurredAtUtcTicks = ingestionEvent.OccurredAt.UtcTicks,
            Payload = legacy,
            AttemptCount = 1
        };
        var lease = OutboxMessageMapper.ToLease(
            stored, Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(30));
        Assert.That(lease.Event, Is.EqualTo(ingestionEvent));
        Assert.That(lease.PermanentFailureCode, Is.Null);
    }

    [Test]
    public void OutboxMapping_RejectsInconsistentAndUnsupportedPersistedEvents()
    {
        var document = CreateDocument();
        var ingestionEvent = new FiscalDocumentIngested(
            Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);
        var stored = OutboxMessageMapper.ToRecord(document, ingestionEvent);
        var leaseId = Guid.NewGuid();
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(30);

        var inconsistent = OutboxMessageMapper.ToLease(
            new OutboxMessageRecord
            {
                EventId = stored.EventId,
                DocumentId = Guid.NewGuid(),
                EventType = stored.EventType,
                EventVersion = stored.EventVersion,
                OccurredAtUtcTicks = stored.OccurredAtUtcTicks,
                Payload = stored.Payload,
                AttemptCount = 1
            },
            leaseId,
            expiresAt);
        var unsupportedVersion = OutboxMessageMapper.ToLease(
            new OutboxMessageRecord
            {
                EventId = stored.EventId,
                DocumentId = stored.DocumentId,
                EventType = stored.EventType,
                EventVersion = 2,
                OccurredAtUtcTicks = stored.OccurredAtUtcTicks,
                Payload = stored.Payload,
                AttemptCount = 1
            },
            Guid.NewGuid(),
            expiresAt);

        Assert.Multiple(() =>
        {
            Assert.That(inconsistent.Event, Is.Null);
            Assert.That(inconsistent.PermanentFailureCode, Is.EqualTo(OutboxFailureCode.MetadataMismatch));
            Assert.That(unsupportedVersion.Event, Is.Null);
            Assert.That(unsupportedVersion.PermanentFailureCode, Is.EqualTo(OutboxFailureCode.UnsupportedEventVersion));
        });
    }

    [TestCase(PostgresErrorCodes.UniqueViolation, "ux_fiscal_documents_type_identity", true)]
    [TestCase(PostgresErrorCodes.UniqueViolation, "ux_fiscal_documents_content_hash", true)]
    [TestCase(PostgresErrorCodes.UniqueViolation, "pk_fiscal_documents", false)]
    [TestCase(PostgresErrorCodes.CheckViolation, "ux_fiscal_documents_content_hash", false)]
    public void UniqueViolationClassifier_OnlyRecognizesKnownIndexes(string sqlState, string constraint, bool expected)
    {
        var postgres = new PostgresException("synthetic", "ERROR", "ERROR", sqlState, constraintName: constraint);
        var exception = new DbUpdateException("synthetic", postgres);

        Assert.That(FiscalDocumentIngestionStore.IsKnownUniqueViolation(exception), Is.EqualTo(expected));
        Assert.That(FiscalDocumentIngestionStore.IsKnownUniqueViolation(new DbUpdateException("synthetic")), Is.False);
    }

    [Test]
    public void ConflictClassification_UsesPersistedHashBeforeIdentityAndDoesNotInventResults()
    {
        var hashId = Guid.NewGuid();
        var identityId = Guid.NewGuid();
        var matches = new[]
        {
            new FiscalDocumentIngestionStore.ConflictCandidate(identityId, "different", 1, "identity"),
            new FiscalDocumentIngestionStore.ConflictCandidate(hashId, "hash", 2, "other")
        };

        var hashMatch = FiscalDocumentIngestionStore.ClassifyConflict(matches, "hash", 1, "identity");
        var identityMatch = FiscalDocumentIngestionStore.ClassifyConflict(matches[..1], "hash", 1, "identity");
        var noMatch = FiscalDocumentIngestionStore.ClassifyConflict([], "hash", 1, "identity");

        Assert.That(hashMatch, Is.EqualTo(new IngestionWriteResult(IngestionWriteStatus.AlreadyExists, hashId)));
        Assert.That(identityMatch, Is.EqualTo(new IngestionWriteResult(IngestionWriteStatus.FiscalIdentityConflict, null)));
        Assert.That(noMatch, Is.Null);
    }

    [Test]
    public void ListQuery_TranslatesFiltersOrderingAndPaginationWithoutContent()
    {
        using var context = CreateContext();
        var from = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.FromHours(-3)).AddTicks(1);
        var before = from.AddDays(1);
        var criteria = new FiscalDocumentListCriteria(2, 20, 20, from, before, "synthetic-tax", "SP", FiscalDocumentType.NFSe);

        var filtered = FiscalDocumentReadStore.ApplyFilters(context.FiscalDocuments.AsNoTracking(), criteria);
        var sql = FiscalDocumentReadStore.SelectPage(filtered, criteria).ToQueryString();

        Assert.Multiple(() =>
        {
            Assert.That(sql, Does.Contain("issuer_tax_id").And.Contain("recipient_tax_id").And.Contain(" OR "));
            Assert.That(sql, Does.Contain("document_type").And.Contain("state_code"));
            Assert.That(sql, Does.Contain("issued_at_utc_ticks >=").And.Contain("issued_at_utc_ticks <"));
            Assert.That(sql, Does.Contain(from.UtcTicks.ToString()).And.Contain(before.UtcTicks.ToString()));
            Assert.That(sql, Does.Contain("ORDER BY f.issued_at_utc_ticks DESC, f.id"));
            Assert.That(sql, Does.Contain("LIMIT").And.Contain("OFFSET"));
            Assert.That(sql, Does.Not.Contain("original_content").And.Not.Contain("fiscal_document_contents"));
        });
    }

    [Test]
    public void DetailsQuery_ProjectsOnlyRequiredFields()
    {
        using var context = CreateContext();

        var sql = FiscalDocumentReadStore.SelectDetails(context.FiscalDocuments.AsNoTracking(), Guid.NewGuid())
            .ToQueryString();

        Assert.That(sql, Does.Contain(" WHERE ").Or.Contain("\nWHERE "));
        Assert.That(sql, Does.Contain("version").And.Contain("issued_at_offset_minutes"));
        Assert.That(sql, Does.Not.Contain("original_content").And.Not.Contain("content_hash")
            .And.Not.Contain("fiscal_identity").And.Not.Contain("outbox_messages").And.Not.Contain("administrative_audits"));
    }

    [Test]
    public void ReadIssueDate_PreservesOffsetAndSubMicrosecondTicks()
    {
        var expected = new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.FromMinutes(345)).AddTicks(7);

        var actual = FiscalDocumentReadStore.IssueDate(expected.UtcTicks, 345);

        Assert.That(actual.EqualsExact(expected), Is.True);
    }

    [Test]
    public void PrepareUpdate_UsesOriginalVersionAndMarksOnlyAdministrativeFields()
    {
        using var context = CreateContext();
        var document = CreateDocument();
        var previousVersion = Guid.NewGuid();
        var currentVersion = Guid.NewGuid();
        var record = FiscalDocumentMapper.ToRecord(document, currentVersion);
        var audit = new AdministrativeAuditRecord
        {
            AuditId = Guid.NewGuid(),
            DocumentId = document.Id,
            ChangedBy = "synthetic-actor",
            ChangedAtUtcTicks = document.CreatedAt.UtcTicks,
            ChangedFields = [0],
            Reason = "synthetic"
        };

        FiscalDocumentAdministrativeStore.PrepareUpdate(context, record, previousVersion, audit);

        var entry = context.Entry(record);
        Assert.Multiple(() =>
        {
            Assert.That(entry.Property(x => x.Version).OriginalValue, Is.EqualTo(previousVersion));
            Assert.That(entry.Property(x => x.Version).CurrentValue, Is.EqualTo(currentVersion));
            Assert.That(entry.Property(x => x.Version).IsModified, Is.True);
            Assert.That(entry.Property(x => x.IssuerTaxId).IsModified, Is.True);
            Assert.That(entry.Property(x => x.UpdatedAtUtcTicks).IsModified, Is.True);
            Assert.That(entry.Property(x => x.Id).IsModified, Is.False);
            Assert.That(entry.Property(x => x.DocumentType).IsModified, Is.False);
            Assert.That(entry.Property(x => x.FiscalIdentity).IsModified, Is.False);
            Assert.That(entry.Property(x => x.ContentHash).IsModified, Is.False);
            Assert.That(entry.Property(x => x.CreatedAtUtcTicks).IsModified, Is.False);
            Assert.That(context.Entry(audit).State, Is.EqualTo(EntityState.Added));
            Assert.That(entry.Properties.Where(x => x.IsModified).Select(x => x.Metadata.Name),
                Is.EquivalentTo(new[]
                {
                    nameof(FiscalDocumentRecord.Version),
                    nameof(FiscalDocumentRecord.IssuerTaxId),
                    nameof(FiscalDocumentRecord.RecipientTaxId),
                    nameof(FiscalDocumentRecord.StateCode),
                    nameof(FiscalDocumentRecord.IssuedAtUtcTicks),
                    nameof(FiscalDocumentRecord.IssuedAtOffsetMinutes),
                    nameof(FiscalDocumentRecord.TotalAmount),
                    nameof(FiscalDocumentRecord.Description),
                    nameof(FiscalDocumentRecord.UpdatedAtUtcTicks)
                }));
        });
    }

    [Test]
    public void DeleteQueries_FilterByIdVersionAndPendingState()
    {
        using var context = CreateContext();
        var id = Guid.NewGuid();

        var documentSql = FiscalDocumentAdministrativeStore.DocumentAtVersion(context.FiscalDocuments, id, Guid.NewGuid())
            .ToQueryString();
        var pendingSql = FiscalDocumentAdministrativeStore.PendingMessages(context.OutboxMessages, id).ToQueryString();

        Assert.That(documentSql, Does.Contain("WHERE").And.Contain("f.id =").And.Contain("f.version ="));
        Assert.That(pendingSql, Does.Contain("document_id =").And.Contain("processed_at_utc_ticks IS NULL"));
        Assert.That(documentSql, Does.Not.Contain("original_content").And.Not.Contain("fiscal_document_contents"));
    }

    [Test]
    public void Create_PreCancelled_PropagatesCancellationWithoutConnecting()
    {
        using var context = CreateContext();
        using var token = new CancellationTokenSource();
        token.Cancel();
        var document = CreateDocument();
        var ingestionEvent = new FiscalDocumentIngested(Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);
        var store = new FiscalDocumentIngestionStore(context);

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await store.CreateAsync(document, new byte[] { 1 }, ingestionEvent, token.Token));
        Assert.That(context.ChangeTracker.Entries(), Is.Empty);
    }

    [Test]
    public void Create_UnrelatedPendingChanges_AreNotSavedOrDetached()
    {
        using var context = CreateContext();
        var unrelated = FiscalDocumentMapper.ToRecord(CreateDocument(), Guid.NewGuid());
        context.FiscalDocuments.Add(unrelated);
        var document = CreateDocument();
        var ingestionEvent = new FiscalDocumentIngested(Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);
        var store = new FiscalDocumentIngestionStore(context);

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CreateAsync(document, new byte[] { 1 }, ingestionEvent, CancellationToken.None));
        Assert.That(context.Entry(unrelated).State, Is.EqualTo(EntityState.Added));
    }

    [Test]
    public void Stores_PreCancelled_PropagateCancellationWithoutConnecting()
    {
        using var context = CreateContext();
        using var token = new CancellationTokenSource();
        token.Cancel();
        var document = CreateDocument();
        var ingestion = new FiscalDocumentIngestionStore(context);
        var read = new FiscalDocumentReadStore(context);
        var administrative = new FiscalDocumentAdministrativeStore(context);
        var criteria = new FiscalDocumentListCriteria(1, 20, 0, null, null, null, null, null);

        Assert.ThrowsAsync<OperationCanceledException>(async () => await ingestion.FindByHashAsync(document.ContentHash, token.Token));
        Assert.ThrowsAsync<OperationCanceledException>(async () => await ingestion.FindByIdentityAsync(document.Identity, token.Token));
        Assert.ThrowsAsync<OperationCanceledException>(async () => await read.GetByIdAsync(document.Id, token.Token));
        Assert.ThrowsAsync<OperationCanceledException>(async () => await read.ListAsync(criteria, token.Token));
        Assert.ThrowsAsync<OperationCanceledException>(async () => await administrative.GetForChangeAsync(document.Id, token.Token));
        Assert.ThrowsAsync<OperationCanceledException>(async () => await administrative.UpdateAsync(document, "unused", null!, token.Token));
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await administrative.DeleteAsync(document.Id, "unused", token.Token));
    }

    private static FiscalDocument CreateDocument()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1);
        return FiscalDocument.Create(
            FiscalIdentity.Create(FiscalDocumentType.NFe, new string('0', 44)),
            ContentHash.Create(new string('f', 64)),
            FiscalDocumentAdministrativeData.Create("synthetic-tax", now), now);
    }

    private static FiscalDocumentsDbContext CreateContext()
    {
        return new FiscalDocumentsDbContext(new DbContextOptionsBuilder<FiscalDocumentsDbContext>().UseNpgsql().Options);
    }
}

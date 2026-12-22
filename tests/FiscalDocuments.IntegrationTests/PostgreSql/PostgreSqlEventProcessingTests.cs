using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.ProcessIngestedEvent;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using FiscalDocuments.Infrastructure.Xml;
using FiscalDocuments.Infrastructure.Xml.Strategies;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task EventProcessing_UsesOriginalXmlAndStoresSummaryAtomically()
    {
        var (document, ingestionEvent, originalBytes, originalData) = await CreateXmlDocumentAsync();
        await using (var context = CreateContext())
        {
            await Create(context, document, originalBytes, ingestionEvent);
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE fiscal_documents
                SET issued_at_utc_ticks = {document.IssuedAt.UtcTicks + 10},
                    total_amount = 999.99,
                    state_code = 'RJ'
                WHERE id = {document.Id}
                """);

            var handler = new ProcessFiscalDocumentIngestedCommandHandler(
                new FiscalDocumentEventProcessingStore(context), CreateTestXmlProcessor());
            var result = await handler.Handle(
                new ProcessFiscalDocumentIngestedCommand(ingestionEvent), CancellationToken.None);

            Assert.That(result.Status, Is.EqualTo(FiscalDocumentEventProcessingStatus.Processed));
        }

        await using var verify = CreateContext();
        var inbox = await verify.FiscalDocumentInbox.SingleAsync();
        var summary = await verify.FiscalDocumentSummaries.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(inbox.EventId, Is.EqualTo(ingestionEvent.EventId));
            Assert.That(inbox.DocumentId, Is.EqualTo(document.Id));
            Assert.That(inbox.EventType, Is.EqualTo("fiscal_document_ingested"));
            Assert.That(inbox.DocumentType, Is.EqualTo((int)document.Type));
            Assert.That(inbox.EventVersion, Is.EqualTo(1));
            Assert.That(inbox.PayloadFingerprint, Has.Length.EqualTo(32));
            Assert.That(inbox.ProcessedAtUtcTicks, Is.GreaterThan(0));
            Assert.That(inbox.Outcome, Is.EqualTo((short)1));
            Assert.That(summary.DocumentId, Is.EqualTo(document.Id));
            Assert.That(summary.DocumentType, Is.EqualTo((int)document.Type));
            Assert.That(summary.IssuedAtUtcTicks, Is.EqualTo(originalData.IssuedAt.UtcTicks));
            Assert.That(summary.IssuedAtOffsetMinutes, Is.EqualTo(originalData.IssuedAt.Offset.TotalMinutes));
            Assert.That(summary.TotalAmount, Is.EqualTo(originalData.TotalAmount));
            Assert.That(summary.StateCode, Is.EqualTo(originalData.StateCode));
        });
    }

    [TestCase("cte/cte.xml", FiscalDocumentType.CTe, "2025-01-02T13:30:00+00:00", "25.50", "RJ")]
    [TestCase("nfse/nfse-nacional.xml", FiscalDocumentType.NFSe, "2025-01-02T10:30:00-03:00", "87.25", null)]
    public async Task EventProcessing_PreservesOriginalSummaryForSupportedDocumentTypes(
        string samplePath,
        FiscalDocumentType expectedType,
        string expectedIssuedAt,
        string expectedTotal,
        string? expectedState)
    {
        var (document, ingestionEvent, originalBytes, _) = await CreateXmlDocumentAsync(samplePath);
        Assert.That(document.Type, Is.EqualTo(expectedType));
        await using (var context = CreateContext())
        {
            await Create(context, document, originalBytes, ingestionEvent);
            var handler = new ProcessFiscalDocumentIngestedCommandHandler(
                new FiscalDocumentEventProcessingStore(context), CreateTestXmlProcessor());
            var result = await handler.Handle(
                new ProcessFiscalDocumentIngestedCommand(ingestionEvent), CancellationToken.None);
            Assert.That(result.Status, Is.EqualTo(FiscalDocumentEventProcessingStatus.Processed));
        }

        await using var verify = CreateContext();
        var summary = await verify.FiscalDocumentSummaries.SingleAsync();
        var expectedInstant = DateTimeOffset.Parse(expectedIssuedAt, CultureInfo.InvariantCulture);
        var expectedAmount = decimal.Parse(expectedTotal, CultureInfo.InvariantCulture);
        Assert.Multiple(() =>
        {
            Assert.That(summary.DocumentType, Is.EqualTo((int)expectedType));
            Assert.That(summary.IssuedAtUtcTicks, Is.EqualTo(expectedInstant.UtcTicks));
            Assert.That(summary.IssuedAtOffsetMinutes, Is.EqualTo(expectedInstant.Offset.TotalMinutes));
            Assert.That(summary.TotalAmount, Is.EqualTo(expectedAmount));
            Assert.That(summary.StateCode, Is.EqualTo(expectedState));
        });
    }

    [Test]
    public async Task EventProcessing_SequentialDuplicateIsIdempotentAndChangedPayloadConflicts()
    {
        var (document, ingestionEvent, _, originalData) = await CreateXmlDocumentAsync();
        await using var context = CreateContext();
        await Create(context, document, [0x3c, 0x78, 0x2f, 0x3e], ingestionEvent);
        var store = new FiscalDocumentEventProcessingStore(context);
        var summary = new FiscalDocumentProcessingSummary(
            document.Type, originalData.IssuedAt, originalData.TotalAmount!.Value, originalData.StateCode);

        var first = await store.RecordAsync(ingestionEvent, summary, CancellationToken.None);
        var duplicate = await store.RecordAsync(ingestionEvent, summary, CancellationToken.None);
        var changed = await store.RecordAsync(
            ingestionEvent with { OccurredAt = ingestionEvent.OccurredAt.AddSeconds(1) },
            summary,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first.Status, Is.EqualTo(EventProcessingWriteStatus.Recorded));
            Assert.That(duplicate.Status, Is.EqualTo(EventProcessingWriteStatus.Duplicate));
            Assert.That(changed.Status, Is.EqualTo(EventProcessingWriteStatus.EventIdentityConflict));
            Assert.That(context.ChangeTracker.Entries(), Is.Empty);
        });
        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocumentInbox.CountAsync(), Is.EqualTo(1));
        Assert.That(await verify.FiscalDocumentSummaries.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task EventProcessing_ConcurrentDuplicateCreatesOneSummary()
    {
        var (document, ingestionEvent, _, originalData) = await CreateXmlDocumentAsync();
        await using (var context = CreateContext())
        {
            await Create(context, document, [0x3c, 0x78, 0x2f, 0x3e], ingestionEvent);
        }

        var summary = new FiscalDocumentProcessingSummary(
            document.Type, originalData.IssuedAt, originalData.TotalAmount!.Value, originalData.StateCode);
        await using var firstContext = CreateContext();
        await using var secondContext = CreateContext();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participants = 0;

        async Task<EventProcessingWriteResult> RecordTogether(FiscalDocumentEventProcessingStore store)
        {
            if (Interlocked.Increment(ref participants) == 2)
            {
                ready.TrySetResult();
            }

            await ready.Task;
            return await store.RecordAsync(ingestionEvent, summary, CancellationToken.None);
        }

        var results = await Task.WhenAll(
            RecordTogether(new FiscalDocumentEventProcessingStore(firstContext)),
            RecordTogether(new FiscalDocumentEventProcessingStore(secondContext)));

        Assert.That(results.Count(x => x.Status == EventProcessingWriteStatus.Recorded), Is.EqualTo(1));
        Assert.That(results.Count(x => x.Status == EventProcessingWriteStatus.Duplicate), Is.EqualTo(1));
        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocumentInbox.CountAsync(), Is.EqualTo(1));
        Assert.That(await verify.FiscalDocumentSummaries.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task EventProcessing_SummaryFailureRollsBackInboxAndCanRecover()
    {
        var (document, ingestionEvent, _, originalData) = await CreateXmlDocumentAsync();
        await using var setup = CreateContext();
        await Create(setup, document, [0x3c, 0x78, 0x2f, 0x3e], ingestionEvent);
        await setup.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION fiscal_test_reject_summary() RETURNS trigger
            LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure' USING ERRCODE = 'P0001'; END; $$;
            CREATE TRIGGER fiscal_test_reject_summary
            BEFORE INSERT ON fiscal_document_summaries FOR EACH ROW
            EXECUTE FUNCTION fiscal_test_reject_summary();
            """);

        var summary = new FiscalDocumentProcessingSummary(
            document.Type, originalData.IssuedAt, originalData.TotalAmount!.Value, originalData.StateCode);
        try
        {
            await using var failingContext = CreateContext();
            var failure = Assert.ThrowsAsync<DbUpdateException>(async () =>
                await new FiscalDocumentEventProcessingStore(failingContext)
                    .RecordAsync(ingestionEvent, summary, CancellationToken.None));
            var postgresFailure = failure!.GetBaseException() as PostgresException;
            Assert.That(postgresFailure, Is.Not.Null);
            Assert.That(postgresFailure!.SqlState, Is.EqualTo(PostgresErrorCodes.RaiseException));
            await using var verifyRollback = CreateContext();
            Assert.That(await verifyRollback.FiscalDocumentInbox.CountAsync(), Is.Zero);
            Assert.That(await verifyRollback.FiscalDocumentSummaries.CountAsync(), Is.Zero);
        }
        finally
        {
            await setup.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER fiscal_test_reject_summary ON fiscal_document_summaries;
                DROP FUNCTION fiscal_test_reject_summary();
                """);
        }

        await using var retryContext = CreateContext();
        var retry = await new FiscalDocumentEventProcessingStore(retryContext)
            .RecordAsync(ingestionEvent, summary, CancellationToken.None);
        Assert.That(retry.Status, Is.EqualTo(EventProcessingWriteStatus.Recorded));
        Assert.That(await retryContext.FiscalDocumentInbox.CountAsync(), Is.EqualTo(1));
        Assert.That(await retryContext.FiscalDocumentSummaries.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task EventProcessing_DeletedDocumentIsTerminalAndInboxSurvivesDocumentDeletion()
    {
        var ingestionEvent = Event(Document(910, 910));
        await using var context = CreateContext();
        var store = new FiscalDocumentEventProcessingStore(context);

        var missing = await store.RecordAsync(ingestionEvent, null, CancellationToken.None);

        Assert.That(missing.Status, Is.EqualTo(EventProcessingWriteStatus.DocumentDeleted));
        var inbox = await context.FiscalDocumentInbox.SingleAsync();
        Assert.That(inbox.Outcome, Is.EqualTo((short)2));
        Assert.That(await store.RecordAsync(ingestionEvent, null, CancellationToken.None),
            Is.EqualTo(new EventProcessingWriteResult(EventProcessingWriteStatus.Duplicate)));
    }

    [Test]
    public async Task EventProcessing_DeleteWaitsForInboxAndSummaryCommitThenCascadesSummary()
    {
        var (document, ingestionEvent, originalBytes, _) = await CreateXmlDocumentAsync();
        await using (var setup = CreateContext())
        {
            await Create(setup, document, originalBytes, ingestionEvent);
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE SEQUENCE fiscal_event_processing_delete_sequence START WITH 1;
                CREATE FUNCTION fiscal_event_processing_hold_summary() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM nextval('fiscal_event_processing_delete_sequence');
                    PERFORM pg_advisory_xact_lock(72061222184134);
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER fiscal_event_processing_hold_summary
                BEFORE INSERT ON fiscal_document_summaries FOR EACH ROW
                EXECUTE FUNCTION fiscal_event_processing_hold_summary();
                """);
        }

        await using var lockConnection = new NpgsqlConnection(container.GetConnectionString());
        await lockConnection.OpenAsync();
        await using (var takeGate = new NpgsqlCommand("SELECT pg_advisory_lock(72061222184134)", lockConnection))
        {
            await takeGate.ExecuteScalarAsync();
        }

        await using var processingContext = CreateContext();
        using var processingCancellation = new CancellationTokenSource();
        var handler = new ProcessFiscalDocumentIngestedCommandHandler(
            new FiscalDocumentEventProcessingStore(processingContext), CreateTestXmlProcessor());
        var processing = handler.Handle(
            new ProcessFiscalDocumentIngestedCommand(ingestionEvent), processingCancellation.Token);
        try
        {
            await WaitForDeleteGateAsync();
            await using var lockCheckConnection = new NpgsqlConnection(container.GetConnectionString());
            await lockCheckConnection.OpenAsync();
            await using var lockCheck = new NpgsqlCommand(
                "SELECT id FROM fiscal_documents WHERE id = @document_id FOR UPDATE NOWAIT",
                lockCheckConnection);
            lockCheck.Parameters.AddWithValue("document_id", document.Id);
            var lockFailure = Assert.ThrowsAsync<PostgresException>(async () =>
                await lockCheck.ExecuteScalarAsync());
            Assert.That(lockFailure!.SqlState, Is.EqualTo(PostgresErrorCodes.LockNotAvailable));

            await ReleaseDeleteGateAsync(lockConnection);
            var result = await processing.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(result.Status, Is.EqualTo(FiscalDocumentEventProcessingStatus.Processed));

            await using var deleteContext = CreateContext();
            Assert.That(await deleteContext.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM fiscal_documents WHERE id = {document.Id}"), Is.EqualTo(1));
        }
        finally
        {
            try
            {
                await ReleaseDeleteGateAsync(lockConnection);
                await processing.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                try
                {
                    if (!processing.IsCompleted)
                    {
                        processingCancellation.Cancel();
                        await lockConnection.CloseAsync();
                    }

                    await processing.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally
                {
                    await DropDeleteBarrierAsync();
                }
            }
        }

        await using var verify = CreateContext();
        Assert.Multiple(() =>
        {
            Assert.That(verify.FiscalDocuments.Count(), Is.Zero);
            Assert.That(verify.FiscalDocumentContents.Count(), Is.Zero);
            Assert.That(verify.FiscalDocumentSummaries.Count(), Is.Zero);
            Assert.That(verify.FiscalDocumentInbox.Count(), Is.EqualTo(1));
        });
        Assert.That((await verify.FiscalDocumentInbox.SingleAsync()).Outcome, Is.EqualTo((short)1));
    }

    [Test]
    public async Task Migration_EvolvesPreviousSchemaWithoutChangingPersistedRows()
    {
        const string initialMigration = "20261221235743_InitialFiscalDocumentsSchema";
        var databaseName = "event_processing_migration_" + Guid.NewGuid().ToString("N");
        await using (var adminConnection = new NpgsqlConnection(container.GetConnectionString()))
        {
            await adminConnection.OpenAsync();
            await using var createDatabase = new NpgsqlCommand(
                $"CREATE DATABASE {new NpgsqlCommandBuilder().QuoteIdentifier(databaseName)}", adminConnection);
            await createDatabase.ExecuteNonQueryAsync();
        }

        var connection = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Database = databaseName
        }.ConnectionString;
        var document = Document(911, 911);
        var originalBytes = new byte[] { 0x3c, 0x78, 0x2f, 0x3e };
        var eventToPreserve = Event(document);
        var record = FiscalDocumentMapper.ToRecord(document, Guid.NewGuid());
        var payload = JsonSerializer.Serialize(new
        {
            eventId = eventToPreserve.EventId,
            documentId = eventToPreserve.DocumentId,
            documentType = (int)eventToPreserve.DocumentType,
            occurredAt = eventToPreserve.OccurredAt,
            eventVersion = eventToPreserve.EventVersion
        });
        await using (var oldContext = CreateContext(connection))
        {
            await oldContext.Database.MigrateAsync(initialMigration);
            await oldContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO fiscal_documents (
                    id, document_type, fiscal_identity, content_hash, issuer_tax_id, recipient_tax_id,
                    state_code, issued_at_utc_ticks, issued_at_offset_minutes, total_amount, description,
                    created_at_utc_ticks, updated_at_utc_ticks, version)
                VALUES (
                    {record.Id}, {record.DocumentType}, {record.FiscalIdentity}, {record.ContentHash},
                    {record.IssuerTaxId}, {record.RecipientTaxId}, {record.StateCode},
                    {record.IssuedAtUtcTicks}, {record.IssuedAtOffsetMinutes}, {record.TotalAmount},
                    {record.Description}, {record.CreatedAtUtcTicks}, {record.UpdatedAtUtcTicks}, {record.Version})
                """);
            await oldContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO fiscal_document_contents (document_id, original_content)
                VALUES ({document.Id}, {originalBytes})
                """);
            await oldContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO outbox_messages (
                    event_id, document_id, event_type, event_version, occurred_at_utc_ticks, payload,
                    processed_at_utc_ticks)
                VALUES (
                    {eventToPreserve.EventId}, {eventToPreserve.DocumentId}, {"fiscal_document_ingested"},
                    {eventToPreserve.EventVersion}, {eventToPreserve.OccurredAt.UtcTicks},
                    CAST({payload} AS jsonb), CAST({(long?)null} AS bigint))
                """);
            await oldContext.Database.MigrateAsync();
        }

        await using var verify = CreateContext(connection);
        var preservedEvent = await verify.OutboxMessages.SingleAsync();
        using var preservedPayload = JsonDocument.Parse(preservedEvent.Payload);
        var preservedPayloadRoot = preservedPayload.RootElement;
        Assert.Multiple(() =>
        {
            Assert.That(verify.Database.GetAppliedMigrations(),
                Does.Contain(initialMigration).And.Contain("20261222184134_TransactionalEventInboxAndDocumentSummary"));
            Assert.That(verify.FiscalDocuments.Count(), Is.EqualTo(1));
            Assert.That(verify.FiscalDocumentContents.Count(), Is.EqualTo(1));
            Assert.That(verify.OutboxMessages.Count(), Is.EqualTo(1));
            Assert.That(preservedEvent.EventId, Is.EqualTo(eventToPreserve.EventId));
            Assert.That(preservedEvent.DocumentId, Is.EqualTo(document.Id));
            Assert.That(preservedPayloadRoot.GetProperty("eventId").GetGuid(), Is.EqualTo(eventToPreserve.EventId));
            Assert.That(preservedPayloadRoot.GetProperty("documentId").GetGuid(), Is.EqualTo(document.Id));
            Assert.That(preservedPayloadRoot.GetProperty("documentType").GetInt32(), Is.EqualTo((int)document.Type));
            Assert.That(preservedPayloadRoot.GetProperty("eventVersion").GetInt32(), Is.EqualTo(eventToPreserve.EventVersion));
            Assert.That(preservedPayloadRoot.GetProperty("occurredAt").GetDateTimeOffset(), Is.EqualTo(eventToPreserve.OccurredAt));
            Assert.That(verify.FiscalDocumentInbox.Count(), Is.Zero);
            Assert.That(verify.FiscalDocumentSummaries.Count(), Is.Zero);
        });
    }

    private async Task<(FiscalDocument Document, FiscalDocumentIngested Event, byte[] Bytes,
        FiscalDocuments.Domain.Entities.FiscalDocumentAdministrativeData Data)> CreateXmlDocumentAsync(
        string samplePath = "nfe/nfe.xml")
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "samples", "xml", samplePath);
        var bytes = await File.ReadAllBytesAsync(path);
        var processed = await CreateTestXmlProcessor().ProcessAsync(bytes, CancellationToken.None);
        var identity = processed.Identity!;
        var administrativeData = processed.AdministrativeData!;
        var hash = ContentHash.Create(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var document = FiscalDocument.Create(identity, hash, administrativeData, Created);
        var ingestionEvent = Event(document);
        return (document, ingestionEvent, bytes, administrativeData);
    }

    private static FiscalXmlProcessor CreateTestXmlProcessor() =>
        new(new FiscalXmlStrategyFactory(new NFeXmlStrategy(), new CTeXmlStrategy(), new NFSeXmlStrategy()));

    private async Task WaitForDeleteGateAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(timeout.Token);
        while (!timeout.IsCancellationRequested)
        {
            await using var command = new NpgsqlCommand(
                "SELECT is_called FROM fiscal_event_processing_delete_sequence", connection);
            if (await command.ExecuteScalarAsync(timeout.Token) is true)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }

        Assert.Fail("The event transaction did not reach the deterministic delete barrier.");
    }

    private static async Task ReleaseDeleteGateAsync(NpgsqlConnection connection)
    {
        if (connection.State == System.Data.ConnectionState.Open)
        {
            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_unlock(72061222184134)", connection);
            await command.ExecuteScalarAsync();
        }
    }

    private async Task DropDeleteBarrierAsync()
    {
        await using var cleanup = CreateContext();
        await cleanup.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER IF EXISTS fiscal_event_processing_hold_summary ON fiscal_document_summaries;
            DROP FUNCTION IF EXISTS fiscal_event_processing_hold_summary();
            DROP SEQUENCE IF EXISTS fiscal_event_processing_delete_sequence;
            """);
    }
}

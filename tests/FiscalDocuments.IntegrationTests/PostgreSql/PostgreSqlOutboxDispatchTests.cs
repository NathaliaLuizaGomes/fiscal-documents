using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task OutboxReservation_IsAtomicAcrossIndependentStoreInstances()
    {
        var document = Document(701, 701);
        await CreateOutboxEvent(document);
        using var firstContext = CreateContext();
        using var secondContext = CreateContext();
        var firstStore = new OutboxDispatchStore(firstContext);
        var secondStore = new OutboxDispatchStore(secondContext);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participants = 0;

        async Task<OutboxDispatchLease?> ReserveTogether(OutboxDispatchStore store)
        {
            if (Interlocked.Increment(ref participants) == 2)
            {
                ready.TrySetResult();
            }

            await ready.Task;
            return await store.ReserveNextAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
        }

        var reservations = await Task.WhenAll(ReserveTogether(firstStore), ReserveTogether(secondStore));
        var lease = reservations.SingleOrDefault(x => x is not null);
        Assert.That(lease, Is.Not.Null);
        Assert.That(reservations.Count(x => x is not null), Is.EqualTo(1));

        await using var verify = CreateContext();
        var stored = await verify.OutboxMessages.SingleAsync(x => x.EventId == lease!.EventId);
        Assert.Multiple(() =>
        {
            Assert.That(stored.AttemptCount, Is.EqualTo(1));
            Assert.That(stored.LeaseId, Is.EqualTo(lease.LeaseId));
            Assert.That(stored.LeaseExpiresAtUtcTicks, Is.EqualTo(stored.NextAttemptUtcTicks));
            Assert.That(stored.ProcessedAtUtcTicks, Is.Null);
        });
    }

    [Test]
    public async Task OutboxExpiredReservation_IsReclaimedAndFencesAllOldOwnerUpdates()
    {
        var document = Document(702, 702);
        await CreateOutboxEvent(document);
        OutboxDispatchLease firstLease;
        await using (var context = CreateContext())
        {
            firstLease = (await new OutboxDispatchStore(context)
                .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!;
        }

        await using (var expire = CreateContext())
        {
            await expire.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outbox_messages
                SET next_attempt_utc_ticks = 1, lease_expires_at_utc_ticks = 1
                WHERE event_id = {firstLease.EventId}
                """);
        }

        OutboxDispatchLease secondLease;
        await using (var context = CreateContext())
        {
            secondLease = (await new OutboxDispatchStore(context)
                .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!;
        }

        await using (var staleOwner = CreateContext())
        {
            var store = new OutboxDispatchStore(staleOwner);
            Assert.Multiple(() =>
            {
                Assert.That(secondLease.LeaseId, Is.Not.EqualTo(firstLease.LeaseId));
                Assert.That(secondLease.AttemptCount, Is.EqualTo(2));
            });
            Assert.That(await store.MarkPublishedAsync(firstLease, CancellationToken.None), Is.False);
            Assert.That((await store.ScheduleRetryAsync(
                firstLease, OutboxFailureCode.PublisherUnavailable, TimeSpan.FromSeconds(5),
                CancellationToken.None)).Updated, Is.False);
            Assert.That(await store.MarkTerminalAsync(
                firstLease, OutboxFailureCode.InvalidPayload, CancellationToken.None), Is.False);
        }

        await using var verify = CreateContext();
        var current = await verify.OutboxMessages.SingleAsync(x => x.EventId == firstLease.EventId);
        Assert.Multiple(() =>
        {
            Assert.That(current.LeaseId, Is.EqualTo(secondLease.LeaseId));
            Assert.That(current.ProcessedAtUtcTicks, Is.Null);
            Assert.That(current.TerminalAtUtcTicks, Is.Null);
            Assert.That(current.LastFailureCode, Is.Null);
        });
    }

    [Test]
    public async Task FencedUpdate_SkipsLockedRowAndCanCompleteAfterTheLockIsReleased()
    {
        var document = Document(707, 707);
        await CreateOutboxEvent(document);
        OutboxDispatchLease lease;
        await using (var reserve = CreateContext())
        {
            lease = (await new OutboxDispatchStore(reserve)
                .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!;
        }

        await using (var lockContext = CreateContext())
        await using (var transaction = await lockContext.Database.BeginTransactionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT event_id FROM outbox_messages WHERE event_id = @event_id FOR UPDATE",
            (NpgsqlConnection)lockContext.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction()))
        {
            command.Parameters.AddWithValue("event_id", lease.EventId);
            Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(lease.EventId));

            await using var updateContext = CreateContext();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Assert.That(await new OutboxDispatchStore(updateContext)
                .MarkPublishedAsync(lease, timeout.Token), Is.False);

            await transaction.CommitAsync();
        }

        await using var retryContext = CreateContext();
        Assert.That(await new OutboxDispatchStore(retryContext)
            .MarkPublishedAsync(lease, CancellationToken.None), Is.True);
    }

    [Test]
    public async Task OutboxRetry_PersistsBackoffAndSurvivesAStoreRecreation()
    {
        var document = Document(703, 703);
        await CreateOutboxEvent(document);
        OutboxDispatchLease firstLease;
        await using (var context = CreateContext())
        {
            firstLease = (await new OutboxDispatchStore(context)
                .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!;
            var retry = await new OutboxDispatchStore(context).ScheduleRetryAsync(
                firstLease, OutboxFailureCode.IndeterminatePublication, TimeSpan.FromMinutes(1),
                CancellationToken.None);
            Assert.That(retry.Updated, Is.True);
            Assert.That(retry.NextAttemptAt, Is.GreaterThan(DateTimeOffset.UtcNow));
        }

        await using (var restartedStore = CreateContext())
        {
            Assert.That(await new OutboxDispatchStore(restartedStore)
                .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None), Is.Null);
        }

        await using (var makeEligible = CreateContext())
        {
            await makeEligible.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outbox_messages SET next_attempt_utc_ticks = 1
                WHERE event_id = {firstLease.EventId}
                """);
        }

        await using var recoveredContext = CreateContext();
        var recovered = await new OutboxDispatchStore(recoveredContext)
            .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(recovered, Is.Not.Null);
            Assert.That(recovered!.AttemptCount, Is.EqualTo(2));
            Assert.That(recovered.LeaseId, Is.Not.EqualTo(firstLease.LeaseId));
        });
    }

    [Test]
    public async Task OutboxAttemptCount_SaturatesWithoutOverflowOrBlockingAnotherReservation()
    {
        var document = Document(705, 705);
        await CreateOutboxEvent(document);
        var eventId = await GetOutboxEventId(document.Id);
        await using (var setMaximum = CreateContext())
        {
            await setMaximum.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outbox_messages SET attempt_count = {int.MaxValue}
                WHERE event_id = {eventId}
                """);
        }

        await using var context = CreateContext();
        var lease = await new OutboxDispatchStore(context)
            .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(lease, Is.Not.Null);
            Assert.That(lease!.AttemptCount, Is.EqualTo(int.MaxValue));
        });
    }

    [Test]
    public async Task OutboxConstraints_RejectPublishedStateWithActiveRetrySchedule()
    {
        var document = Document(706, 706);
        await CreateOutboxEvent(document);
        var eventId = await GetOutboxEventId(document.Id);
        await using var context = CreateContext();

        var exception = Assert.ThrowsAsync<PostgresException>(async () =>
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outbox_messages
                SET processed_at_utc_ticks = 638712864000000000
                WHERE event_id = {eventId}
                """));

        Assert.That(exception!.SqlState, Is.EqualTo(PostgresErrorCodes.CheckViolation));
        Assert.That(exception.ConstraintName, Is.EqualTo("ck_outbox_messages_dispatch_state"));

        var terminalWithTransientCode = Assert.ThrowsAsync<PostgresException>(async () =>
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outbox_messages
                SET next_attempt_utc_ticks = NULL,
                    terminal_at_utc_ticks = 638712864000000000,
                    last_failure_code = {(short)OutboxFailureCode.PublisherUnavailable}
                WHERE event_id = {eventId}
                """));
        Assert.That(terminalWithTransientCode!.ConstraintName,
            Is.EqualTo("ck_outbox_messages_terminal_failure_code"));
    }

    [Test]
    public async Task OutboxInvalidPayload_IsTerminalAndRemainsPersisted()
    {
        var document = Document(704, 704);
        var ingestionEvent = Event(document);
        var record = OutboxMessageMapper.ToRecord(document, ingestionEvent);
        record.Payload = """{"unexpected":"synthetic"}""";
        await using (var insert = CreateContext())
        {
            insert.OutboxMessages.Add(record);
            await insert.SaveChangesAsync();
        }

        OutboxDispatchLease lease;
        await using (var reserve = CreateContext())
        {
            lease = (await new OutboxDispatchStore(reserve)
                .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None))!;
        }

        Assert.That(lease.PermanentFailureCode, Is.EqualTo(OutboxFailureCode.InvalidPayload));
        await using (var terminal = CreateContext())
        {
            Assert.That(await new OutboxDispatchStore(terminal).MarkTerminalAsync(
                lease, OutboxFailureCode.InvalidPayload, CancellationToken.None), Is.True);
        }

        await using var verify = CreateContext();
        var persisted = await verify.OutboxMessages.SingleAsync(x => x.EventId == lease.EventId);
        Assert.Multiple(() =>
        {
            Assert.That(persisted.TerminalAtUtcTicks, Is.Not.Null);
            Assert.That(persisted.LastFailureCode, Is.EqualTo((short)OutboxFailureCode.InvalidPayload));
            using var payload = System.Text.Json.JsonDocument.Parse(persisted.Payload);
            Assert.That(payload.RootElement.GetProperty("unexpected").GetString(), Is.EqualTo("synthetic"));
            Assert.That(persisted.ProcessedAtUtcTicks, Is.Null);
            Assert.That(persisted.LeaseId, Is.Null);
        });
        Assert.That(await new OutboxDispatchStore(verify)
            .ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task Migration_PreservesExistingPendingAndPublishedOutboxRows()
    {
        await using var context = CreateContext();
        const string initialMigration = "20261221235743_InitialFiscalDocumentsSchema";
        await context.Database.MigrateAsync(initialMigration);

        var pendingEventId = Guid.NewGuid();
        var publishedEventId = Guid.NewGuid();
        var pendingDocumentId = Guid.NewGuid();
        var publishedDocumentId = Guid.NewGuid();
        const long occurredAt = 638712864000000000;
        const long processedAt = 638712864010000000;
        var pendingPayload =
            $$"""{"eventId":"{{pendingEventId}}","documentId":"{{pendingDocumentId}}","documentType":1,"occurredAt":"2025-01-01T00:00:00+00:00","eventVersion":1}""";
        var publishedPayload =
            $$"""{"eventId":"{{publishedEventId}}","documentId":"{{publishedDocumentId}}","documentType":2,"occurredAt":"2025-01-01T00:00:00+00:00","eventVersion":1}""";

        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO outbox_messages
                (event_id, document_id, event_type, event_version, occurred_at_utc_ticks, payload, processed_at_utc_ticks)
            VALUES
                ({pendingEventId}, {pendingDocumentId}, 'fiscal_document_ingested', 1, {occurredAt},
                    {pendingPayload}::jsonb, NULL),
                ({publishedEventId}, {publishedDocumentId}, 'fiscal_document_ingested', 1, {occurredAt},
                    {publishedPayload}::jsonb, {processedAt})
            """);

        await context.Database.MigrateAsync();
        var pending = await context.OutboxMessages.AsNoTracking().SingleAsync(x => x.EventId == pendingEventId);
        var published = await context.OutboxMessages.AsNoTracking().SingleAsync(x => x.EventId == publishedEventId);
        using var pendingPayloadJson = System.Text.Json.JsonDocument.Parse(pending.Payload);
        using var publishedPayloadJson = System.Text.Json.JsonDocument.Parse(published.Payload);

        Assert.Multiple(() =>
        {
            Assert.That(pending.EventType, Is.EqualTo("fiscal_document_ingested"));
            Assert.That(pending.EventVersion, Is.EqualTo(1));
            Assert.That(pending.OccurredAtUtcTicks, Is.EqualTo(occurredAt));
            Assert.That(pending.DocumentId, Is.EqualTo(pendingDocumentId));
            Assert.That(pending.AttemptCount, Is.Zero);
            Assert.That(pending.NextAttemptUtcTicks, Is.EqualTo(1));
            Assert.That(pending.LeaseId, Is.Null);
            Assert.That(pending.LeaseExpiresAtUtcTicks, Is.Null);
            Assert.That(pending.ProcessedAtUtcTicks, Is.Null);
            Assert.That(pendingPayloadJson.RootElement.GetProperty("eventId").GetGuid(), Is.EqualTo(pendingEventId));
            Assert.That(pendingPayloadJson.RootElement.GetProperty("documentId").GetGuid(), Is.EqualTo(pendingDocumentId));
            Assert.That(pendingPayloadJson.RootElement.GetProperty("documentType").GetInt32(), Is.EqualTo(1));
            Assert.That(pendingPayloadJson.RootElement.GetProperty("occurredAt").GetDateTimeOffset().UtcTicks,
                Is.EqualTo(occurredAt));
            Assert.That(pendingPayloadJson.RootElement.GetProperty("eventVersion").GetInt32(), Is.EqualTo(1));

            Assert.That(published.EventType, Is.EqualTo("fiscal_document_ingested"));
            Assert.That(published.EventVersion, Is.EqualTo(1));
            Assert.That(published.OccurredAtUtcTicks, Is.EqualTo(occurredAt));
            Assert.That(published.DocumentId, Is.EqualTo(publishedDocumentId));
            Assert.That(published.AttemptCount, Is.Zero);
            Assert.That(published.NextAttemptUtcTicks, Is.Null);
            Assert.That(published.ProcessedAtUtcTicks, Is.EqualTo(processedAt));
            Assert.That(published.LeaseId, Is.Null);
            Assert.That(published.LeaseExpiresAtUtcTicks, Is.Null);
            Assert.That(publishedPayloadJson.RootElement.GetProperty("eventId").GetGuid(), Is.EqualTo(publishedEventId));
            Assert.That(publishedPayloadJson.RootElement.GetProperty("documentId").GetGuid(), Is.EqualTo(publishedDocumentId));
            Assert.That(publishedPayloadJson.RootElement.GetProperty("documentType").GetInt32(), Is.EqualTo(2));
            Assert.That(publishedPayloadJson.RootElement.GetProperty("occurredAt").GetDateTimeOffset().UtcTicks,
                Is.EqualTo(occurredAt));
            Assert.That(publishedPayloadJson.RootElement.GetProperty("eventVersion").GetInt32(), Is.EqualTo(1));
        });

        var dispatchStore = new OutboxDispatchStore(context);
        var eligible = await dispatchStore.ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.That(eligible?.EventId, Is.EqualTo(pendingEventId));
        Assert.That(await dispatchStore.ReserveNextAsync(TimeSpan.FromMinutes(1), CancellationToken.None), Is.Null);
    }

    private async Task CreateOutboxEvent(FiscalDocuments.Domain.Entities.FiscalDocument document)
    {
        await using var context = CreateContext();
        Assert.That((await Create(context, document)).Status, Is.EqualTo(IngestionWriteStatus.Created));
    }

    private async Task<Guid> GetOutboxEventId(Guid documentId)
    {
        await using var context = CreateContext();
        return await context.OutboxMessages.AsNoTracking()
            .Where(x => x.DocumentId == documentId)
            .Select(x => x.EventId)
            .SingleAsync();
    }
}

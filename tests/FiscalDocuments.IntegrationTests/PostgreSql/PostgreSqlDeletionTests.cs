using System.Transactions;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Infrastructure.Persistence.Models;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task Delete_PreservesAuditsAndProcessedEventsAndAllowsReingestion()
    {
        var original = Document(1, 1);
        var other = Document(2, 2);
        var originalEvent = Event(original);
        await using var context = CreateContext();
        await Create(context, original, ingestionEvent: originalEvent);
        await Create(context, other);
        var store = new FiscalDocumentAdministrativeStore(context);
        var loaded = (await store.GetForChangeAsync(original.Id, CancellationToken.None))!;
        loaded.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-updated", Created), Created.AddTicks(1));
        var audit = Audit(original.Id, Created.AddTicks(1));
        var update = await store.UpdateAsync(loaded.Document, loaded.Version, audit, CancellationToken.None);
        var processedId = Guid.NewGuid();
        context.OutboxMessages.Add(new OutboxMessageRecord
        {
            EventId = processedId,
            DocumentId = original.Id,
            EventType = "synthetic",
            EventVersion = 1,
            OccurredAtUtcTicks = Created.UtcTicks,
            ProcessedAtUtcTicks = Created.AddTicks(2).UtcTicks,
            Payload = "{}"
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var deleted = await store.DeleteAsync(original.Id, update.Version!, CancellationToken.None);
        var replacement = Document(1, 1);
        var reingested = await Create(context, replacement);
        await using var verify = CreateContext();
        var records = await verify.FiscalDocuments.ToListAsync();
        var messages = await verify.OutboxMessages.ToListAsync();

        Assert.That(deleted, Is.EqualTo(AdministrativeWriteStatus.Succeeded));
        Assert.That(reingested.Status, Is.EqualTo(IngestionWriteStatus.Created));
        Assert.That(replacement.Id, Is.Not.EqualTo(original.Id));
        Assert.That(records.Select(x => x.Id), Is.EquivalentTo(new[] { other.Id, replacement.Id }));
        Assert.That(records.Single(x => x.Id == replacement.Id).Version.ToString("D"), Is.Not.EqualTo(update.Version));
        Assert.That(records.Single(x => x.Id == replacement.Id).Version.ToString("D"), Is.Not.EqualTo(loaded.Version));
        Assert.That(await verify.FiscalDocumentContents.AnyAsync(x => x.DocumentId == original.Id), Is.False);
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.EqualTo(2));
        Assert.That(messages.Count, Is.EqualTo(3));
        Assert.That(messages.Count(x => x.DocumentId == original.Id), Is.EqualTo(1));
        Assert.That(messages.Single(x => x.DocumentId == original.Id).EventId, Is.EqualTo(processedId));
        Assert.That(messages.Count(x => x.DocumentId == replacement.Id), Is.EqualTo(1));
        Assert.That(messages.Single(x => x.DocumentId == replacement.Id).EventId, Is.Not.EqualTo(originalEvent.EventId));
        Assert.That((await verify.AdministrativeAudits.SingleAsync()).DocumentId, Is.EqualTo(original.Id));
        Assert.That(await new FiscalDocumentReadStore(verify).GetByIdAsync(original.Id, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task Delete_StaleInvalidAndMissingVersionsDoNotChangeRelatedRecords()
    {
        var document = Document(1, 1);
        await using var context = CreateContext();
        await Create(context, document);
        var store = new FiscalDocumentAdministrativeStore(context);
        var version = (await store.GetForChangeAsync(document.Id, CancellationToken.None))!.Version;

        var stale = await store.DeleteAsync(document.Id, Guid.NewGuid().ToString("D"), CancellationToken.None);
        var invalid = await store.DeleteAsync(document.Id, "INVALID", CancellationToken.None);
        var nonCanonical = await store.DeleteAsync(document.Id, $"{{{version}}}", CancellationToken.None);
        var missing = await store.DeleteAsync(Guid.NewGuid(), Guid.NewGuid().ToString("D"), CancellationToken.None);

        Assert.That(stale, Is.EqualTo(AdministrativeWriteStatus.ConcurrencyConflict));
        Assert.That(invalid, Is.EqualTo(AdministrativeWriteStatus.ConcurrencyConflict));
        Assert.That(nonCanonical, Is.EqualTo(AdministrativeWriteStatus.ConcurrencyConflict));
        Assert.That(missing, Is.EqualTo(AdministrativeWriteStatus.NotFound));
        Assert.That(await context.FiscalDocuments.CountAsync(), Is.EqualTo(1));
        Assert.That(await context.FiscalDocumentContents.CountAsync(), Is.EqualTo(1));
        Assert.That(await context.OutboxMessages.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Delete_OutboxFailureRollsBackDocumentAndContent()
    {
        var document = Document(1, 1);
        await using var context = CreateContext();
        await Create(context, document);
        var store = new FiscalDocumentAdministrativeStore(context);
        var version = (await store.GetForChangeAsync(document.Id, CancellationToken.None))!.Version;
        await context.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION fiscal_test_reject_outbox_delete() RETURNS trigger
            LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'synthetic failure' USING ERRCODE = 'P0001'; END; $$;
            CREATE TRIGGER fiscal_test_reject_outbox_delete
            BEFORE DELETE ON outbox_messages FOR EACH ROW
            EXECUTE FUNCTION fiscal_test_reject_outbox_delete();
            """);
        try
        {
            var failure = Assert.ThrowsAsync<PostgresException>(async () =>
                await store.DeleteAsync(document.Id, version, CancellationToken.None));
            Assert.That(failure!.SqlState, Is.EqualTo(PostgresErrorCodes.RaiseException));
            await using var verify = CreateContext();
            Assert.That(await verify.FiscalDocuments.CountAsync(), Is.EqualTo(1));
            Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.EqualTo(1));
            Assert.That(await verify.OutboxMessages.CountAsync(), Is.EqualTo(1));
        }
        finally
        {
            await context.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER fiscal_test_reject_outbox_delete ON outbox_messages;
                DROP FUNCTION fiscal_test_reject_outbox_delete();
                """);
        }
    }

    [Test]
    public async Task StoreGuard_RejectsPendingChangesAndExistingTransactions()
    {
        var document = Document(1, 1);
        await using var context = CreateContext();
        var unrelated = Document(2, 2);
        context.FiscalDocuments.Add(FiscalDocuments.Infrastructure.Persistence.Mapping.FiscalDocumentMapper
            .ToRecord(unrelated, Guid.NewGuid()));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await Create(context, document));
        Assert.That(context.ChangeTracker.Entries().Single().State, Is.EqualTo(EntityState.Added));
        context.ChangeTracker.Clear();

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            Assert.ThrowsAsync<InvalidOperationException>(async () => await Create(context, document));
        }

        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.ThrowsAsync<InvalidOperationException>(async () => await Create(context, document));
        }

        Assert.That((await Create(context, document)).Status, Is.EqualTo(IngestionWriteStatus.Created));
    }
}

using System.Data.Common;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents.Update;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task Update_PersistsOnlyAdministrativeFieldsAndAudit()
    {
        var document = Document(1, 1, recipient: "recipient", state: "SP", amount: 10m, description: "before");
        var bytes = new byte[] { 1, 2, 3 };
        await using var context = CreateContext();
        await Create(context, document, bytes);
        var store = new FiscalDocumentAdministrativeStore(context);
        var loaded = (await store.GetForChangeAsync(document.Id, CancellationToken.None))!;
        var changedAt = Created.AddTicks(3);
        loaded.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-new", Created.AddTicks(9)), changedAt);
        var audit = Audit(loaded.Document.Id, changedAt);

        var result = await store.UpdateAsync(loaded.Document, loaded.Version, audit, CancellationToken.None);
        await using var verify = CreateContext();
        var record = await verify.FiscalDocuments.SingleAsync();
        var savedAudit = await verify.AdministrativeAudits.SingleAsync();
        var details = await new FiscalDocumentReadStore(verify).GetByIdAsync(document.Id, CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AdministrativeWriteStatus.Succeeded));
        Assert.That(result.Version, Is.Not.EqualTo(loaded.Version));
        Assert.That(record.Id, Is.EqualTo(document.Id));
        Assert.That(record.FiscalIdentity, Is.EqualTo(document.Identity.CanonicalValue));
        Assert.That(record.ContentHash, Is.EqualTo(document.ContentHash.HexValue));
        Assert.That(record.DocumentType, Is.EqualTo((int)document.Type));
        Assert.That(record.CreatedAtUtcTicks, Is.EqualTo(document.CreatedAt.UtcTicks));
        Assert.That(record.IssuerTaxId, Is.EqualTo("synthetic-new"));
        Assert.That(record.RecipientTaxId, Is.Null);
        Assert.That(record.StateCode, Is.Null);
        Assert.That(record.TotalAmount, Is.Null);
        Assert.That(record.Description, Is.Null);
        Assert.That(record.UpdatedAtUtcTicks, Is.EqualTo(changedAt.UtcTicks));
        Assert.That((await verify.FiscalDocumentContents.SingleAsync()).OriginalContent, Is.EqualTo(bytes));
        Assert.That(savedAudit.AuditId, Is.EqualTo(audit.AuditId));
        Assert.That(savedAudit.DocumentId, Is.EqualTo(document.Id));
        Assert.That(savedAudit.ChangedBy, Is.EqualTo(audit.ChangedBy));
        Assert.That(savedAudit.ChangedAtUtcTicks, Is.EqualTo(changedAt.UtcTicks));
        Assert.That(savedAudit.Reason, Is.EqualTo(audit.Reason));
        Assert.That(savedAudit.ChangedFields, Is.EqualTo(audit.ChangedFields.Select(x => (int)x)));
        Assert.That(details!.Version, Is.EqualTo(result.Version));
        Assert.That(details.IssuerTaxId, Is.EqualTo("synthetic-new"));
    }

    [Test]
    public async Task Update_NoChangeAndInvalidActorDoNotWrite()
    {
        var document = Document(1, 1);
        await using var context = CreateContext();
        await Create(context, document);
        var store = new FiscalDocumentAdministrativeStore(context);
        var original = (await store.GetForChangeAsync(document.Id, CancellationToken.None))!;
        var command = new UpdateFiscalDocumentCommand(document.Id, original.Version, document.IssuerTaxId,
            document.IssuedAt, document.RecipientTaxId, document.StateCode, document.TotalAmount,
            document.Description, "synthetic-reason");

        var unchanged = await new UpdateFiscalDocumentCommandHandler(store, new Actor("synthetic-actor"),
            TimeProvider.System).Handle(command, CancellationToken.None);
        var invalid = await new UpdateFiscalDocumentCommandHandler(store, new Actor(null),
            TimeProvider.System).Handle(command, CancellationToken.None);
        await using var verify = CreateContext();
        var after = (await new FiscalDocumentAdministrativeStore(verify)
            .GetForChangeAsync(document.Id, CancellationToken.None))!;

        Assert.That(unchanged.Value.Changed, Is.False);
        Assert.That(invalid.Error, Is.EqualTo(ApplicationError.UnauthorizedAdministrativeOperation));
        Assert.That(after.Version, Is.EqualTo(original.Version));
        Assert.That(after.Document.UpdatedAt, Is.Null);
        Assert.That(await verify.AdministrativeAudits.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Update_StaleInvalidAndMissingVersionsDoNotPersistAudit()
    {
        var document = Document(1, 1);
        await using var context = CreateContext();
        await Create(context, document);
        var store = new FiscalDocumentAdministrativeStore(context);
        var loaded = (await store.GetForChangeAsync(document.Id, CancellationToken.None))!;
        loaded.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-new", Created), Created.AddTicks(1));
        var audit = Audit(document.Id, Created.AddTicks(1));

        var stale = await store.UpdateAsync(loaded.Document, Guid.NewGuid().ToString("D"), audit, CancellationToken.None);
        var invalid = await store.UpdateAsync(loaded.Document, "INVALID", audit, CancellationToken.None);
        var nonCanonical = await store.UpdateAsync(loaded.Document, $"{{{loaded.Version}}}", audit, CancellationToken.None);
        var missingDocument = Document(2, 2);
        missingDocument.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-new", Created), Created.AddTicks(1));
        var missing = await store.UpdateAsync(missingDocument, loaded.Version,
            Audit(missingDocument.Id, Created.AddTicks(1)), CancellationToken.None);

        Assert.That(stale.Status, Is.EqualTo(AdministrativeWriteStatus.ConcurrencyConflict));
        Assert.That(invalid.Status, Is.EqualTo(AdministrativeWriteStatus.ConcurrencyConflict));
        Assert.That(nonCanonical.Status, Is.EqualTo(AdministrativeWriteStatus.ConcurrencyConflict));
        Assert.That(missing.Status, Is.EqualTo(AdministrativeWriteStatus.NotFound));
        Assert.That(context.ChangeTracker.Entries(), Is.Empty);
        Assert.That(await context.AdministrativeAudits.CountAsync(), Is.Zero);
        var retry = await store.UpdateAsync(loaded.Document, loaded.Version, audit, CancellationToken.None);
        Assert.That(retry.Status, Is.EqualTo(AdministrativeWriteStatus.Succeeded));
        Assert.That(await context.AdministrativeAudits.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Update_AuditConstraintFailureRollsBackDocumentAndVersion()
    {
        var document = Document(1, 1);
        await using var context = CreateContext();
        await Create(context, document);
        var store = new FiscalDocumentAdministrativeStore(context);
        var loaded = (await store.GetForChangeAsync(document.Id, CancellationToken.None))!;
        var invalidAudit = Audit(document.Id, Created.AddTicks(1)) with { Reason = new string('x', 501) };
        loaded.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-new", Created), Created.AddTicks(1));

        var failure = Assert.ThrowsAsync<DbUpdateException>(async () =>
            await store.UpdateAsync(loaded.Document, loaded.Version, invalidAudit, CancellationToken.None));
        AssertPostgresFailure(failure, PostgresErrorCodes.StringDataRightTruncation);
        Assert.That(context.ChangeTracker.Entries(), Is.Empty);
        await using var verify = CreateContext();
        var current = (await new FiscalDocumentAdministrativeStore(verify)
            .GetForChangeAsync(document.Id, CancellationToken.None))!;
        Assert.That(current.Version, Is.EqualTo(loaded.Version));
        Assert.That(current.Document.IssuerTaxId, Is.EqualTo(document.IssuerTaxId));
        Assert.That(current.Document.UpdatedAt, Is.Null);
        Assert.That(await verify.AdministrativeAudits.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Update_ConcurrentWritersUsingSameVersionPersistOnlyOneAudit()
    {
        var document = Document(1, 1);
        await using var seed = CreateContext();
        await Create(seed, document);
        var barrier = new SaveChangesBarrier();
        await using var leftContext = CreateContext(barrier);
        await using var rightContext = CreateContext(barrier);
        var left = new FiscalDocumentAdministrativeStore(leftContext);
        var right = new FiscalDocumentAdministrativeStore(rightContext);
        var first = (await left.GetForChangeAsync(document.Id, CancellationToken.None))!;
        var second = (await right.GetForChangeAsync(document.Id, CancellationToken.None))!;
        first.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-left", Created), Created.AddTicks(1));
        second.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-right", Created), Created.AddTicks(2));

        var results = await Task.WhenAll(
            left.UpdateAsync(first.Document, first.Version, Audit(document.Id, Created.AddTicks(1)), CancellationToken.None),
            right.UpdateAsync(second.Document, second.Version, Audit(document.Id, Created.AddTicks(2)), CancellationToken.None));
        await using var verify = CreateContext();
        var current = (await new FiscalDocumentAdministrativeStore(verify)
            .GetForChangeAsync(document.Id, CancellationToken.None))!;

        Assert.That(results.Select(x => x.Status), Is.EquivalentTo(new[]
            { AdministrativeWriteStatus.Succeeded, AdministrativeWriteStatus.ConcurrencyConflict }));
        Assert.That(current.Version, Is.Not.EqualTo(first.Version));
        Assert.That(current.Version, Is.EqualTo(results.Single(x => x.Status == AdministrativeWriteStatus.Succeeded).Version));
        Assert.That(current.Document.IssuerTaxId, Is.AnyOf("synthetic-left", "synthetic-right"));
        var audit = await verify.AdministrativeAudits.SingleAsync();
        Assert.That(audit.ChangedAtUtcTicks, Is.EqualTo(current.Document.UpdatedAt!.Value.UtcTicks));
        Assert.That(leftContext.ChangeTracker.Entries(), Is.Empty);
        Assert.That(rightContext.ChangeTracker.Entries(), Is.Empty);
    }

    [Test]
    public async Task Delete_ConcurrentOperationsWithSameVersionDeleteOnlyOnce()
    {
        var document = Document(1, 1);
        await using var seed = CreateContext();
        await Create(seed, document);
        var version = (await new FiscalDocumentAdministrativeStore(seed)
            .GetForChangeAsync(document.Id, CancellationToken.None))!.Version;
        var barrier = new WriteCommandBarrier();
        await using var left = CreateContext(barrier);
        await using var right = CreateContext(barrier);

        var results = await Task.WhenAll(
            new FiscalDocumentAdministrativeStore(left).DeleteAsync(document.Id, version, CancellationToken.None),
            new FiscalDocumentAdministrativeStore(right).DeleteAsync(document.Id, version, CancellationToken.None));
        await using var verify = CreateContext();
        Assert.That(results, Is.EquivalentTo(new[]
            { AdministrativeWriteStatus.Succeeded, AdministrativeWriteStatus.NotFound }));
        Assert.That(await verify.FiscalDocuments.CountAsync(), Is.Zero);
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.Zero);
        Assert.That(await verify.OutboxMessages.CountAsync(), Is.Zero);
        Assert.That(await verify.AdministrativeAudits.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task UpdateAndDelete_ConcurrentWritesCannotResurrectDocumentOrLoseUpdate()
    {
        var document = Document(1, 1);
        await using var seed = CreateContext();
        await Create(seed, document);
        var barrier = new WriteCommandBarrier();
        await using var updateContext = CreateContext(barrier);
        await using var deleteContext = CreateContext(barrier);
        var updater = new FiscalDocumentAdministrativeStore(updateContext);
        var deleter = new FiscalDocumentAdministrativeStore(deleteContext);
        var loaded = (await updater.GetForChangeAsync(document.Id, CancellationToken.None))!;
        loaded.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("synthetic-new", Created), Created.AddTicks(1));

        var updateTask = updater.UpdateAsync(loaded.Document, loaded.Version,
            Audit(document.Id, Created.AddTicks(1)), CancellationToken.None);
        var deleteTask = deleter.DeleteAsync(document.Id, loaded.Version, CancellationToken.None);
        await Task.WhenAll(updateTask, deleteTask);
        await using var verify = CreateContext();
        var exists = await verify.FiscalDocuments.AnyAsync(x => x.Id == document.Id);
        var audits = await verify.AdministrativeAudits.CountAsync();
        var events = await verify.OutboxMessages.CountAsync();

        if (updateTask.Result.Status == AdministrativeWriteStatus.Succeeded)
        {
            Assert.That(deleteTask.Result, Is.EqualTo(AdministrativeWriteStatus.ConcurrencyConflict));
            Assert.That(exists, Is.True);
            Assert.That(audits, Is.EqualTo(1));
            Assert.That(events, Is.EqualTo(1));
        }
        else
        {
            Assert.That(updateTask.Result.Status, Is.EqualTo(AdministrativeWriteStatus.NotFound));
            Assert.That(deleteTask.Result, Is.EqualTo(AdministrativeWriteStatus.Succeeded));
            Assert.That(exists, Is.False);
            Assert.That(audits, Is.Zero);
            Assert.That(events, Is.Zero);
        }
    }

    private static AdministrativeAudit Audit(Guid id, DateTimeOffset at) =>
        new(Guid.NewGuid(), id, "synthetic-actor", at, [AdministrativeField.IssuerTaxId], "synthetic-reason");

    private sealed record Actor(string? ActorId) : ICurrentActor;

    private sealed class WriteCommandBarrier : DbCommandInterceptor
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await WaitForWrite(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            await WaitForWrite(command, cancellationToken);
            return result;
        }

        private async Task WaitForWrite(DbCommand command, CancellationToken cancellationToken)
        {
            if (!command.CommandText.Contains("UPDATE fiscal_documents", StringComparison.OrdinalIgnoreCase)
                && !command.CommandText.Contains("DELETE FROM fiscal_documents", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Interlocked.Increment(ref arrived) == 2)
            {
                ready.TrySetResult();
            }

            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
    }
}

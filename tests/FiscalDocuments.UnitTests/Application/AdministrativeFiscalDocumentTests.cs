using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents.Delete;
using FiscalDocuments.Application.Documents.Update;

namespace FiscalDocuments.UnitTests.Application;

[TestFixture]
public sealed class AdministrativeFiscalDocumentTests
{
    [Test]
    public async Task Update_ChangedData_PersistsAuditAndPreservesOriginalIdentity()
    {
        var document = TestData.Document();
        var identity = document.Identity;
        var hash = document.ContentHash;
        var store = new AdministrativeStoreStub { Stored = new(document, "v1") };
        using var cts = new CancellationTokenSource();

        var result = await Update(store).Handle(TestData.Request(document.Id), cts.Token);

        Assert.That(result.Value.Changed, Is.True);
        Assert.That(document.Identity, Is.SameAs(identity));
        Assert.That(document.ContentHash, Is.SameAs(hash));
        Assert.That(document.CreatedAt, Is.EqualTo(TestData.Created));
        Assert.That(store.UpdateCalls, Is.EqualTo(1));
        Assert.That(store.Audit!.ChangedFields, Is.EqualTo(new[] { AdministrativeField.IssuerTaxId }));
        Assert.That(store.Audit.ChangedBy, Is.EqualTo("actor-1"));
        Assert.That(store.Audit.Reason, Is.EqualTo("corrected"));
        Assert.That(store.Audit.ChangedAt, Is.EqualTo(TestData.Now));
        Assert.That(store.ExpectedVersion, Is.EqualTo("v1"));
        Assert.That(result.Value.Document.Version, Is.EqualTo("v2"));
        Assert.That(store.LastToken, Is.EqualTo(cts.Token));
    }

    [Test]
    public async Task Update_OffsetChangeForSameInstant_IsAudited()
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v1") };
        var request = new UpdateFiscalDocumentCommand(
            document.Id, "v1", document.IssuerTaxId, document.IssuedAt.ToOffset(TimeSpan.Zero),
            document.RecipientTaxId, document.StateCode, document.TotalAmount, document.Description, "reason");

        var result = await Update(store).Handle(request, CancellationToken.None);

        Assert.That(result.Value.Changed, Is.True);
        Assert.That(store.Audit!.ChangedFields, Is.EqualTo(new[] { AdministrativeField.IssuedAt }));
    }

    [Test]
    public async Task Update_NoChanges_DoesNotWriteOrAudit()
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v1") };
        var request = new UpdateFiscalDocumentCommand(
            document.Id, "v1", document.IssuerTaxId, document.IssuedAt, document.RecipientTaxId,
            document.StateCode, document.TotalAmount, document.Description, "reason");

        var result = await Update(store).Handle(request, CancellationToken.None);

        Assert.That(result.Value.Changed, Is.False);
        Assert.That(store.UpdateCalls, Is.Zero);
        Assert.That(document.UpdatedAt, Is.Null);
        Assert.That(store.Audit, Is.Null);
    }

    [Test]
    public async Task Update_AllEditableFields_AuditsEveryChangedField()
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v1") };
        var request = new UpdateFiscalDocumentCommand(
            document.Id, "v1", "SYN-NEW", TestData.Issued.AddDays(1), null, "RJ", null, null, "reason");

        var result = await Update(store).Handle(request, CancellationToken.None);

        Assert.That(result.Value.Changed, Is.True);
        Assert.That(store.Audit!.ChangedFields, Is.EquivalentTo(new[]
        {
            AdministrativeField.IssuerTaxId, AdministrativeField.RecipientTaxId,
            AdministrativeField.StateCode, AdministrativeField.IssuedAt,
            AdministrativeField.TotalAmount, AdministrativeField.Description
        }));
        Assert.That(document.RecipientTaxId, Is.Null);
        Assert.That(document.TotalAmount, Is.Null);
        Assert.That(document.Description, Is.Null);
    }

    [Test]
    public async Task Update_StaleClientVersion_ReturnsConflictBeforeMutation()
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v2") };

        var result = await Update(store).Handle(TestData.Request(document.Id), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(ApplicationError.ConcurrencyConflict));
        Assert.That(store.UpdateCalls, Is.Zero);
        Assert.That(document.IssuerTaxId, Is.EqualTo("SYN-001"));
    }

    [Test]
    public async Task Update_InvalidInputs_DoNotLoadDocument()
    {
        var store = new AdministrativeStoreStub();
        var useCase = Update(store);
        var id = Guid.NewGuid();
        var invalid = new[]
        {
            TestData.Request(Guid.Empty),
            TestData.Request(id) with { IssuerTaxId = "" },
            TestData.Request(id) with { StateCode = "ZZ" },
            TestData.Request(id) with { Reason = null },
            TestData.Request(id) with { Reason = "  " },
            TestData.Request(id) with { Reason = new string('x', 501) }
        };

        foreach (var request in invalid)
        {
            var result = await useCase.Handle(request, CancellationToken.None);
            Assert.That(result.Error, Is.EqualTo(ApplicationError.InvalidInput));
        }

        Assert.That(store.LoadCalls, Is.Zero);
    }

    [Test]
    public async Task Update_MissingActor_IsUnauthorized()
    {
        var store = new AdministrativeStoreStub();
        var useCase = new UpdateFiscalDocumentCommandHandler(store, new TestActor(null), new FixedTimeProvider(TestData.Now));

        var result = await useCase.Handle(TestData.Request(Guid.NewGuid()), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(ApplicationError.UnauthorizedAdministrativeOperation));
        Assert.That(store.LoadCalls, Is.Zero);
    }

    [Test]
    public async Task AdministrativeOperations_InvalidText_IsRejectedBeforePersistence()
    {
        var store = new AdministrativeStoreStub();
        var invalidActor = new TestActor("actor\0id");
        var clock = new FixedTimeProvider(TestData.Now);
        var update = new UpdateFiscalDocumentCommandHandler(store, invalidActor, clock);
        var delete = new DeleteFiscalDocumentCommandHandler(store, invalidActor);

        var invalidUpdate = await update.Handle(TestData.Request(Guid.NewGuid()), CancellationToken.None);
        var invalidDelete = await delete.Handle(new DeleteFiscalDocumentCommand(Guid.NewGuid(), "v1"), CancellationToken.None);
        var invalidReason = await Update(store).Handle(TestData.Request(Guid.NewGuid()) with { Reason = "bad\ud800" }, CancellationToken.None);

        Assert.That(invalidUpdate.Error, Is.EqualTo(ApplicationError.UnauthorizedAdministrativeOperation));
        Assert.That(invalidDelete.Error, Is.EqualTo(ApplicationError.UnauthorizedAdministrativeOperation));
        Assert.That(invalidReason.Error, Is.EqualTo(ApplicationError.InvalidInput));
        Assert.That(store.LoadCalls, Is.Zero);
    }

    [Test]
    public async Task AdministrativeOperations_MalformedActorAndNullReason_AreRejected()
    {
        var store = new AdministrativeStoreStub();
        var delete = new DeleteFiscalDocumentCommandHandler(store, new TestActor("\ud800"));

        var invalidActor = await delete.Handle(new DeleteFiscalDocumentCommand(Guid.NewGuid(), "v1"), CancellationToken.None);
        var invalidReason = await Update(store).Handle(TestData.Request(Guid.NewGuid()) with { Reason = "bad\0reason" }, CancellationToken.None);

        Assert.That(invalidActor.Error, Is.EqualTo(ApplicationError.UnauthorizedAdministrativeOperation));
        Assert.That(invalidReason.Error, Is.EqualTo(ApplicationError.InvalidInput));
        Assert.That(store.LoadCalls, Is.Zero);
    }

    [Test]
    public async Task Update_NotFound_ReturnsExplicitError()
    {
        var result = await Update(new AdministrativeStoreStub())
            .Handle(TestData.Request(Guid.NewGuid()), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(ApplicationError.DocumentNotFound));
    }

    [TestCase(AdministrativeWriteStatus.NotFound, ApplicationError.DocumentNotFound)]
    [TestCase(AdministrativeWriteStatus.ConcurrencyConflict, ApplicationError.ConcurrencyConflict)]
    public async Task Update_StoreRejectsWrite_DoesNotReportSuccess(
        AdministrativeWriteStatus status, ApplicationError expected)
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v1"), UpdateStatus = status };

        var result = await Update(store).Handle(TestData.Request(document.Id), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(expected));
    }

    [Test]
    public async Task Update_NonIncreasingClock_ReturnsExplicitErrorWithoutWriting()
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v1") };
        var useCase = new UpdateFiscalDocumentCommandHandler(store, new TestActor("actor"), new FixedTimeProvider(TestData.Created));

        var result = await useCase.Handle(TestData.Request(document.Id), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(ApplicationError.TimestampNotIncreasing));
        Assert.That(store.UpdateCalls, Is.Zero);
        Assert.That(document.IssuerTaxId, Is.EqualTo("SYN-001"));
    }

    [Test]
    public async Task Delete_ExistingDocument_ForwardsIdVersionAndCancellation()
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v1") };
        using var cts = new CancellationTokenSource();

        var result = await Delete(store).Handle(new DeleteFiscalDocumentCommand(document.Id, "v1"), cts.Token);

        Assert.That(result.Value.DocumentId, Is.EqualTo(document.Id));
        Assert.That(store.DeleteCalls, Is.EqualTo(1));
        Assert.That(store.DeletedDocumentId, Is.EqualTo(document.Id));
        Assert.That(store.ExpectedVersion, Is.EqualTo("v1"));
        Assert.That(store.LastToken, Is.EqualTo(cts.Token));
    }

    [Test]
    public async Task Delete_InvalidIdVersionOrActor_DoesNotLoad()
    {
        var store = new AdministrativeStoreStub();
        var empty = await Delete(store).Handle(new DeleteFiscalDocumentCommand(Guid.Empty, "v1"), CancellationToken.None);
        var missingVersion = await Delete(store).Handle(new DeleteFiscalDocumentCommand(Guid.NewGuid(), " "), CancellationToken.None);
        var unauthorized = await new DeleteFiscalDocumentCommandHandler(
            store, new TestActor(null))
            .Handle(new DeleteFiscalDocumentCommand(Guid.NewGuid(), "v1"), CancellationToken.None);
        var whitespaceActor = await new DeleteFiscalDocumentCommandHandler(store, new TestActor("  "))
            .Handle(new DeleteFiscalDocumentCommand(Guid.NewGuid(), "v1"), CancellationToken.None);

        Assert.That(empty.Error, Is.EqualTo(ApplicationError.InvalidInput));
        Assert.That(missingVersion.Error, Is.EqualTo(ApplicationError.InvalidInput));
        Assert.That(unauthorized.Error, Is.EqualTo(ApplicationError.UnauthorizedAdministrativeOperation));
        Assert.That(whitespaceActor.Error, Is.EqualTo(ApplicationError.UnauthorizedAdministrativeOperation));
        Assert.That(store.LoadCalls, Is.Zero);
    }

    [Test]
    public async Task Delete_UnknownDocument_ReturnsNotFound()
    {
        var result = await Delete(new AdministrativeStoreStub()).Handle(new DeleteFiscalDocumentCommand(Guid.NewGuid(), "v1"), CancellationToken.None);
        Assert.That(result.Error, Is.EqualTo(ApplicationError.DocumentNotFound));
    }

    [Test]
    public async Task Delete_StaleClientVersion_ReturnsConflictBeforeDelete()
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v2") };

        var result = await Delete(store).Handle(new DeleteFiscalDocumentCommand(document.Id, "v1"), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(ApplicationError.ConcurrencyConflict));
        Assert.That(store.DeleteCalls, Is.Zero);
    }

    [TestCase(AdministrativeWriteStatus.NotFound, ApplicationError.DocumentNotFound)]
    [TestCase(AdministrativeWriteStatus.ConcurrencyConflict, ApplicationError.ConcurrencyConflict)]
    public async Task Delete_StoreRejectsWrite_DoesNotReportSuccess(
        AdministrativeWriteStatus status, ApplicationError expected)
    {
        var document = TestData.Document();
        var store = new AdministrativeStoreStub { Stored = new(document, "v1"), DeleteStatus = status };
        var result = await Delete(store).Handle(new DeleteFiscalDocumentCommand(document.Id, "v1"), CancellationToken.None);
        Assert.That(result.Error, Is.EqualTo(expected));
    }

    [Test]
    public void UpdateAndDelete_PreCancelled_PropagateCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var store = new AdministrativeStoreStub();

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await Update(store).Handle(TestData.Request(Guid.NewGuid()), cts.Token));
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await Delete(store).Handle(new DeleteFiscalDocumentCommand(Guid.NewGuid(), "v1"), cts.Token));
        Assert.That(store.LoadCalls, Is.Zero);
    }

    private static UpdateFiscalDocumentCommandHandler Update(AdministrativeStoreStub store) =>
        new(store, new TestActor("actor-1"), new FixedTimeProvider(TestData.Now));

    private static DeleteFiscalDocumentCommandHandler Delete(AdministrativeStoreStub store) =>
        new(store, new TestActor("actor-1"));
}

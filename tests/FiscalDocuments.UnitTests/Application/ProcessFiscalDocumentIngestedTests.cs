using System.Security.Cryptography;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.ProcessIngestedEvent;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.UnitTests.Application;

[TestFixture]
public sealed class ProcessFiscalDocumentIngestedTests
{
    private readonly byte[] originalBytes = [0x3c, 0x78, 0x2f, 0x3e];

    [Test]
    public async Task Handle_ParsesOriginalContentAndPersistsMinimalSummary()
    {
        var identity = TestData.Identity();
        var store = CreateStore(identity);
        var processor = new XmlProcessorStub();
        var ingestionEvent = Event();
        var handler = new ProcessFiscalDocumentIngestedCommandHandler(store, processor);
        using var cts = new CancellationTokenSource();

        var result = await handler.Handle(new ProcessFiscalDocumentIngestedCommand(ingestionEvent), cts.Token);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(FiscalDocumentEventProcessingStatus.Processed));
            Assert.That(processor.ReceivedBytes, Is.EqualTo(originalBytes));
            Assert.That(store.WrittenEvent, Is.EqualTo(ingestionEvent));
            Assert.That(store.WrittenSummary, Is.EqualTo(new FiscalDocumentProcessingSummary(
                FiscalDocumentType.NFe, TestData.Issued, 10m, "SP")));
            Assert.That(store.LastToken, Is.EqualTo(cts.Token));
        });
    }

    [Test]
    public async Task Handle_DeletedDocumentRecordsTerminalInboxOutcomeWithoutParsing()
    {
        var store = new EventProcessingStoreStub { WriteStatus = EventProcessingWriteStatus.DocumentDeleted };
        var processor = new XmlProcessorStub();

        var result = await new ProcessFiscalDocumentIngestedCommandHandler(store, processor)
            .Handle(new ProcessFiscalDocumentIngestedCommand(Event()), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(FiscalDocumentEventProcessingStatus.DocumentDeleted));
            Assert.That(store.WriteCalls, Is.EqualTo(1));
            Assert.That(store.WrittenSummary, Is.Null);
            Assert.That(processor.Calls, Is.Zero);
        });
    }

    [Test]
    public async Task Handle_ContentHashMismatchIsPermanentAndDoesNotPersistInbox()
    {
        var store = CreateStore(TestData.Identity(), ContentHash.Create(new string('f', 64)));
        var processor = new XmlProcessorStub();

        var result = await new ProcessFiscalDocumentIngestedCommandHandler(store, processor)
            .Handle(new ProcessFiscalDocumentIngestedCommand(Event()), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new FiscalDocumentEventProcessingResult(
                FiscalDocumentEventProcessingStatus.PermanentFailure,
                FiscalDocumentEventFailureCode.OriginalContentHashMismatch)));
            Assert.That(processor.Calls, Is.Zero);
            Assert.That(store.WriteCalls, Is.Zero);
        });
    }

    [TestCase(XmlProcessingError.InvalidXml, FiscalDocumentEventFailureCode.InvalidOriginalXml)]
    [TestCase(XmlProcessingError.UnsupportedDocumentType, FiscalDocumentEventFailureCode.UnsupportedOriginalDocument)]
    public async Task Handle_InvalidOriginalXmlIsPermanent(
        XmlProcessingError processingError,
        FiscalDocumentEventFailureCode expectedFailure)
    {
        var store = CreateStore(TestData.Identity());
        var processor = new XmlProcessorStub { Result = FiscalDocumentXmlResult.Failure(processingError) };

        var result = await new ProcessFiscalDocumentIngestedCommandHandler(store, processor)
            .Handle(new ProcessFiscalDocumentIngestedCommand(Event()), CancellationToken.None);

        Assert.That(result, Is.EqualTo(new FiscalDocumentEventProcessingResult(
            FiscalDocumentEventProcessingStatus.PermanentFailure, expectedFailure)));
        Assert.That(store.WriteCalls, Is.Zero);
    }

    [Test]
    public async Task Handle_ParsedIdentityMismatchIsPermanent()
    {
        var store = CreateStore(TestData.Identity());
        var processor = new XmlProcessorStub
        {
            Result = FiscalDocumentXmlResult.Success(
                FiscalIdentity.Create(FiscalDocumentType.NFe, new string('1', 44)), TestData.Data())
        };

        var result = await new ProcessFiscalDocumentIngestedCommandHandler(store, processor)
            .Handle(new ProcessFiscalDocumentIngestedCommand(Event()), CancellationToken.None);

        Assert.That(result.FailureCode, Is.EqualTo(FiscalDocumentEventFailureCode.OriginalIdentityMismatch));
        Assert.That(store.WriteCalls, Is.Zero);
    }

    [Test]
    public async Task Handle_ConcurrentIdentityConflictIsPermanent()
    {
        var store = CreateStore(TestData.Identity());
        store.WriteStatus = EventProcessingWriteStatus.EventIdentityConflict;

        var result = await new ProcessFiscalDocumentIngestedCommandHandler(store, new XmlProcessorStub())
            .Handle(new ProcessFiscalDocumentIngestedCommand(Event()), CancellationToken.None);

        Assert.That(result.FailureCode, Is.EqualTo(FiscalDocumentEventFailureCode.EventIdentityConflict));
    }

    [Test]
    public void Handle_PreCancelledPropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var store = CreateStore(TestData.Identity());
        var handler = new ProcessFiscalDocumentIngestedCommandHandler(store, new XmlProcessorStub());

        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await handler.Handle(new ProcessFiscalDocumentIngestedCommand(Event()), cts.Token));
        Assert.That(store.ReadCalls, Is.Zero);
    }

    private EventProcessingStoreStub CreateStore(FiscalIdentity identity, ContentHash? contentHash = null) =>
        new()
        {
            Original = new OriginalFiscalDocumentContent(
                identity.Type,
                identity,
                contentHash ?? ContentHash.Create(Convert.ToHexStringLower(SHA256.HashData(originalBytes))),
                originalBytes.ToArray())
        };

    private static FiscalDocumentIngested Event() =>
        new(Guid.NewGuid(), Guid.NewGuid(), FiscalDocumentType.NFe, TestData.Created, 1);
}

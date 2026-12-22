using System.Security.Cryptography;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents.Ingest;

namespace FiscalDocuments.UnitTests.Application;

[TestFixture]
public sealed class IngestFiscalDocumentTests
{
    private readonly byte[] bytes = [0x01, 0x02, 0x03, 0xff];

    [Test]
    public async Task Execute_NewContent_PersistsOriginalHashAndEventTogether()
    {
        var store = new IngestionStoreStub();
        var processor = new XmlProcessorStub();
        var useCase = Create(store, processor);
        using var cts = new CancellationTokenSource();

        var result = await useCase.Handle(new IngestFiscalDocumentCommand(bytes), cts.Token);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Value.Status, Is.EqualTo(IngestStatus.Created));
        Assert.That(store.WrittenBytes, Is.EqualTo(bytes));
        Assert.That(processor.ReceivedBytes, Is.EqualTo(bytes));
        Assert.That(store.HashRead!.HexValue, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(bytes))));
        Assert.That(store.WrittenDocument!.ContentHash, Is.EqualTo(store.HashRead));
        Assert.That(store.WrittenEvent!.DocumentId, Is.EqualTo(result.Value.DocumentId));
        Assert.That(store.CommittedEvent, Is.SameAs(store.WrittenEvent));
        Assert.That(store.WrittenEvent.OccurredAt, Is.EqualTo(TestData.Now));
        Assert.That(store.WrittenEvent.EventId, Is.Not.EqualTo(Guid.Empty));
        Assert.That(store.WrittenDocument.CreatedAt, Is.EqualTo(TestData.Now));
        Assert.That(store.LastToken, Is.EqualTo(cts.Token));
        Assert.That(processor.LastToken, Is.EqualTo(cts.Token));
    }

    [Test]
    public async Task Execute_CallerMutatesSourceDuringProcessing_PersistsSnapshot()
    {
        var input = bytes.ToArray();
        var store = new IngestionStoreStub();
        var processor = new XmlProcessorStub { DuringProcessing = () => input[0] = 9 };

        await Create(store, processor).Handle(new IngestFiscalDocumentCommand(input), CancellationToken.None);

        Assert.That(store.WrittenBytes, Is.EqualTo(bytes));
    }

    [TestCase(0, ApplicationError.EmptyDocument)]
    [TestCase(5, ApplicationError.DocumentTooLarge)]
    public async Task Execute_InvalidSize_DoesNotProcessOrQuery(int size, ApplicationError error)
    {
        var store = new IngestionStoreStub();
        var processor = new XmlProcessorStub();

        var result = await Create(store, processor, 4).Handle(new IngestFiscalDocumentCommand(new byte[size]), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(error));
        Assert.That(store.HashCalls, Is.Zero);
        Assert.That(processor.Calls, Is.Zero);
        Assert.That(store.WriteCalls, Is.Zero);
        Assert.That(store.CommittedEvent, Is.Null);
    }

    [Test]
    public async Task Execute_AtMaximumSize_IsAccepted()
    {
        var result = await Create(new IngestionStoreStub(), new XmlProcessorStub(), bytes.Length)
            .Handle(new IngestFiscalDocumentCommand(bytes), CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
    }

    [Test]
    public async Task Execute_AtDefaultMaximumSize_IsAccepted()
    {
        var handler = new IngestFiscalDocumentCommandHandler(
            new IngestionStoreStub(), new XmlProcessorStub(), new FixedTimeProvider(TestData.Now));

        var result = await handler.Handle(
            new IngestFiscalDocumentCommand(new byte[IngestFiscalDocumentCommandHandler.DefaultMaximumBytes]),
            CancellationToken.None);

        Assert.That(result.IsSuccess, Is.True);
    }

    [Test]
    public async Task Execute_ExistingHash_ReturnsExistingWithoutParsingOrWriting()
    {
        var existingId = Guid.NewGuid();
        var store = new IngestionStoreStub { ByHash = new ExistingFiscalDocument(existingId, TestData.Hash()) };
        var processor = new XmlProcessorStub();

        var result = await Create(store, processor).Handle(new IngestFiscalDocumentCommand(bytes), CancellationToken.None);

        Assert.That(result.Value, Is.EqualTo(new IngestFiscalDocumentResult(IngestStatus.AlreadyExists, existingId)));
        Assert.That(processor.Calls, Is.Zero);
        Assert.That(store.WriteCalls, Is.Zero);
    }

    [Test]
    public async Task Execute_ExistingIdentityWithDifferentHash_ReturnsConflict()
    {
        var store = new IngestionStoreStub { ByIdentity = new ExistingFiscalDocument(Guid.NewGuid(), TestData.Hash()) };

        var result = await Create(store, new XmlProcessorStub()).Handle(new IngestFiscalDocumentCommand(bytes), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(ApplicationError.FiscalIdentityConflict));
        Assert.That(store.WriteCalls, Is.Zero);
    }

    [Test]
    public async Task Execute_ExistingIdentityWithSameHash_ReturnsExistingWithoutWriting()
    {
        var hash = FiscalDocuments.Domain.ValueObjects.ContentHash.Create(
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var existingId = Guid.NewGuid();
        var store = new IngestionStoreStub { ByIdentity = new ExistingFiscalDocument(existingId, hash) };

        var result = await Create(store, new XmlProcessorStub()).Handle(new IngestFiscalDocumentCommand(bytes), CancellationToken.None);

        Assert.That(result.Value.Status, Is.EqualTo(IngestStatus.AlreadyExists));
        Assert.That(result.Value.DocumentId, Is.EqualTo(existingId));
        Assert.That(store.WriteCalls, Is.Zero);
    }

    [TestCase(XmlProcessingError.InvalidXml, ApplicationError.InvalidXml)]
    [TestCase(XmlProcessingError.UnsupportedDocumentType, ApplicationError.UnsupportedDocumentType)]
    public async Task Execute_ProcessingFailure_DoesNotPersist(XmlProcessingError error, ApplicationError expected)
    {
        var store = new IngestionStoreStub();
        var processor = new XmlProcessorStub { Result = FiscalDocumentXmlResult.Failure(error) };

        var result = await Create(store, processor).Handle(new IngestFiscalDocumentCommand(bytes), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(expected));
        Assert.That(store.WriteCalls, Is.Zero);
    }

    [TestCase(IngestionWriteStatus.AlreadyExists)]
    [TestCase(IngestionWriteStatus.FiscalIdentityConflict)]
    public async Task Execute_ConcurrentWriteResult_ReturnsDefinitiveOutcome(IngestionWriteStatus status)
    {
        var store = new IngestionStoreStub { WriteStatus = status };

        var result = await Create(store, new XmlProcessorStub()).Handle(new IngestFiscalDocumentCommand(bytes), CancellationToken.None);

        if (status == IngestionWriteStatus.AlreadyExists)
        {
            Assert.That(result.Value.DocumentId, Is.EqualTo(store.ExistingId));
            Assert.That(result.Value.Status, Is.EqualTo(IngestStatus.AlreadyExists));
        }
        else
        {
            Assert.That(result.Error, Is.EqualTo(ApplicationError.FiscalIdentityConflict));
        }

        Assert.That(store.CommittedEvent, Is.Null);
    }

    [Test]
    public void Execute_PreCancelled_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var store = new IngestionStoreStub();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await Create(store, new XmlProcessorStub()).Handle(new IngestFiscalDocumentCommand(bytes), cts.Token));
        Assert.That(store.HashCalls, Is.Zero);
    }

    private static IngestFiscalDocumentCommandHandler Create(
        IngestionStoreStub store, XmlProcessorStub processor, int maximumBytes = 1024) =>
        new(store, processor, new FixedTimeProvider(TestData.Now), maximumBytes);
}

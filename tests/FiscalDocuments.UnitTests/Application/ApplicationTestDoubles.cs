using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Common.Pagination;
using FiscalDocuments.Application.Documents;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.List;
using FiscalDocuments.Application.Documents.ProcessIngestedEvent;
using FiscalDocuments.Application.Documents.Update;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.UnitTests.Application;

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

internal sealed class TestActor(string? actorId) : ICurrentActor
{
    public string? ActorId { get; set; } = actorId;
}

internal static class TestData
{
    public static readonly DateTimeOffset Created = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset Now = Created.AddMinutes(1);
    public static readonly DateTimeOffset Issued = new(2024, 12, 31, 8, 0, 0, TimeSpan.FromHours(-3));

    public static FiscalIdentity Identity() =>
        FiscalIdentity.Create(FiscalDocumentType.NFe, new string('0', 44));

    public static ContentHash Hash() => ContentHash.Create(new string('a', 64));

    public static FiscalDocumentAdministrativeData Data() =>
        FiscalDocumentAdministrativeData.Create("SYN-001", Issued, "SYN-002", "SP", 10m, "synthetic");

    public static FiscalDocument Document() => FiscalDocument.Create(Identity(), Hash(), Data(), Created);

    public static UpdateFiscalDocumentCommand Request(Guid id) =>
        new(id, "v1", "SYN-NEW", Issued, "SYN-002", "SP", 10m, "synthetic", "corrected");
}

internal sealed class IngestionStoreStub : IFiscalDocumentIngestionStore
{
    public ExistingFiscalDocument? ByHash { get; set; }
    public ExistingFiscalDocument? ByIdentity { get; set; }
    public IngestionWriteStatus WriteStatus { get; set; } = IngestionWriteStatus.Created;
    public Guid ExistingId { get; set; } = Guid.NewGuid();
    public int HashCalls { get; private set; }
    public int IdentityCalls { get; private set; }
    public int WriteCalls { get; private set; }
    public ContentHash? HashRead { get; private set; }
    public FiscalDocument? WrittenDocument { get; private set; }
    public byte[]? WrittenBytes { get; private set; }
    public FiscalDocumentIngested? WrittenEvent { get; private set; }
    public FiscalDocumentIngested? CommittedEvent { get; private set; }
    public CancellationToken LastToken { get; private set; }

    public Task<ExistingFiscalDocument?> FindByHashAsync(ContentHash hash, CancellationToken cancellationToken)
    {
        HashCalls++;
        HashRead = hash;
        LastToken = cancellationToken;
        return Task.FromResult(ByHash);
    }

    public Task<ExistingFiscalDocument?> FindByIdentityAsync(
        FiscalIdentity identity, CancellationToken cancellationToken)
    {
        IdentityCalls++;
        LastToken = cancellationToken;
        return Task.FromResult(ByIdentity);
    }

    public Task<IngestionWriteResult> CreateAsync(
        FiscalDocument document, ReadOnlyMemory<byte> originalContent,
        FiscalDocumentIngested ingestionEvent, CancellationToken cancellationToken)
    {
        WriteCalls++;
        LastToken = cancellationToken;
        WrittenDocument = document;
        WrittenBytes = originalContent.ToArray();
        WrittenEvent = ingestionEvent;
        if (WriteStatus == IngestionWriteStatus.Created)
        {
            CommittedEvent = ingestionEvent;
        }
        var id = WriteStatus switch
        {
            IngestionWriteStatus.Created => document.Id,
            IngestionWriteStatus.AlreadyExists => ExistingId,
            _ => (Guid?)null
        };
        return Task.FromResult(new IngestionWriteResult(WriteStatus, id));
    }
}

internal sealed class XmlProcessorStub : IFiscalDocumentXmlProcessor
{
    public FiscalDocumentXmlResult Result { get; set; } =
        FiscalDocumentXmlResult.Success(TestData.Identity(), TestData.Data());
    public int Calls { get; private set; }
    public byte[]? ReceivedBytes { get; private set; }
    public CancellationToken LastToken { get; private set; }
    public Action? DuringProcessing { get; set; }

    public Task<FiscalDocumentXmlResult> ProcessAsync(
        ReadOnlyMemory<byte> originalContent, CancellationToken cancellationToken)
    {
        Calls++;
        LastToken = cancellationToken;
        ReceivedBytes = originalContent.ToArray();
        DuringProcessing?.Invoke();
        return Task.FromResult(Result);
    }
}

internal sealed class EventProcessingStoreStub : IFiscalDocumentEventProcessingStore
{
    public OriginalFiscalDocumentContent? Original { get; set; }
    public EventProcessingWriteStatus WriteStatus { get; set; } = EventProcessingWriteStatus.Recorded;
    public int ReadCalls { get; private set; }
    public int WriteCalls { get; private set; }
    public FiscalDocumentIngested? WrittenEvent { get; private set; }
    public FiscalDocumentProcessingSummary? WrittenSummary { get; private set; }
    public CancellationToken LastToken { get; private set; }

    public Task<OriginalFiscalDocumentContent?> GetOriginalContentAsync(
        Guid documentId,
        CancellationToken cancellationToken)
    {
        ReadCalls++;
        LastToken = cancellationToken;
        return Task.FromResult(Original);
    }

    public Task<EventProcessingWriteResult> RecordAsync(
        FiscalDocumentIngested ingestionEvent,
        FiscalDocumentProcessingSummary? summary,
        CancellationToken cancellationToken)
    {
        WriteCalls++;
        LastToken = cancellationToken;
        WrittenEvent = ingestionEvent;
        WrittenSummary = summary;
        return Task.FromResult(new EventProcessingWriteResult(WriteStatus));
    }
}

internal sealed class ReadStoreStub : IFiscalDocumentReadStore
{
    public FiscalDocumentDetails? Details { get; set; }
    public FiscalDocumentListCriteria? Criteria { get; private set; }
    public IReadOnlyList<FiscalDocumentListItem> Items { get; set; } = [];
    public CancellationToken LastToken { get; private set; }
    public int Calls { get; private set; }

    public Task<FiscalDocumentDetails?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        Calls++;
        LastToken = cancellationToken;
        return Task.FromResult(Details);
    }

    public Task<PagedResult<FiscalDocumentListItem>> ListAsync(
        FiscalDocumentListCriteria criteria, CancellationToken cancellationToken)
    {
        Calls++;
        LastToken = cancellationToken;
        Criteria = criteria;
        return Task.FromResult(new PagedResult<FiscalDocumentListItem>(
            Items, Items.Count, criteria.PageNumber, criteria.PageSize));
    }
}

internal sealed class AdministrativeStoreStub : IFiscalDocumentAdministrativeStore
{
    public FiscalDocumentForChange? Stored { get; set; }
    public AdministrativeWriteStatus UpdateStatus { get; set; } = AdministrativeWriteStatus.Succeeded;
    public AdministrativeWriteStatus DeleteStatus { get; set; } = AdministrativeWriteStatus.Succeeded;
    public int LoadCalls { get; private set; }
    public int UpdateCalls { get; private set; }
    public int DeleteCalls { get; private set; }
    public AdministrativeAudit? Audit { get; private set; }
    public string? ExpectedVersion { get; private set; }
    public Guid? DeletedDocumentId { get; private set; }
    public CancellationToken LastToken { get; private set; }

    public Task<FiscalDocumentForChange?> GetForChangeAsync(Guid id, CancellationToken cancellationToken)
    {
        LoadCalls++;
        LastToken = cancellationToken;
        return Task.FromResult(Stored);
    }

    public Task<AdministrativeUpdateResult> UpdateAsync(
        FiscalDocument document, string expectedVersion, AdministrativeAudit audit,
        CancellationToken cancellationToken)
    {
        UpdateCalls++;
        ExpectedVersion = expectedVersion;
        Audit = audit;
        LastToken = cancellationToken;
        return Task.FromResult(new AdministrativeUpdateResult(
            UpdateStatus, UpdateStatus == AdministrativeWriteStatus.Succeeded ? "v2" : null));
    }

    public Task<AdministrativeWriteStatus> DeleteAsync(
        Guid id, string expectedVersion, CancellationToken cancellationToken)
    {
        DeleteCalls++;
        DeletedDocumentId = id;
        ExpectedVersion = expectedVersion;
        LastToken = cancellationToken;
        return Task.FromResult(DeleteStatus);
    }
}

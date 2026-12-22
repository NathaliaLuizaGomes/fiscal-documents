using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents;
using FiscalDocuments.Application.Documents.GetById;
using FiscalDocuments.Application.Documents.List;
using FiscalDocuments.Domain.Enums;

namespace FiscalDocuments.UnitTests.Application;

[TestFixture]
public sealed class QueryFiscalDocumentsTests
{
    [Test]
    public async Task Get_ExistingDocument_ReturnsDetailsAndPropagatesCancellationToken()
    {
        var document = TestData.Document();
        var details = FiscalDocumentDetails.FromDomain(document, "v1");
        var store = new ReadStoreStub { Details = details };
        using var cts = new CancellationTokenSource();

        var result = await new GetFiscalDocumentByIdQueryHandler(store).Handle(new GetFiscalDocumentByIdQuery(document.Id), cts.Token);

        Assert.That(result.Value, Is.SameAs(details));
        Assert.That(store.LastToken, Is.EqualTo(cts.Token));
    }

    [TestCase(true, ApplicationError.InvalidInput)]
    [TestCase(false, ApplicationError.DocumentNotFound)]
    public async Task Get_InvalidOrUnknownId_ReturnsExplicitError(bool empty, ApplicationError expected)
    {
        var store = new ReadStoreStub();

        var result = await new GetFiscalDocumentByIdQueryHandler(store)
            .Handle(new GetFiscalDocumentByIdQuery(empty ? Guid.Empty : Guid.NewGuid()), CancellationToken.None);

        Assert.That(result.Error, Is.EqualTo(expected));
        Assert.That(store.Calls, Is.EqualTo(empty ? 0 : 1));
    }

    [Test]
    public async Task List_Defaults_ReturnsEmptyPageWithBoundedPaging()
    {
        var store = new ReadStoreStub();

        var result = await new ListFiscalDocumentsQueryHandler(store)
            .Handle(new ListFiscalDocumentsQuery(), CancellationToken.None);

        Assert.That(result.Value.Items, Is.Empty);
        Assert.That(result.Value.TotalPages, Is.Zero);
        Assert.That(store.Criteria!.PageNumber, Is.EqualTo(1));
        Assert.That(store.Criteria.PageSize, Is.EqualTo(20));
        Assert.That(store.Criteria.Offset, Is.Zero);
    }

    [Test]
    public async Task List_ValidFiltersAndResults_ForwardsNormalizedValues()
    {
        var item = new FiscalDocumentListItem(
            Guid.NewGuid(), FiscalDocumentType.CTe, "SYN-001", null, "SP", TestData.Issued, null);
        var store = new ReadStoreStub { Items = [item] };
        using var cts = new CancellationTokenSource();
        var query = new ListFiscalDocumentsQuery(
            2, 100, TestData.Issued, TestData.Issued.AddDays(1), " 000SYN ", " sp ", FiscalDocumentType.CTe);

        var result = await new ListFiscalDocumentsQueryHandler(store).Handle(query, cts.Token);

        Assert.That(result.Value.Items, Has.Count.EqualTo(1));
        Assert.That(result.Value.Items[0], Is.SameAs(item));
        Assert.That(store.Criteria!.Offset, Is.EqualTo(100));
        Assert.That(store.Criteria.TaxId, Is.EqualTo("000SYN"));
        Assert.That(store.Criteria.StateCode, Is.EqualTo("SP"));
        Assert.That(store.Criteria.Type, Is.EqualTo(FiscalDocumentType.CTe));
        Assert.That(store.Criteria.IssuedFrom, Is.EqualTo(TestData.Issued));
        Assert.That(store.Criteria.IssuedBefore, Is.EqualTo(TestData.Issued.AddDays(1)));
        Assert.That(store.LastToken, Is.EqualTo(cts.Token));
    }

    [Test]
    public async Task List_InvalidInputs_AreRejectedBeforeQuerying()
    {
        var queries = new ListFiscalDocumentsQuery?[]
        {
            null,
            new(PageNumber: 0),
            new(PageSize: 0),
            new(PageSize: 101),
            new(PageNumber: int.MaxValue, PageSize: 100),
            new(IssuedFrom: TestData.Issued, IssuedBefore: TestData.Issued),
            new(TaxId: " "),
            new(TaxId: "invalid\ud800"),
            new(StateCode: "ZZ"),
            new(Type: (FiscalDocumentType)99)
        };
        var store = new ReadStoreStub();
        var useCase = new ListFiscalDocumentsQueryHandler(store);

        foreach (var query in queries)
        {
            var result = await useCase.Handle(query, CancellationToken.None);
            Assert.That(result.Error, Is.EqualTo(ApplicationError.InvalidInput));
        }

        Assert.That(store.Calls, Is.Zero);
    }

    [Test]
    public void List_PreCancelled_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await new ListFiscalDocumentsQueryHandler(new ReadStoreStub())
                .Handle(new ListFiscalDocumentsQuery(), cts.Token));
    }
}

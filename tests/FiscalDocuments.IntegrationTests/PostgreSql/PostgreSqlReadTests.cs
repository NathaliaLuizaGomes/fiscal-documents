using System.Data.Common;
using FiscalDocuments.Application.Documents.List;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task Read_DetailsAndPaginationUseOnlyNecessaryColumns()
    {
        var issued = Created.AddDays(-1).ToOffset(TimeSpan.FromHours(-3)).AddTicks(7);
        var first = Document(1, 1, issuedAt: issued, amount: 123.456m, issuer: "000-A");
        var second = Document(2, 2, issuedAt: issued, state: "SP", recipient: "000-A");
        var newest = Document(3, 3, FiscalDocumentType.CTe, issuedAt: issued.AddDays(1));
        await using var writer = CreateContext();
        await Create(writer, first);
        await Create(writer, second);
        await Create(writer, newest);
        var capture = new CommandCapture();
        await using var reader = CreateContext(capture);
        var store = new FiscalDocumentReadStore(reader);

        var details = await store.GetByIdAsync(first.Id, CancellationToken.None);
        var missing = await store.GetByIdAsync(Guid.NewGuid(), CancellationToken.None);
        var page1 = await store.ListAsync(Criteria(page: 1, size: 2), CancellationToken.None);
        var page2 = await store.ListAsync(Criteria(page: 2, size: 2), CancellationToken.None);
        var page3 = await store.ListAsync(Criteria(page: 3, size: 2), CancellationToken.None);
        var tied = new[] { first.Id, second.Id }.OrderBy(x => x.ToString("N"), StringComparer.Ordinal).ToArray();

        Assert.That(details!.IssuedAt.EqualsExact(issued), Is.True);
        Assert.That(details.TotalAmount, Is.EqualTo(123.456m));
        Assert.That(details.RecipientTaxId, Is.Null);
        Assert.That(details.StateCode, Is.Null);
        Assert.That(Guid.TryParseExact(details.Version, "D", out var version) && version != Guid.Empty, Is.True);
        Assert.That(missing, Is.Null);
        Assert.That(page1.TotalCount, Is.EqualTo(3));
        Assert.That(page1.Items.Select(x => x.Id), Is.EqualTo(new[] { newest.Id, tied[0] }));
        Assert.That(page2.Items.Select(x => x.Id), Is.EqualTo(new[] { tied[1] }));
        Assert.That(page3.Items, Is.Empty);
        Assert.That(capture.Commands, Is.Not.Empty);
        Assert.That(capture.Commands.All(x =>
            !x.Contains("original_content", StringComparison.OrdinalIgnoreCase)
            && !x.Contains("fiscal_document_contents", StringComparison.OrdinalIgnoreCase)), Is.True);
    }

    [Test]
    public async Task Read_FiltersUseExactIssuerOrRecipientAndUtcInterval()
    {
        var start = Created.AddDays(-3);
        var first = Document(1, 1, issuedAt: start, issuer: "000-A", state: "SP");
        var second = Document(2, 2, FiscalDocumentType.CTe, issuedAt: start.AddDays(1),
            recipient: "000-A", state: "RJ");
        var third = Document(3, 3, FiscalDocumentType.NFSe, issuedAt: start.AddDays(2),
            issuer: "000-AB", state: "SP");
        await using var context = CreateContext();
        await Create(context, first);
        await Create(context, second);
        await Create(context, third);
        var store = new FiscalDocumentReadStore(context);

        var byTax = await store.ListAsync(Criteria(taxId: "000-A"), CancellationToken.None);
        var noPrefix = await store.ListAsync(Criteria(taxId: "A"), CancellationToken.None);
        var noLeadingZeros = await store.ListAsync(Criteria(taxId: "A", state: "SP"), CancellationToken.None);
        var byType = await store.ListAsync(Criteria(type: FiscalDocumentType.NFSe), CancellationToken.None);
        var byState = await store.ListAsync(Criteria(state: "SP"), CancellationToken.None);
        var byRange = await store.ListAsync(Criteria(from: start.ToOffset(TimeSpan.FromHours(2)),
            before: start.AddDays(2).ToOffset(TimeSpan.FromHours(-3))), CancellationToken.None);
        var combined = await store.ListAsync(Criteria(type: FiscalDocumentType.CTe, state: "RJ",
            taxId: "000-A", from: start.AddDays(1), before: start.AddDays(2)), CancellationToken.None);

        Assert.That(byTax.Items.Select(x => x.Id), Is.EquivalentTo(new[] { first.Id, second.Id }));
        Assert.That(noPrefix.TotalCount, Is.Zero);
        Assert.That(noLeadingZeros.TotalCount, Is.Zero);
        Assert.That(byType.Items.Select(x => x.Id), Is.EqualTo(new[] { third.Id }));
        Assert.That(byState.Items.Select(x => x.Id), Is.EquivalentTo(new[] { first.Id, third.Id }));
        Assert.That(byRange.Items.Select(x => x.Id), Is.EquivalentTo(new[] { first.Id, second.Id }));
        Assert.That(combined.Items.Select(x => x.Id), Is.EqualTo(new[] { second.Id }));
    }

    [Test]
    public async Task Read_EmptyDatabaseReturnsEmptyPage()
    {
        await using var context = CreateContext();
        var page = await new FiscalDocumentReadStore(context).ListAsync(Criteria(), CancellationToken.None);
        Assert.That(page.Items, Is.Empty);
        Assert.That(page.TotalCount, Is.Zero);
    }

    private static FiscalDocumentListCriteria Criteria(
        int page = 1, int size = 20, DateTimeOffset? from = null, DateTimeOffset? before = null,
        string? taxId = null, string? state = null, FiscalDocumentType? type = null) =>
        new(page, size, (page - 1) * size, from, before, taxId, state, type);

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}

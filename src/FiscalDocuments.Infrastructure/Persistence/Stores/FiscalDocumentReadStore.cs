using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Common.Pagination;
using FiscalDocuments.Application.Documents;
using FiscalDocuments.Application.Documents.List;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace FiscalDocuments.Infrastructure.Persistence.Stores;

public sealed class FiscalDocumentReadStore(FiscalDocumentsDbContext context) : IFiscalDocumentReadStore
{
    private readonly FiscalDocumentsDbContext context = context ?? throw new ArgumentNullException(nameof(context));

    public async Task<FiscalDocumentDetails?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var item = await SelectDetails(context.FiscalDocuments.AsNoTracking(), id)
            .SingleOrDefaultAsync(cancellationToken);

        return item is null ? null : new FiscalDocumentDetails(
            item.Id, (FiscalDocumentType)item.DocumentType, item.IssuerTaxId, item.RecipientTaxId,
            item.StateCode, IssueDate(item.IssuedAtUtcTicks, item.IssuedAtOffsetMinutes),
            item.TotalAmount, item.Description, new DateTimeOffset(item.CreatedAtUtcTicks, TimeSpan.Zero),
            item.UpdatedAtUtcTicks is long updatedAt ? new DateTimeOffset(updatedAt, TimeSpan.Zero) : null,
            PersistenceVersion.Format(item.Version));
    }

    public async Task<PagedResult<FiscalDocumentListItem>> ListAsync(
        FiscalDocumentListCriteria criteria,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(criteria);
        var filtered = ApplyFilters(context.FiscalDocuments.AsNoTracking(), criteria);
        var total = await filtered.LongCountAsync(cancellationToken);
        var page = await SelectPage(filtered, criteria).ToListAsync(cancellationToken);
        var items = page.Select(x => new FiscalDocumentListItem(
            x.Id, (FiscalDocumentType)x.DocumentType, x.IssuerTaxId, x.RecipientTaxId,
            x.StateCode, IssueDate(x.IssuedAtUtcTicks, x.IssuedAtOffsetMinutes), x.TotalAmount))
            .ToArray();
        return new PagedResult<FiscalDocumentListItem>(items, total, criteria.PageNumber, criteria.PageSize);
    }

    internal static IQueryable<FiscalDocumentRecord> ApplyFilters(
        IQueryable<FiscalDocumentRecord> query,
        FiscalDocumentListCriteria criteria)
    {
        if (criteria.Type is { } type)
        {
            query = query.Where(x => x.DocumentType == (int)type);
        }

        if (criteria.StateCode is { } state)
        {
            query = query.Where(x => x.StateCode == state);
        }

        if (criteria.TaxId is { } taxId)
        {
            query = query.Where(x => x.IssuerTaxId == taxId || x.RecipientTaxId == taxId);
        }

        if (criteria.IssuedFrom is { } from)
        {
            var ticks = from.UtcTicks;
            query = query.Where(x => x.IssuedAtUtcTicks >= ticks);
        }

        if (criteria.IssuedBefore is { } before)
        {
            var ticks = before.UtcTicks;
            query = query.Where(x => x.IssuedAtUtcTicks < ticks);
        }

        return query;
    }

    internal static IQueryable<DetailsProjection> SelectDetails(IQueryable<FiscalDocumentRecord> query, Guid id)
    {
        return query.Where(x => x.Id == id)
            .Select(x => new DetailsProjection(
                x.Id, x.DocumentType, x.IssuerTaxId, x.RecipientTaxId, x.StateCode,
                x.IssuedAtUtcTicks, x.IssuedAtOffsetMinutes, x.TotalAmount, x.Description,
                x.CreatedAtUtcTicks, x.UpdatedAtUtcTicks, x.Version));
    }

    internal static IQueryable<ListProjection> SelectPage(
        IQueryable<FiscalDocumentRecord> filtered,
        FiscalDocumentListCriteria criteria)
    {
        return filtered.OrderByDescending(x => x.IssuedAtUtcTicks)
            .ThenBy(x => x.Id)
            .Skip(criteria.Offset)
            .Take(criteria.PageSize)
            .Select(x => new ListProjection(
                x.Id, x.DocumentType, x.IssuerTaxId, x.RecipientTaxId, x.StateCode,
                x.IssuedAtUtcTicks, x.IssuedAtOffsetMinutes, x.TotalAmount));
    }

    internal static DateTimeOffset IssueDate(long utcTicks, short offsetMinutes)
    {
        return new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offsetMinutes));
    }

    internal sealed record ListProjection(
        Guid Id,
        int DocumentType,
        string IssuerTaxId,
        string? RecipientTaxId,
        string? StateCode,
        long IssuedAtUtcTicks,
        short IssuedAtOffsetMinutes,
        decimal? TotalAmount);

    internal sealed record DetailsProjection(
        Guid Id,
        int DocumentType,
        string IssuerTaxId,
        string? RecipientTaxId,
        string? StateCode,
        long IssuedAtUtcTicks,
        short IssuedAtOffsetMinutes,
        decimal? TotalAmount,
        string? Description,
        long CreatedAtUtcTicks,
        long? UpdatedAtUtcTicks,
        Guid Version);
}

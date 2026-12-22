using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Common.Pagination;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Text;
using MediatR;

namespace FiscalDocuments.Application.Documents.List;

public sealed class ListFiscalDocumentsQueryHandler(IFiscalDocumentReadStore store)
    : IRequestHandler<ListFiscalDocumentsQuery, ApplicationResult<PagedResult<FiscalDocumentListItem>>>
{
    public const int MaximumPageSize = 100;
    private readonly IFiscalDocumentReadStore store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<ApplicationResult<PagedResult<FiscalDocumentListItem>>> Handle(
        ListFiscalDocumentsQuery? query,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (query is null
            || query.PageNumber < 1
            || query.PageSize is < 1 or > MaximumPageSize
            || (long)(query.PageNumber - 1) * query.PageSize > int.MaxValue
            || (query.IssuedFrom is not null && query.IssuedBefore is not null
                && query.IssuedFrom >= query.IssuedBefore)
            || (query.Type is not null && !Enum.IsDefined(query.Type.Value)))
        {
            return ApplicationResult<PagedResult<FiscalDocumentListItem>>.Failure(ApplicationError.InvalidInput);
        }

        string? taxId = null;
        if (query.TaxId is not null)
        {
            taxId = query.TaxId.Trim();
            if (taxId.Length == 0
                || taxId.Length > FiscalDocumentAdministrativeData.MaximumTaxIdentifierLength
                || taxId.Any(char.IsControl)
                || !UnicodeText.IsWellFormedWithoutNull(taxId))
            {
                return ApplicationResult<PagedResult<FiscalDocumentListItem>>.Failure(ApplicationError.InvalidInput);
            }
        }

        string? stateCode = null;
        if (query.StateCode is not null)
        {
            try
            {
                // Reuse the domain's UF normalization and validation; no synthetic data is persisted.
                stateCode = FiscalDocumentAdministrativeData.Create(
                    "validation", DateTimeOffset.UnixEpoch, stateCode: query.StateCode).StateCode;
            }
            catch (ArgumentException)
            {
                return ApplicationResult<PagedResult<FiscalDocumentListItem>>.Failure(ApplicationError.InvalidInput);
            }
        }

        var criteria = new FiscalDocumentListCriteria(
            query.PageNumber,
            query.PageSize,
            (query.PageNumber - 1) * query.PageSize,
            query.IssuedFrom,
            query.IssuedBefore,
            taxId,
            stateCode,
            query.Type);
        var page = await store.ListAsync(criteria, cancellationToken);
        return ApplicationResult<PagedResult<FiscalDocumentListItem>>.Success(page);
    }
}

using FiscalDocuments.Application.Common.Pagination;
using FiscalDocuments.Application.Documents;
using FiscalDocuments.Application.Documents.List;

namespace FiscalDocuments.Application.Abstractions.Persistence;

public interface IFiscalDocumentReadStore
{
    Task<FiscalDocumentDetails?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    Task<PagedResult<FiscalDocumentListItem>> ListAsync(
        FiscalDocumentListCriteria criteria,
        CancellationToken cancellationToken);
}

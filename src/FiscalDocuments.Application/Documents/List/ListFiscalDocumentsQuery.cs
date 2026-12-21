using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Common.Pagination;
using FiscalDocuments.Domain.Enums;
using MediatR;

namespace FiscalDocuments.Application.Documents.List;

public sealed record ListFiscalDocumentsQuery(
    int PageNumber = 1,
    int PageSize = 20,
    DateTimeOffset? IssuedFrom = null,
    DateTimeOffset? IssuedBefore = null,
    string? TaxId = null,
    string? StateCode = null,
    FiscalDocumentType? Type = null) : IRequest<ApplicationResult<PagedResult<FiscalDocumentListItem>>>
{
    public override string ToString() => nameof(ListFiscalDocumentsQuery);
}

public sealed record FiscalDocumentListCriteria(
    int PageNumber,
    int PageSize,
    int Offset,
    DateTimeOffset? IssuedFrom,
    DateTimeOffset? IssuedBefore,
    string? TaxId,
    string? StateCode,
    FiscalDocumentType? Type)
{
    public override string ToString() => nameof(FiscalDocumentListCriteria);
}

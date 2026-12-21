using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Common.Errors;
using MediatR;

namespace FiscalDocuments.Application.Documents.GetById;

public sealed record GetFiscalDocumentByIdQuery(Guid Id) : IRequest<ApplicationResult<FiscalDocumentDetails>>
{
    public override string ToString() => nameof(GetFiscalDocumentByIdQuery);
}

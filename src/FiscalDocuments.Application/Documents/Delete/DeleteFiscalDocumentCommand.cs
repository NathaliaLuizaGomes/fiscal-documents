using FiscalDocuments.Application.Common.Errors;
using MediatR;

namespace FiscalDocuments.Application.Documents.Delete;

public sealed record DeleteFiscalDocumentCommand(Guid Id, string? ExpectedVersion)
    : IRequest<ApplicationResult<DeleteFiscalDocumentResult>>
{
    public override string ToString() => nameof(DeleteFiscalDocumentCommand);
}

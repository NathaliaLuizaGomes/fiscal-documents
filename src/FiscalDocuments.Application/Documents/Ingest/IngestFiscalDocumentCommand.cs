using FiscalDocuments.Application.Common.Errors;
using MediatR;

namespace FiscalDocuments.Application.Documents.Ingest;

public sealed record IngestFiscalDocumentCommand(ReadOnlyMemory<byte> Content)
    : IRequest<ApplicationResult<IngestFiscalDocumentResult>>
{
    public override string ToString() => nameof(IngestFiscalDocumentCommand);
}

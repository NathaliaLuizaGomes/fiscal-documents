using FiscalDocuments.Application.Common.Errors;
using MediatR;

namespace FiscalDocuments.Application.Documents.Update;

public sealed record UpdateFiscalDocumentCommand(
    Guid DocumentId,
    string? ExpectedVersion,
    string? IssuerTaxId,
    DateTimeOffset IssuedAt,
    string? RecipientTaxId,
    string? StateCode,
    decimal? TotalAmount,
    string? Description,
    string? Reason) : IRequest<ApplicationResult<UpdateFiscalDocumentResult>>
{
    public override string ToString() => nameof(UpdateFiscalDocumentCommand);
}

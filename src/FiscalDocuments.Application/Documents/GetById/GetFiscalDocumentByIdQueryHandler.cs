using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Common.Errors;
using MediatR;

namespace FiscalDocuments.Application.Documents.GetById;

public sealed class GetFiscalDocumentByIdQueryHandler(IFiscalDocumentReadStore store)
    : IRequestHandler<GetFiscalDocumentByIdQuery, ApplicationResult<FiscalDocumentDetails>>
{
    private readonly IFiscalDocumentReadStore store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<ApplicationResult<FiscalDocumentDetails>> Handle(
        GetFiscalDocumentByIdQuery request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = request.Id;
        if (id == Guid.Empty)
        {
            return ApplicationResult<FiscalDocumentDetails>.Failure(ApplicationError.InvalidInput);
        }

        var document = await store.GetByIdAsync(id, cancellationToken);
        return document is null
            ? ApplicationResult<FiscalDocumentDetails>.Failure(ApplicationError.DocumentNotFound)
            : ApplicationResult<FiscalDocumentDetails>.Success(document);
    }
}

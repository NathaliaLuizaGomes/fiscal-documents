using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Domain.Text;
using MediatR;

namespace FiscalDocuments.Application.Documents.Delete;

public sealed record DeleteFiscalDocumentResult(Guid DocumentId);

public sealed class DeleteFiscalDocumentCommandHandler(
    IFiscalDocumentAdministrativeStore store,
    ICurrentActor currentActor,
    TimeProvider timeProvider)
    : IRequestHandler<DeleteFiscalDocumentCommand, ApplicationResult<DeleteFiscalDocumentResult>>
{
    private readonly IFiscalDocumentAdministrativeStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ICurrentActor currentActor = currentActor ?? throw new ArgumentNullException(nameof(currentActor));
    private readonly TimeProvider timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<ApplicationResult<DeleteFiscalDocumentResult>> Handle(
        DeleteFiscalDocumentCommand request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = request.Id;
        var expectedVersion = request.ExpectedVersion;
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(expectedVersion))
        {
            return ApplicationResult<DeleteFiscalDocumentResult>.Failure(ApplicationError.InvalidInput);
        }

        var actor = currentActor.ActorId?.Trim();
        if (string.IsNullOrEmpty(actor) || !UnicodeText.IsWellFormedWithoutNull(actor))
        {
            return ApplicationResult<DeleteFiscalDocumentResult>.Failure(ApplicationError.UnauthorizedAdministrativeOperation);
        }

        var stored = await store.GetForChangeAsync(id, cancellationToken);
        if (stored is null)
        {
            return ApplicationResult<DeleteFiscalDocumentResult>.Failure(ApplicationError.DocumentNotFound);
        }

        if (!StringComparer.Ordinal.Equals(expectedVersion, stored.Version))
        {
            return ApplicationResult<DeleteFiscalDocumentResult>.Failure(ApplicationError.ConcurrencyConflict);
        }

        var status = await store.DeleteAsync(id, expectedVersion, actor, timeProvider.GetUtcNow(), cancellationToken);
        return status switch
        {
            AdministrativeWriteStatus.Succeeded =>
                ApplicationResult<DeleteFiscalDocumentResult>.Success(new DeleteFiscalDocumentResult(id)),
            AdministrativeWriteStatus.NotFound =>
                ApplicationResult<DeleteFiscalDocumentResult>.Failure(ApplicationError.DocumentNotFound),
            AdministrativeWriteStatus.ConcurrencyConflict =>
                ApplicationResult<DeleteFiscalDocumentResult>.Failure(ApplicationError.ConcurrencyConflict),
            _ => throw new InvalidOperationException("The administrative store returned an invalid result.")
        };
    }
}

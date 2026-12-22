using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Text;
using MediatR;

namespace FiscalDocuments.Application.Documents.Update;

public sealed record UpdateFiscalDocumentResult(bool Changed, FiscalDocumentDetails Document)
{
    public override string ToString() => nameof(UpdateFiscalDocumentResult);
}

public sealed class UpdateFiscalDocumentCommandHandler(
    IFiscalDocumentAdministrativeStore store,
    ICurrentActor currentActor,
    TimeProvider timeProvider)
    : IRequestHandler<UpdateFiscalDocumentCommand, ApplicationResult<UpdateFiscalDocumentResult>>
{
    public const int MaximumReasonLength = 500;
    private readonly IFiscalDocumentAdministrativeStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly ICurrentActor currentActor = currentActor ?? throw new ArgumentNullException(nameof(currentActor));
    private readonly TimeProvider timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<ApplicationResult<UpdateFiscalDocumentResult>> Handle(
        UpdateFiscalDocumentCommand? request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || request.DocumentId == Guid.Empty || string.IsNullOrWhiteSpace(request.ExpectedVersion))
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.InvalidInput);
        }

        var actor = currentActor.ActorId?.Trim();
        if (string.IsNullOrEmpty(actor) || !UnicodeText.IsWellFormedWithoutNull(actor))
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.UnauthorizedAdministrativeOperation);
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > MaximumReasonLength
            || !UnicodeText.IsWellFormedWithoutNull(reason))
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.InvalidInput);
        }

        FiscalDocumentAdministrativeData data;
        try
        {
            data = FiscalDocumentAdministrativeData.Create(
                request.IssuerTaxId, request.IssuedAt, request.RecipientTaxId,
                request.StateCode, request.TotalAmount, request.Description);
        }
        catch (ArgumentException)
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.InvalidInput);
        }

        var stored = await store.GetForChangeAsync(request.DocumentId, cancellationToken);
        if (stored is null)
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.DocumentNotFound);
        }

        if (!StringComparer.Ordinal.Equals(request.ExpectedVersion, stored.Version))
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.ConcurrencyConflict);
        }

        var document = stored.Document;
        var before = FiscalDocumentAdministrativeData.Create(
            document.IssuerTaxId, document.IssuedAt, document.RecipientTaxId,
            document.StateCode, document.TotalAmount, document.Description);
        var now = timeProvider.GetUtcNow();
        bool changed;
        try
        {
            changed = document.UpdateAdministrativeData(data, now);
        }
        catch (ArgumentOutOfRangeException exception) when (exception.ParamName == "updatedAt")
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.TimestampNotIncreasing);
        }

        if (!changed)
        {
            return ApplicationResult<UpdateFiscalDocumentResult>.Success(
                new UpdateFiscalDocumentResult(false, FiscalDocumentDetails.FromDomain(document, stored.Version)));
        }

        var changedFields = ChangedFields(before, document);
        if (changedFields.Count == 0)
        {
            throw new InvalidOperationException("The domain update did not expose the changed fields.");
        }

        var audit = new AdministrativeAudit(
            Guid.NewGuid(), document.Id, actor, now, changedFields.AsReadOnly(), reason);
        var status = await store.UpdateAsync(document, stored.Version, audit, cancellationToken);
        return status.Status switch
        {
            AdministrativeWriteStatus.Succeeded when !string.IsNullOrWhiteSpace(status.Version) =>
                ApplicationResult<UpdateFiscalDocumentResult>.Success(
                    new UpdateFiscalDocumentResult(true, FiscalDocumentDetails.FromDomain(document, status.Version))),
            AdministrativeWriteStatus.NotFound =>
                ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.DocumentNotFound),
            AdministrativeWriteStatus.ConcurrencyConflict =>
                ApplicationResult<UpdateFiscalDocumentResult>.Failure(ApplicationError.ConcurrencyConflict),
            _ => throw new InvalidOperationException("The administrative store returned an invalid result.")
        };
    }

    private static List<AdministrativeField> ChangedFields(
        FiscalDocumentAdministrativeData before,
        FiscalDocument after)
    {
        var fields = new List<AdministrativeField>();
        if (!StringComparer.Ordinal.Equals(before.IssuerTaxId, after.IssuerTaxId)) fields.Add(AdministrativeField.IssuerTaxId);
        if (!StringComparer.Ordinal.Equals(before.RecipientTaxId, after.RecipientTaxId)) fields.Add(AdministrativeField.RecipientTaxId);
        if (!StringComparer.Ordinal.Equals(before.StateCode, after.StateCode)) fields.Add(AdministrativeField.StateCode);
        if (!before.IssuedAt.EqualsExact(after.IssuedAt)) fields.Add(AdministrativeField.IssuedAt);
        if (before.TotalAmount != after.TotalAmount) fields.Add(AdministrativeField.TotalAmount);
        if (!StringComparer.Ordinal.Equals(before.Description, after.Description)) fields.Add(AdministrativeField.Description);
        return fields;
    }
}

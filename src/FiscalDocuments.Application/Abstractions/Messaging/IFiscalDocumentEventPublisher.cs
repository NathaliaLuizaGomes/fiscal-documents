using FiscalDocuments.Application.Documents.Ingest;

namespace FiscalDocuments.Application.Abstractions.Messaging;

public enum EventPublicationOutcome
{
    Confirmed,
    Unavailable,
    Unroutable,
    NegativeAcknowledgement,
    TopologyRejected,
    Indeterminate
}

public interface IFiscalDocumentEventPublisher
{
    Task<EventPublicationOutcome> PublishAsync(
        FiscalDocumentIngested ingestionEvent,
        CancellationToken cancellationToken);
}

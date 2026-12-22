using FiscalDocuments.Application.Documents.Ingest;
using MediatR;

namespace FiscalDocuments.Application.Documents.ProcessIngestedEvent;

public sealed record ProcessFiscalDocumentIngestedCommand(FiscalDocumentIngested IngestionEvent)
    : IRequest<FiscalDocumentEventProcessingResult>;

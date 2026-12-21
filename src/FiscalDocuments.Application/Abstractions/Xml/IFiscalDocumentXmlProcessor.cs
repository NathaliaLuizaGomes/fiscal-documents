using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.Application.Abstractions.Xml;

public enum XmlProcessingError
{
    InvalidXml,
    UnsupportedDocumentType
}

public sealed class FiscalDocumentXmlResult
{
    private FiscalDocumentXmlResult(
        FiscalIdentity? identity,
        FiscalDocumentAdministrativeData? administrativeData,
        XmlProcessingError? error)
    {
        Identity = identity;
        AdministrativeData = administrativeData;
        Error = error;
    }

    public FiscalIdentity? Identity { get; }

    public FiscalDocumentAdministrativeData? AdministrativeData { get; }

    public XmlProcessingError? Error { get; }

    public static FiscalDocumentXmlResult Success(
        FiscalIdentity identity,
        FiscalDocumentAdministrativeData administrativeData)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(administrativeData);
        return new FiscalDocumentXmlResult(identity, administrativeData, null);
    }

    public static FiscalDocumentXmlResult Failure(XmlProcessingError error)
    {
        if (!Enum.IsDefined(error))
        {
            throw new ArgumentOutOfRangeException(nameof(error));
        }

        return new FiscalDocumentXmlResult(null, null, error);
    }
}

public interface IFiscalDocumentXmlProcessor
{
    Task<FiscalDocumentXmlResult> ProcessAsync(
        ReadOnlyMemory<byte> originalContent,
        CancellationToken cancellationToken);
}

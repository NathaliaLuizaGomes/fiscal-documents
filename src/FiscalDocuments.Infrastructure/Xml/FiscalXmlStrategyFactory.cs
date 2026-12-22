using System.Xml.Linq;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Infrastructure.Xml.Strategies;

namespace FiscalDocuments.Infrastructure.Xml;

public sealed class FiscalXmlStrategyFactory(
    NFeXmlStrategy nfe, CTeXmlStrategy cte, NFSeXmlStrategy nfse)
{
    internal FiscalDocumentXmlResult Process(XElement root)
    {
        IFiscalXmlStrategy strategy = root.Name switch
        {
            var name when name == NFeXmlStrategy.Namespace + "NFe"
                || name == NFeXmlStrategy.Namespace + "nfeProc" => nfe,
            var name when name == CTeXmlStrategy.Namespace + "CTe"
                || name == CTeXmlStrategy.Namespace + "cteProc" => cte,
            var name when name == NFSeXmlStrategy.Namespace + "NFSe" => nfse,
            _ => throw new UnsupportedFiscalXmlException()
        };
        var fiscalDocuments = root.DescendantsAndSelf().Count(x =>
            x.Name == NFeXmlStrategy.Namespace + "NFe"
            || x.Name == CTeXmlStrategy.Namespace + "CTe"
            || x.Name == NFSeXmlStrategy.Namespace + "NFSe");
        if (fiscalDocuments != 1)
        {
            throw new InvalidFiscalXmlException();
        }

        return strategy.Process(root);
    }
}

internal interface IFiscalXmlStrategy
{
    FiscalDocumentXmlResult Process(XElement root);
}

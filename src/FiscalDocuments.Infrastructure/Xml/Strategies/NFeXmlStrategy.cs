using System.Xml.Linq;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Domain.Enums;

namespace FiscalDocuments.Infrastructure.Xml.Strategies;

public sealed class NFeXmlStrategy : IFiscalXmlStrategy
{
    internal static readonly XNamespace Namespace = "http://www.portalfiscal.inf.br/nfe";

    FiscalDocumentXmlResult IFiscalXmlStrategy.Process(XElement root)
    {
        var document = root;
        XElement? protocol = null;
        if (root.Name == Namespace + "nfeProc")
        {
            FiscalXmlFields.Version(root, "4.00");
            document = FiscalXmlFields.Required(root, "NFe");
            protocol = FiscalXmlFields.Required(root, "protNFe");
            FiscalXmlFields.Version(protocol, "4.00");
        }

        var info = FiscalXmlFields.Required(document, "infNFe");
        FiscalXmlFields.Version(info, "4.00");
        var key = FiscalXmlFields.AccessKey(info, "NFe");
        if (protocol is not null
            && FiscalXmlFields.Text(FiscalXmlFields.Required(FiscalXmlFields.Required(protocol, "infProt"), "chNFe")) != key)
        {
            throw new InvalidFiscalXmlException();
        }

        var issuer = FiscalXmlFields.Required(info, "emit");
        var issuerId = FiscalXmlFields.TaxIdentifier(issuer, true, false, null, "CNPJ", "CPF")!;
        var recipient = FiscalXmlFields.TaxIdentifier(
            FiscalXmlFields.Optional(info, "dest"), false, false, "idEstrangeiro", "CNPJ", "CPF", "idEstrangeiro");
        var address = FiscalXmlFields.Optional(issuer, "enderEmit");
        var uf = address is null ? null : FiscalXmlFields.Optional(address, "UF");
        var issued = FiscalXmlFields.Date(FiscalXmlFields.Required(FiscalXmlFields.Required(info, "ide"), "dhEmi"));
        var total = FiscalXmlFields.Required(FiscalXmlFields.Required(info, "total"), "ICMSTot");
        var amount = FiscalXmlFields.Amount(FiscalXmlFields.Required(total, "vNF"));
        return FiscalXmlFields.Result(FiscalDocumentType.NFe, key, issuerId, recipient,
            uf is null ? null : FiscalXmlFields.Text(uf), issued, amount);
    }
}

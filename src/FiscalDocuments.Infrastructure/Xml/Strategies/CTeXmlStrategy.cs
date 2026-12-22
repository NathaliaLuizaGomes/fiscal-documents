using System.Xml.Linq;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Domain.Enums;

namespace FiscalDocuments.Infrastructure.Xml.Strategies;

public sealed class CTeXmlStrategy : IFiscalXmlStrategy
{
    internal static readonly XNamespace Namespace = "http://www.portalfiscal.inf.br/cte";

    FiscalDocumentXmlResult IFiscalXmlStrategy.Process(XElement root)
    {
        var document = root;
        XElement? protocol = null;
        if (root.Name == Namespace + "cteProc")
        {
            FiscalXmlFields.Version(root, "4.00");
            document = FiscalXmlFields.Required(root, "CTe");
            protocol = FiscalXmlFields.Required(root, "protCTe");
            FiscalXmlFields.Version(protocol, "4.00");
        }

        var info = FiscalXmlFields.Required(document, "infCte");
        FiscalXmlFields.Version(info, "4.00");
        var key = FiscalXmlFields.AccessKey(info, "CTe");
        if (protocol is not null
            && FiscalXmlFields.Text(FiscalXmlFields.Required(FiscalXmlFields.Required(protocol, "infProt"), "chCTe")) != key)
        {
            throw new InvalidFiscalXmlException();
        }

        var issuer = FiscalXmlFields.Required(info, "emit");
        var issuerId = FiscalXmlFields.TaxIdentifier(issuer, true, false, null, "CNPJ", "CPF")!;
        var recipient = FiscalXmlFields.TaxIdentifier(
            FiscalXmlFields.Optional(info, "dest"), false, false, "CNPJ", "CNPJ", "CPF");
        var address = FiscalXmlFields.Optional(issuer, "enderEmit");
        var uf = address is null ? null : FiscalXmlFields.Optional(address, "UF");
        var issued = FiscalXmlFields.Date(FiscalXmlFields.Required(FiscalXmlFields.Required(info, "ide"), "dhEmi"));
        var amount = FiscalXmlFields.Amount(FiscalXmlFields.Required(FiscalXmlFields.Required(info, "vPrest"), "vTPrest"));
        return FiscalXmlFields.Result(FiscalDocumentType.CTe, key, issuerId, recipient,
            uf is null ? null : FiscalXmlFields.Text(uf), issued, amount);
    }
}

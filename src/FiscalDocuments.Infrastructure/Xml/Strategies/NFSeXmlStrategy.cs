using System.Xml.Linq;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Domain.Enums;

namespace FiscalDocuments.Infrastructure.Xml.Strategies;

public sealed class NFSeXmlStrategy : IFiscalXmlStrategy
{
    internal static readonly XNamespace Namespace = "http://www.sped.fazenda.gov.br/nfse";

    FiscalDocumentXmlResult IFiscalXmlStrategy.Process(XElement root)
    {
        FiscalXmlFields.Version(root, "1.01");
        var info = FiscalXmlFields.Required(root, "infNFSe");
        var id = FiscalXmlFields.Attribute(info, "Id");
        if (!id.StartsWith("NFS", StringComparison.Ordinal) || id.Length != 53
            || id.AsSpan(3).ContainsAnyExceptInRange('0', '9'))
        {
            throw new InvalidFiscalXmlException();
        }

        var dps = FiscalXmlFields.Required(info, "DPS");
        FiscalXmlFields.Version(dps, "1.01");
        var declaration = FiscalXmlFields.Required(dps, "infDPS");
        var provider = FiscalXmlFields.Required(declaration, "prest");
        var issuer = FiscalXmlFields.TaxIdentifier(provider, true, true, null, "CNPJ", "CPF", "NIF", "cNaoNIF")!;
        var recipient = FiscalXmlFields.TaxIdentifier(
            FiscalXmlFields.Optional(declaration, "toma"), false, false, null, "CNPJ", "CPF", "NIF", "cNaoNIF");
        var issued = FiscalXmlFields.Date(FiscalXmlFields.Required(info, "dhProc"));
        var values = FiscalXmlFields.Required(FiscalXmlFields.Required(declaration, "valores"), "vServPrest");
        var amount = FiscalXmlFields.Amount(FiscalXmlFields.Required(values, "vServ"));
        return FiscalXmlFields.Result(FiscalDocumentType.NFSe, id[3..], issuer, recipient, null, issued, amount);
    }
}

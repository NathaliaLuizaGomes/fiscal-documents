using System.Globalization;
using System.Numerics;
using System.Xml.Linq;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.Infrastructure.Xml;

internal sealed class InvalidFiscalXmlException : Exception;
internal sealed class UnsupportedFiscalXmlException : Exception;

internal static class FiscalXmlFields
{
    internal static XElement Required(XElement parent, string localName) =>
        Optional(parent, localName) ?? throw new InvalidFiscalXmlException();

    internal static XElement? Optional(XElement parent, string localName)
    {
        var matches = parent.Elements().Where(x => x.Name.LocalName == localName).Take(2).ToArray();
        if (matches.Length > 1 || (matches.Length == 1 && matches[0].Name.Namespace != parent.Name.Namespace))
        {
            throw new InvalidFiscalXmlException();
        }

        return matches.SingleOrDefault();
    }

    internal static string Text(XElement element)
    {
        if (element.HasElements || string.IsNullOrWhiteSpace(element.Value))
        {
            throw new InvalidFiscalXmlException();
        }

        return element.Value;
    }

    internal static string Attribute(XElement element, string name) =>
        element.Attribute(name)?.Value is { Length: > 0 } value
            ? value
            : throw new InvalidFiscalXmlException();

    internal static void Version(XElement element, string expected)
    {
        if (Attribute(element, "versao") != expected)
        {
            throw new UnsupportedFiscalXmlException();
        }
    }

    internal static string AccessKey(XElement information, string prefix)
    {
        var id = Attribute(information, "Id");
        if (!id.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new InvalidFiscalXmlException();
        }

        var key = id[prefix.Length..];
        if (key.Length != 44
            || key.Take(6).Any(x => x is < '0' or > '9')
            || key.Skip(6).Take(12).Any(x => x is not (>= '0' and <= '9') and not (>= 'A' and <= 'Z'))
            || key.Skip(18).Any(x => x is < '0' or > '9'))
        {
            throw new InvalidFiscalXmlException();
        }

        if (key.Any(x => x is >= 'A' and <= 'Z'))
        {
            throw new UnsupportedFiscalXmlException();
        }

        return key;
    }

    internal static string? TaxIdentifier(
        XElement? parent, bool required, bool unsupportedWithoutId, string? emptyAllowedName, params string[] allowedNames)
    {
        if (parent is null)
        {
            return required ? throw new InvalidFiscalXmlException() : null;
        }

        string[] possibleNames = ["CNPJ", "CPF", "NIF", "cNaoNIF", "idEstrangeiro"];
        var present = possibleNames.Select(name => Optional(parent, name)).Where(x => x is not null).ToArray();
        if (present.Length != 1)
        {
            throw new InvalidFiscalXmlException();
        }

        if (!allowedNames.Contains(present[0]!.Name.LocalName, StringComparer.Ordinal))
        {
            throw new InvalidFiscalXmlException();
        }

        if (present[0]!.Name.LocalName == "cNaoNIF")
        {
            _ = Text(present[0]!);
            return unsupportedWithoutId ? throw new UnsupportedFiscalXmlException() : null;
        }

        if (present[0]!.Name.LocalName == emptyAllowedName
            && !present[0]!.HasElements && present[0]!.Value.Length == 0)
        {
            return null;
        }

        return Text(present[0]!);
    }

    internal static DateTimeOffset Date(XElement element)
    {
        var value = Text(element);
        if (value.Length is < 20 or > 33 || value.Any(char.IsWhiteSpace))
        {
            throw new InvalidFiscalXmlException();
        }

        string[] formats =
        [
            "yyyy-MM-dd'T'HH:mm:sszzz",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
        ];
        if (!DateTimeOffset.TryParseExact(value, formats, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var result))
        {
            throw new InvalidFiscalXmlException();
        }

        return result;
    }

    internal static decimal Amount(XElement element)
    {
        var text = Text(element);
        if (text.Length > 64 || text.Length == 0)
        {
            throw new InvalidFiscalXmlException();
        }

        var unsigned = text[0] is '-' or '+' ? text[1..] : text;
        var pieces = unsigned.Split('.');
        if (pieces.Length > 2 || pieces.Any(x => x.Length == 0 || x.Any(c => c is < '0' or > '9')))
        {
            throw new InvalidFiscalXmlException();
        }

        var fractional = pieces.Length == 2 ? pieces[1].TrimEnd('0') : string.Empty;
        var coefficient = (pieces[0] + fractional).TrimStart('0');
        if (fractional.Length > 28
            || (coefficient.Length > 0 && (!BigInteger.TryParse(coefficient, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var integer)
                || integer > new BigInteger(decimal.MaxValue)))
            || !decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var result))
        {
            throw new InvalidFiscalXmlException();
        }

        return result;
    }

    internal static FiscalDocumentXmlResult Result(
        FiscalDocumentType type, string key, string issuer, string? recipient,
        string? state, DateTimeOffset issuedAt, decimal amount)
    {
        try
        {
            var identity = type == FiscalDocumentType.NFSe
                ? FiscalIdentity.CreateNfse("nfse-nacional", key)
                : FiscalIdentity.Create(type, key);
            var data = FiscalDocumentAdministrativeData.Create(issuer, issuedAt, recipient, state, amount);
            return FiscalDocumentXmlResult.Success(identity, data);
        }
        catch (ArgumentException)
        {
            throw new InvalidFiscalXmlException();
        }
    }
}

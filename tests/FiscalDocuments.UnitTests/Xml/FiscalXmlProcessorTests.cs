using System.Globalization;
using System.Text;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Xml;
using FiscalDocuments.Infrastructure.Xml.Strategies;
using Microsoft.Extensions.DependencyInjection;

namespace FiscalDocuments.UnitTests.Xml;

[TestFixture]
[Category("Xml")]
public sealed class FiscalXmlProcessorTests
{
    private static FiscalXmlProcessor Processor() =>
        new(new FiscalXmlStrategyFactory(new NFeXmlStrategy(), new CTeXmlStrategy(), new NFSeXmlStrategy()));

    private static string Sample(string folder, string file) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "samples", "xml", folder, file));

    private static Task<FiscalDocumentXmlResult> Process(string xml) =>
        Processor().ProcessAsync(Encoding.UTF8.GetBytes(xml), CancellationToken.None);

    [TestCase("nfe", "nfe.xml", FiscalDocumentType.NFe, "01", "SP", "123.45", "00000000000")]
    [TestCase("nfe", "nfe-protocol.xml", FiscalDocumentType.NFe, "02", "SP", "123.45", null)]
    [TestCase("cte", "cte.xml", FiscalDocumentType.CTe, "03", "RJ", "25.50", null)]
    [TestCase("cte", "cte-protocol.xml", FiscalDocumentType.CTe, "04", "MG", "25.50", "00000000000002")]
    [TestCase("nfse", "nfse-nacional.xml", FiscalDocumentType.NFSe, "05", null, "87.25", "00000000000")]
    public async Task Process_RecognizedProfilesExtractExpectedFields(
        string folder, string file, FiscalDocumentType type, string identitySuffix,
        string? state, string amount, string? recipient)
    {
        var result = await Process(Sample(folder, file));

        Assert.That(result.Error, Is.Null);
        Assert.That(result.Identity!.Type, Is.EqualTo(type));
        Assert.That(result.Identity.CanonicalValue, Does.EndWith(identitySuffix));
        Assert.That(result.Identity.CanonicalValue, Does.Contain(new string('0', 20)));
        Assert.That(result.AdministrativeData!.RecipientTaxId, Is.EqualTo(recipient));
        Assert.That(result.AdministrativeData.StateCode, Is.EqualTo(state));
        Assert.That(result.AdministrativeData.TotalAmount, Is.EqualTo(decimal.Parse(amount, CultureInfo.InvariantCulture)));
        Assert.That(result.AdministrativeData.Description, Is.Null);
        Assert.That(result.AdministrativeData.IssuedAt.Offset,
            Is.EqualTo(file == "cte.xml" ? TimeSpan.Zero : TimeSpan.FromHours(-3)));
        Assert.That(result.AdministrativeData.IssuerTaxId,
            Is.EqualTo(file == "cte-protocol.xml" ? "00000000000" : "00000000000000"));
    }

    [Test]
    public async Task Process_NationalNfseUsesNationalScopeAndIssuedNoteIdentifier()
    {
        var result = await Process(Sample("nfse", "nfse-nacional.xml"));
        Assert.That(result.Identity!.CanonicalValue,
            Is.EqualTo("NFSE|13:nfse-nacional|50:" + new string('0', 49) + "5"));
        Assert.That(result.AdministrativeData!.IssuedAt,
            Is.EqualTo(new DateTimeOffset(2025, 1, 2, 10, 30, 0, TimeSpan.FromHours(-3))));
    }

    [Test]
    public async Task Process_NfseUsesGenerationTimeInsteadOfDifferentDpsEmissionTime()
    {
        var xml = Sample("nfse", "nfse-nacional.xml").Replace("<infDPS>",
            "<infDPS><dhEmi>2024-12-30T09:00:00-03:00</dhEmi>", StringComparison.Ordinal);

        var result = await Process(xml);

        Assert.That(result.Error, Is.Null);
        Assert.That(result.AdministrativeData!.IssuedAt,
            Is.EqualTo(new DateTimeOffset(2025, 1, 2, 10, 30, 0, TimeSpan.FromHours(-3))));
    }

    [Test]
    public async Task Process_CteMapsRecipientNotSender()
    {
        var xml = Sample("cte", "cte.xml").Replace("<vPrest>",
            "<dest><CNPJ>00000000000009</CNPJ></dest><vPrest>", StringComparison.Ordinal);
        var result = await Process(xml);
        Assert.That(result.AdministrativeData!.RecipientTaxId, Is.EqualTo("00000000000009"));
    }

    [TestCase("nfe", "nfe.xml", "<CPF>00000000000</CPF>", "<idEstrangeiro/>")]
    [TestCase("cte", "cte-protocol.xml", "<CNPJ>00000000000002</CNPJ>", "<CNPJ/>")]
    public async Task Process_EmptyRecipientIdentifierAllowedBySchemaIsNull(
        string folder, string file, string original, string replacement)
    {
        var result = await Process(Sample(folder, file).Replace(original, replacement, StringComparison.Ordinal));
        Assert.That(result.Error, Is.Null);
        Assert.That(result.AdministrativeData!.RecipientTaxId, Is.Null);
    }

    [TestCase("nfe", "nfe.xml", "NFe", "1")]
    [TestCase("cte", "cte.xml", "CTe", "3")]
    public async Task Process_AlphanumericAccessKeyIsUnsupported(
        string folder, string file, string prefix, string suffix)
    {
        var original = prefix + new string('0', 43) + suffix;
        var changed = prefix + new string('0', 6) + "A" + new string('0', 36) + suffix;
        var result = await Process(Sample(folder, file).Replace(original, changed, StringComparison.Ordinal));
        Assert.That(result.Error, Is.EqualTo(XmlProcessingError.UnsupportedDocumentType));
        Assert.That(result.Identity, Is.Null);
    }

    [TestCase("nfe", "nfe.xml")]
    [TestCase("cte", "cte.xml")]
    [TestCase("nfse", "nfse-nacional.xml")]
    public async Task Process_AlphanumericAdministrativeTaxIdentifierIsPreserved(string folder, string file)
    {
        var xml = Sample(folder, file).Replace(
            "<CNPJ>00000000000000</CNPJ>", "<CNPJ>AB000000000000</CNPJ>", StringComparison.Ordinal);
        var result = await Process(xml);
        Assert.That(result.AdministrativeData!.IssuerTaxId, Is.EqualTo("AB000000000000"));
    }

    [Test]
    public async Task Process_NfseProviderWithoutTaxIdIsUnsupported()
    {
        var xml = Sample("nfse", "nfse-nacional.xml")
            .Replace("<CNPJ>00000000000000</CNPJ>", "<cNaoNIF>2</cNaoNIF>", StringComparison.Ordinal);
        var result = await Process(xml);
        Assert.That(result.Error, Is.EqualTo(XmlProcessingError.UnsupportedDocumentType));
        Assert.That(result.Identity, Is.Null);
    }

    [Test]
    public async Task Process_NfseForeignRecipientWithoutTaxIdRemainsNull()
    {
        var xml = Sample("nfse", "nfse-nacional.xml")
            .Replace("<CPF>00000000000</CPF>", "<cNaoNIF>2</cNaoNIF>", StringComparison.Ordinal);
        var result = await Process(xml);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.AdministrativeData!.RecipientTaxId, Is.Null);
    }

    [Test]
    public async Task Process_NfseForeignProviderUsesNif()
    {
        var xml = Sample("nfse", "nfse-nacional.xml")
            .Replace("<CNPJ>00000000000000</CNPJ>", "<NIF>SYNTHETIC123</NIF>", StringComparison.Ordinal);
        var result = await Process(xml);
        Assert.That(result.AdministrativeData!.IssuerTaxId, Is.EqualTo("SYNTHETIC123"));
    }

    [TestCase("nfe", "nfe.xml", "versao=\"4.00\"", "versao=\"3.10\"", XmlProcessingError.UnsupportedDocumentType)]
    [TestCase("nfse", "nfse-nacional.xml", "versao=\"1.01\"", "versao=\"1.02\"", XmlProcessingError.UnsupportedDocumentType)]
    [TestCase("nfe", "nfe.xml", "http://www.portalfiscal.inf.br/nfe", "urn:wrong", XmlProcessingError.UnsupportedDocumentType)]
    [TestCase("nfe", "nfe.xml", "<NFe ", "<evento ", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "<dhEmi>2025-01-02T10:30:00-03:00</dhEmi>", "", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "NFe00000000000000000000000000000000000000000001", "NFe123", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "2025-01-02T10:30:00-03:00", "2025-02-31T10:30:00-03:00", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "2025-01-02T10:30:00-03:00", "2025-01-02T10:30:00", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "2025-01-02T10:30:00-03:00", "2025-01-02T10:30:00.12345678-03:00", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "123.45", "1,23", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "123.45", "0.00000000000000000000000000001", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "123.45", "79228162514264337593543950336", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "<vNF>123.45</vNF>", "<vNF>1.00</vNF><vNF>2.00</vNF>", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "<emit>", "<emit xmlns=\"urn:wrong\">", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "<emit>", "<emit><CNPJ>00000000000000</CNPJ></emit><emit>", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "<CNPJ>00000000000000</CNPJ>", "<idEstrangeiro>synthetic</idEstrangeiro>", XmlProcessingError.InvalidXml)]
    [TestCase("cte", "cte-protocol.xml", "<CNPJ>00000000000002</CNPJ>", "<idEstrangeiro>synthetic</idEstrangeiro>", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "<CPF>00000000000</CPF>", "", XmlProcessingError.InvalidXml)]
    [TestCase("cte", "cte-protocol.xml", "<CNPJ>00000000000002</CNPJ>", "", XmlProcessingError.InvalidXml)]
    [TestCase("nfse", "nfse-nacional.xml", "<CPF>00000000000</CPF>", "", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe.xml", "</NFe>", "<NFe xmlns=\"http://www.portalfiscal.inf.br/nfe\"/></NFe>", XmlProcessingError.InvalidXml)]
    [TestCase("nfe", "nfe-protocol.xml", "<chNFe>00000000000000000000000000000000000000000002</chNFe>", "<chNFe>00000000000000000000000000000000000000000001</chNFe>", XmlProcessingError.InvalidXml)]
    [TestCase("cte", "cte-protocol.xml", "<chCTe>00000000000000000000000000000000000000000004</chCTe>", "<chCTe>00000000000000000000000000000000000000000003</chCTe>", XmlProcessingError.InvalidXml)]
    public async Task Process_InvalidOrUnsupportedStructuresReturnTypedError(
        string folder, string file, string before, string after, XmlProcessingError expected)
    {
        var xml = Sample(folder, file);
        Assert.That(xml, Does.Contain(before));
        var result = await Process(xml.Replace(before, after, StringComparison.Ordinal));
        Assert.That(result.Error, Is.EqualTo(expected));
        Assert.That(result.Identity, Is.Null);
        Assert.That(result.AdministrativeData, Is.Null);
    }

    [TestCase("")]
    [TestCase("<a>")]
    [TestCase("<a/><b/>")]
    public async Task Process_MalformedOrEmptyXmlIsInvalid(string xml)
    {
        var result = await Process(xml);
        Assert.That(result.Error, Is.EqualTo(XmlProcessingError.InvalidXml));
    }

    [TestCase("invalid trailing text")]
    [TestCase("<anotherRoot/>")]
    public async Task Process_InvalidContentAfterRecognizedRootIsRejected(string trailingContent)
    {
        var result = await Process(Sample("nfe", "nfe.xml") + trailingContent);

        Assert.That(result.Error, Is.EqualTo(XmlProcessingError.InvalidXml));
        Assert.That(result.Identity, Is.Null);
    }

    [TestCase("<unknown/>")]
    [TestCase("<DPS xmlns=\"http://www.sped.fazenda.gov.br/nfse\" versao=\"1.01\"/>")]
    [TestCase("<evento xmlns=\"http://www.portalfiscal.inf.br/nfe\"/>")]
    [TestCase("<enviNFe xmlns=\"http://www.portalfiscal.inf.br/nfe\"/>")]
    public async Task Process_AuxiliaryOrUnknownDocumentIsUnsupported(string xml)
    {
        var result = await Process(xml);
        Assert.That(result.Error, Is.EqualTo(XmlProcessingError.UnsupportedDocumentType));
    }

    [TestCase("<!DOCTYPE a [<!ENTITY x 'test'>]><a>&x;</a>")]
    [TestCase("<!DOCTYPE a SYSTEM 'file:///nonexistent-synthetic-dtd'><a/>")]
    [TestCase("<!DOCTYPE a [<!ENTITY x SYSTEM 'file:///nonexistent-synthetic-entity'>]><a>&x;</a>")]
    [TestCase("<!DOCTYPE a [<!ENTITY x '123'><!ENTITY y '&x;&x;&x;&x;'>]><a>&y;</a>")]
    public async Task Process_DtdAndEntitiesAreRejected(string xml)
    {
        var result = await Process(xml);
        Assert.That(result.Error, Is.EqualTo(XmlProcessingError.InvalidXml));
    }

    [Test]
    public async Task Process_ExternalReferenceIsNeverLoaded()
    {
        var xml = Sample("nfe", "nfe.xml").Replace("<ide>",
            "<xi:include xmlns:xi=\"http://www.w3.org/2001/XInclude\" href=\"file:///nonexistent-synthetic\"/><ide>",
            StringComparison.Ordinal);
        var result = await Process(xml);
        Assert.That(result.Error, Is.Null);
    }

    [Test]
    public async Task Process_SchemaLocationsAreNotLoaded()
    {
        var xml = Sample("nfe", "nfe.xml").Replace("<NFe ",
            "<NFe xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" "
            + "xsi:schemaLocation=\"http://www.portalfiscal.inf.br/nfe file:///nonexistent-synthetic.xsd\" "
            + "xsi:noNamespaceSchemaLocation=\"file:///nonexistent-synthetic.xsd\" ",
            StringComparison.Ordinal);

        var result = await Process(xml);

        Assert.That(result.Error, Is.Null);
    }

    [Test]
    public async Task Process_FragmentedTextDoesNotCauseExcessiveAllocations()
    {
        var fragments = string.Concat(Enumerable.Repeat("<![CDATA[" + new string('x', 64) + "]]>", 4_000));
        var xml = Sample("nfe", "nfe.xml").Replace("</NFe>",
            "<extra>" + fragments + "</extra></NFe>", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(xml);
        var processor = Processor();
        var before = GC.GetTotalAllocatedBytes(precise: true);

        var result = await processor.ProcessAsync(bytes, CancellationToken.None);

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.That(result.Error, Is.Null);
        Assert.That(allocated, Is.LessThan(100L * 1024 * 1024));
    }

    [Test]
    public async Task Process_TextSplitAcrossCdataPreservesExtractedValue()
    {
        var xml = Sample("nfe", "nfe.xml").Replace("<vNF>123.45</vNF>",
            "<vNF>12<![CDATA[3.]]>45</vNF>", StringComparison.Ordinal);

        var result = await Process(xml);

        Assert.That(result.Error, Is.Null);
        Assert.That(result.AdministrativeData!.TotalAmount, Is.EqualTo(123.45m));
    }

    [Test]
    public async Task Process_ExcessiveDepthIsRejectedBeforeMaterialization()
    {
        var xml = "<root>" + string.Concat(Enumerable.Repeat("<a>", FiscalXmlProcessor.MaximumDepth))
            + string.Concat(Enumerable.Repeat("</a>", FiscalXmlProcessor.MaximumDepth)) + "</root>";
        Assert.That((await Process(xml)).Error, Is.EqualTo(XmlProcessingError.InvalidXml));
    }

    [Test]
    public async Task Process_MaximumDepthIsAllowed()
    {
        var nested = string.Concat(Enumerable.Repeat("<a>", FiscalXmlProcessor.MaximumDepth - 1))
            + string.Concat(Enumerable.Repeat("</a>", FiscalXmlProcessor.MaximumDepth - 1));
        var xml = Sample("nfe", "nfe.xml").Replace("</NFe>", nested + "</NFe>", StringComparison.Ordinal);
        Assert.That((await Process(xml)).Error, Is.Null);
    }

    [Test]
    public async Task Process_ExcessiveCharactersAreRejected()
    {
        const string prefix = "<root><!--";
        const string suffix = "--></root>";
        var xml = prefix + new string('x', (int)FiscalXmlProcessor.MaximumCharacters + 1 - prefix.Length - suffix.Length) + suffix;
        Assert.That((await Process(xml)).Error, Is.EqualTo(XmlProcessingError.InvalidXml));
    }

    [Test]
    public async Task Process_MaximumCharactersAreAllowed()
    {
        const string prefix = "<root><!--";
        const string suffix = "--></root>";
        var xml = prefix + new string('x', (int)FiscalXmlProcessor.MaximumCharacters - prefix.Length - suffix.Length) + suffix;
        Assert.That((await Process(xml)).Error, Is.EqualTo(XmlProcessingError.UnsupportedDocumentType));
    }

    [Test]
    public async Task Process_ExcessiveElementsAreRejected()
    {
        var xml = "<root>" + string.Concat(Enumerable.Repeat("<a/>", FiscalXmlProcessor.MaximumElements)) + "</root>";
        Assert.That((await Process(xml)).Error, Is.EqualTo(XmlProcessingError.InvalidXml));
    }

    [Test]
    public async Task Process_MaximumElementsAreAllowed()
    {
        var xml = "<root>" + string.Concat(Enumerable.Repeat("<a/>", FiscalXmlProcessor.MaximumElements - 1)) + "</root>";
        Assert.That((await Process(xml)).Error, Is.EqualTo(XmlProcessingError.UnsupportedDocumentType));
    }

    [TestCase(0, XmlProcessingError.UnsupportedDocumentType)]
    [TestCase(1, XmlProcessingError.InvalidXml)]
    public async Task Process_NodeLimitIsEnforced(int extraNodes, XmlProcessingError expected)
    {
        var xml = "<root>" + string.Concat(Enumerable.Repeat("<!--x-->", FiscalXmlProcessor.MaximumNodes - 2 + extraNodes))
            + "</root>";
        Assert.That((await Process(xml)).Error, Is.EqualTo(expected));
    }

    [TestCase("utf-8")]
    [TestCase("utf-16")]
    [TestCase("iso-8859-1")]
    public async Task Process_RespectsDeclaredEncodingAndBom(string encodingName)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        var xml = Sample("nfe", "nfe.xml").Replace("encoding=\"utf-8\"", $"encoding=\"{encodingName}\"", StringComparison.Ordinal);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(xml)).ToArray();
        var result = await Processor().ProcessAsync(bytes, CancellationToken.None);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Identity!.Type, Is.EqualTo(FiscalDocumentType.NFe));
    }

    [Test]
    public async Task Process_IsCultureIndependentAndPreservesUtcAndFractionalTicks()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            var xml = Sample("nfe", "nfe.xml").Replace(
                "2025-01-02T10:30:00-03:00", "2025-01-02T10:30:00.1234567Z", StringComparison.Ordinal);
            var result = await Process(xml);
            Assert.That(result.AdministrativeData!.TotalAmount, Is.EqualTo(123.45m));
            Assert.That(result.AdministrativeData.IssuedAt.Offset, Is.EqualTo(TimeSpan.Zero));
            Assert.That(result.AdministrativeData.IssuedAt.Ticks % TimeSpan.TicksPerSecond, Is.EqualTo(1_234_567));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Test]
    public void Process_PreCancelledPropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await Processor().ProcessAsync(Encoding.UTF8.GetBytes("<a/>"), cancellation.Token));
    }

    [Test]
    public void Infrastructure_ResolvesRealXmlProcessor()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure("Host=localhost;Database=synthetic");
        using var provider = services.BuildServiceProvider();
        Assert.That(provider.GetRequiredService<IFiscalDocumentXmlProcessor>(), Is.InstanceOf<FiscalXmlProcessor>());
    }

    [Test]
    public async Task Process_InvalidInputDoesNotExposeSyntheticContent()
    {
        const string marker = "synthetic-sensitive-marker";
        var result = await Process("<NFe>" + marker);
        Assert.That(result.Error, Is.EqualTo(XmlProcessingError.InvalidXml));
        Assert.That(result.ToString(), Does.Not.Contain(marker));
    }
}

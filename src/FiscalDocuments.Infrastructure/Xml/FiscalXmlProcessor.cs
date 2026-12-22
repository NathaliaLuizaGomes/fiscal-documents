using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using FiscalDocuments.Application.Abstractions.Xml;

namespace FiscalDocuments.Infrastructure.Xml;

public sealed class FiscalXmlProcessor(FiscalXmlStrategyFactory factory) : IFiscalDocumentXmlProcessor
{
    public const long MaximumCharacters = 5 * 1024 * 1024;
    public const int MaximumDepth = 128;
    public const int MaximumElements = 100_000;
    public const int MaximumNodes = 200_000;

    public async Task<FiscalDocumentXmlResult> ProcessAsync(
        ReadOnlyMemory<byte> originalContent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var segment = MemoryMarshal.TryGetArray(originalContent, out var array)
                ? array
                : new ArraySegment<byte>(originalContent.ToArray());
            using var stream = new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false);
            var settings = new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumCharacters,
                ConformanceLevel = ConformanceLevel.Document,
                ValidationType = ValidationType.None
            };
            using var reader = XmlReader.Create(stream, settings);
            var root = await ReadRootAsync(reader, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return factory.Process(root);
        }
        catch (XmlException)
        {
            return FiscalDocumentXmlResult.Failure(XmlProcessingError.InvalidXml);
        }
        catch (InvalidFiscalXmlException)
        {
            return FiscalDocumentXmlResult.Failure(XmlProcessingError.InvalidXml);
        }
        catch (UnsupportedFiscalXmlException)
        {
            return FiscalDocumentXmlResult.Failure(XmlProcessingError.UnsupportedDocumentType);
        }
    }

    private static async Task<XElement> ReadRootAsync(XmlReader reader, CancellationToken cancellationToken)
    {
        XElement? root = null;
        XElement? current = null;
        var elementCount = 0;
        var nodeCount = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await reader.ReadAsync())
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (++nodeCount > MaximumNodes)
            {
                throw new InvalidFiscalXmlException();
            }

            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (reader.Depth >= MaximumDepth || ++elementCount > MaximumElements)
                    {
                        throw new InvalidFiscalXmlException();
                    }

                    var element = new XElement(XName.Get(reader.LocalName, reader.NamespaceURI));
                    var id = reader.GetAttribute("Id", string.Empty);
                    if (id is not null)
                    {
                        element.Add(new XAttribute("Id", id));
                    }

                    var version = reader.GetAttribute("versao", string.Empty);
                    if (version is not null)
                    {
                        element.Add(new XAttribute("versao", version));
                    }

                    if (current is null)
                    {
                        if (root is not null)
                        {
                            throw new InvalidFiscalXmlException();
                        }

                        root = element;
                    }
                    else
                    {
                        current.Add(element);
                    }

                    if (!reader.IsEmptyElement)
                    {
                        current = element;
                    }

                    break;
                case XmlNodeType.EndElement:
                    current = current?.Parent;
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.SignificantWhitespace:
                case XmlNodeType.Whitespace:
                    current?.Add(new XText(reader.Value));
                    break;
            }
        }

        return root ?? throw new InvalidFiscalXmlException();
    }
}

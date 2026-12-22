using System.Security.Cryptography;
using System.Text;
using FiscalDocuments.Application;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [TestCase("nfe", "nfe.xml", FiscalDocumentType.NFe, "SP", "123.45")]
    [TestCase("cte", "cte.xml", FiscalDocumentType.CTe, "RJ", "25.50")]
    [TestCase("nfse", "nfse-nacional.xml", FiscalDocumentType.NFSe, null, "87.25")]
    [Category("Xml")]
    public async Task XmlIngestion_RealProcessorPersistsOriginalAndIsIdempotent(
        string folder, string file, FiscalDocumentType type, string? state, string amount)
    {
        var xml = await File.ReadAllTextAsync(Path.Combine(
            TestContext.CurrentContext.TestDirectory, "samples", "xml", folder, file));
        var encoding = type == FiscalDocumentType.NFSe ? Encoding.Unicode : Encoding.UTF8;
        if (type == FiscalDocumentType.NFSe)
        {
            xml = xml.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.Ordinal);
        }

        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(xml)).ToArray();
        var changed = encoding.GetPreamble().Concat(encoding.GetBytes(xml + "\n<!-- synthetic change -->")).ToArray();
        var logs = new CapturedLogs();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs));
        services.AddApplication();
        services.AddInfrastructure(container.GetConnectionString());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var created = await sender.Send(new IngestFiscalDocumentCommand(bytes));
        var repeated = await sender.Send(new IngestFiscalDocumentCommand(bytes));
        var conflict = await sender.Send(new IngestFiscalDocumentCommand(changed));

        Assert.That(created.IsSuccess, Is.True);
        Assert.That(created.Value.Status, Is.EqualTo(IngestStatus.Created));
        Assert.That(repeated.Value.Status, Is.EqualTo(IngestStatus.AlreadyExists));
        Assert.That(repeated.Value.DocumentId, Is.EqualTo(created.Value.DocumentId));
        Assert.That(conflict.Error, Is.EqualTo(ApplicationError.FiscalIdentityConflict));
        await using var verify = CreateContext();
        var saved = await verify.FiscalDocuments.SingleAsync();
        var content = await verify.FiscalDocumentContents.SingleAsync();
        var message = await verify.OutboxMessages.SingleAsync();
        var details = await new FiscalDocumentReadStore(verify).GetByIdAsync(saved.Id, CancellationToken.None);
        Assert.That(saved.Id, Is.EqualTo(created.Value.DocumentId));
        Assert.That(saved.DocumentType, Is.EqualTo((int)type));
        Assert.That(saved.ContentHash, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(bytes))));
        Assert.That(content.OriginalContent, Is.EqualTo(bytes));
        Assert.That(message.DocumentId, Is.EqualTo(saved.Id));
        Assert.That(details!.IssuerTaxId, Is.EqualTo("00000000000000"));
        Assert.That(details.StateCode, Is.EqualTo(state));
        Assert.That(details.TotalAmount, Is.EqualTo(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.That(details.Description, Is.Null);
        Assert.That(logs.Messages.Any(x => x.Contains(nameof(IngestFiscalDocumentCommand), StringComparison.Ordinal)), Is.True);
        var captured = string.Join('\n', logs.Messages);
        Assert.That(captured.Contains(xml, StringComparison.Ordinal), Is.False);
        Assert.That(captured.Contains("00000000000000", StringComparison.Ordinal), Is.False);
        Assert.That(captured.Contains(saved.ContentHash, StringComparison.Ordinal), Is.False);
    }

    [TestCase("<NFe>")]
    [TestCase("<!DOCTYPE a [<!ENTITY x SYSTEM 'file:///nonexistent-synthetic'>]><a>&x;</a>")]
    [Category("Xml")]
    public async Task XmlIngestion_InvalidOrUnsafeContentPersistsNothing(string xml)
    {
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddInfrastructure(container.GetConnectionString());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var result = await sender.Send(new IngestFiscalDocumentCommand(Encoding.UTF8.GetBytes(xml)));

        Assert.That(result.Error, Is.EqualTo(ApplicationError.InvalidXml));
        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocuments.CountAsync(), Is.Zero);
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.Zero);
        Assert.That(await verify.OutboxMessages.CountAsync(), Is.Zero);
    }

    [Test]
    [Category("Xml")]
    public async Task XmlIngestion_ContentOverApplicationByteLimitPersistsNothing()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddInfrastructure(container.GetConnectionString());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        var result = await sender.Send(new IngestFiscalDocumentCommand(
            new byte[IngestFiscalDocumentCommandHandler.DefaultMaximumBytes + 1]));

        Assert.That(result.Error, Is.EqualTo(ApplicationError.DocumentTooLarge));
        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocuments.CountAsync(), Is.Zero);
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.Zero);
        Assert.That(await verify.OutboxMessages.CountAsync(), Is.Zero);
    }
}

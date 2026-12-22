using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.UnitTests.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FiscalDocuments.UnitTests.Messaging;

[TestFixture]
[Category("Messaging")]
public sealed class RabbitMqOptionsTests
{
    private static RabbitMqOptions ValidOptions() => new()
    {
        VirtualHost = "synthetic",
        UserName = "synthetic",
        Password = "synthetic-secret"
    };

    [Test]
    public void Registration_InvalidConfigurationIsRejectedWithoutExposingPassword()
    {
        var options = ValidOptions();
        options.Port = 0;
        var services = new ServiceCollection();

        var exception = Assert.Throws<ArgumentException>(() => services.AddRabbitMqPublishing(options));

        Assert.That(exception!.Message, Does.Not.Contain(options.Password));
        Assert.That(services, Is.Empty);
    }

    [Test]
    public void Options_JsonAndTextDoNotExposePassword()
    {
        var options = ValidOptions();

        Assert.That(JsonSerializer.Serialize(options), Does.Not.Contain(options.Password));
        Assert.That(options.ToString(), Does.Not.Contain(options.Password));
    }

    [Test]
    public void Registration_MissingRequiredSettingsAreRejected()
    {
        var missingHost = ValidOptions();
        missingHost.Host = "";
        var missingVhost = ValidOptions();
        missingVhost.VirtualHost = "";
        var missingUser = ValidOptions();
        missingUser.UserName = "";
        var missingPassword = ValidOptions();
        missingPassword.Password = "";
        var missingQueue = ValidOptions();
        missingQueue.Queue = "";

        foreach (var options in new[] { missingHost, missingVhost, missingUser, missingPassword, missingQueue })
        {
            Assert.Throws<ArgumentException>(() => new ServiceCollection().AddRabbitMqPublishing(options));
        }
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void Registration_NonPositiveTimeoutIsRejected(int seconds)
    {
        var options = ValidOptions();
        options.Timeout = TimeSpan.FromSeconds(seconds);

        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddRabbitMqPublishing(options));
    }

    [Test]
    public async Task Publish_PreCancelledPropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await using var publisher = new RabbitMqEventPublisher(ValidOptions(), NullLogger<RabbitMqEventPublisher>.Instance);
        var ingestionEvent = new FiscalDocumentIngested(
            Guid.NewGuid(), Guid.NewGuid(), FiscalDocumentType.NFe, DateTimeOffset.UtcNow, 1);

        Assert.That(async () => await publisher.PublishAsync(ingestionEvent, cts.Token),
            Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task Publish_InvalidEventIsRejectedBeforeConnection()
    {
        await using var publisher = new RabbitMqEventPublisher(ValidOptions(), NullLogger<RabbitMqEventPublisher>.Instance);
        var invalidEvent = new FiscalDocumentIngested(
            Guid.Empty, Guid.NewGuid(), FiscalDocumentType.NFe, DateTimeOffset.UtcNow, 1);

        Assert.ThrowsAsync<ArgumentException>(async () => await publisher.PublishAsync(invalidEvent, CancellationToken.None));
    }

    [Test]
    public async Task Publish_ConnectionHandshakeTimeoutIsUnavailable()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var options = ValidOptions();
            options.Host = IPAddress.Loopback.ToString();
            options.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            options.Timeout = TimeSpan.FromSeconds(1);
            using var logs = new CapturingLoggerProvider();
            await using var publisher = new RabbitMqEventPublisher(options, logs.CreateTypedLogger<RabbitMqEventPublisher>());
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var accepted = listener.AcceptTcpClientAsync(guard.Token);
            var publication = publisher.PublishAsync(
                new FiscalDocumentIngested(Guid.NewGuid(), Guid.NewGuid(), FiscalDocumentType.NFe, DateTimeOffset.UtcNow, 1),
                CancellationToken.None);
            using var client = await accepted;

            var result = await publication.WaitAsync(guard.Token);

            Assert.That(result, Is.EqualTo(PublicationStatus.Unavailable));
            Assert.That(logs.Entries.Any(entry => entry.Message.Contains("Timeout", StringComparison.Ordinal)), Is.True);
            Assert.That(logs.Entries.All(entry => !entry.Message.Contains(options.Password, StringComparison.Ordinal)), Is.True);
            Assert.That(logs.Entries.All(entry => entry.Exception is null), Is.True);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task Publish_CancelDuringConnectionPropagatesCancellation()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var options = ValidOptions();
            options.Host = IPAddress.Loopback.ToString();
            options.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            await using var publisher = new RabbitMqEventPublisher(options, NullLogger<RabbitMqEventPublisher>.Instance);
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var cancellation = new CancellationTokenSource();
            var accepted = listener.AcceptTcpClientAsync(guard.Token);
            var publication = publisher.PublishAsync(
                new FiscalDocumentIngested(Guid.NewGuid(), Guid.NewGuid(), FiscalDocumentType.NFe, DateTimeOffset.UtcNow, 1),
                cancellation.Token);
            using var client = await accepted;
            cancellation.Cancel();

            Assert.That(async () => await publication.WaitAsync(guard.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task Registration_OnlyCreatesPublisherWhenExplicitlyRequested()
    {
        var services = new ServiceCollection();
        services.AddRabbitMqPublishing(ValidOptions());
        await using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<RabbitMqEventPublisher>();
        var second = provider.GetRequiredService<RabbitMqEventPublisher>();
        Assert.That(first, Is.Not.Null);
        Assert.That(second, Is.SameAs(first));
    }
}

using System.Text.Json;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Testcontainers.RabbitMq;

namespace FiscalDocuments.IntegrationTests.RabbitMq;

[TestFixture]
[Category("Messaging")]
[Category("RabbitMq")]
[NonParallelizable]
public sealed class RabbitMqPublishingTests
{
    private const string UserName = "fiscal_test";
    private const string VirtualHost = "fiscal_test";
    private readonly string password = Guid.NewGuid().ToString("N");
    private RabbitMqContainer container = null!;

    [OneTimeSetUp]
    public async Task StartBroker()
    {
        container = new RabbitMqBuilder("rabbitmq:4.4.2-management-alpine")
            .WithUsername(UserName)
            .WithPassword(password)
            .WithEnvironment("RABBITMQ_DEFAULT_VHOST", VirtualHost)
            .WithCreateParameterModifier(parameters =>
            {
                var bindings = parameters.HostConfig?.PortBindings
                    ?? throw new InvalidOperationException("The RabbitMQ port binding is missing.");
                foreach (var binding in bindings.Values.SelectMany(x => x))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            .WithLabel("fiscaldocuments.phase5a", "true")
            .Build();
        try
        {
            await container.StartAsync();
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    [OneTimeTearDown]
    public async Task StopBroker()
    {
        if (container is not null)
        {
            await container.DisposeAsync();
        }
    }

    [Test]
    public async Task Publish_ConfirmsPersistentMinimalEventAndDeclaresTopologyIdempotently()
    {
        var options = Options();
        var firstEvent = Event();
        var secondEvent = Event();
        await using var first = Publisher(options);
        await using var second = Publisher(options);

        var firstResult = await first.PublishAsync(firstEvent, CancellationToken.None);
        var secondResult = await second.PublishAsync(secondEvent, CancellationToken.None);

        Assert.That(firstResult, Is.EqualTo(PublicationStatus.Confirmed));
        Assert.That(secondResult, Is.EqualTo(PublicationStatus.Confirmed));
        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        var declaration = await channel.QueueDeclarePassiveAsync(options.Queue);
        Assert.That(declaration.MessageCount, Is.EqualTo(2));
        var message = await channel.BasicGetAsync(options.Queue, autoAck: true);
        Assert.That(message, Is.Not.Null);
        Assert.That(message!.BasicProperties.MessageId, Is.EqualTo(firstEvent.EventId.ToString("D")));
        Assert.That(message.BasicProperties.Type, Is.EqualTo("fiscal_document_ingested"));
        Assert.That(message.BasicProperties.ContentType, Is.EqualTo("application/json"));
        Assert.That(message.BasicProperties.ContentEncoding, Is.EqualTo("utf-8"));
        Assert.That(message.BasicProperties.Persistent, Is.True);
        using var payload = JsonDocument.Parse(message.Body);
        var root = payload.RootElement;
        Assert.That(root.EnumerateObject().Select(x => x.Name),
            Is.EquivalentTo(new[] { "eventId", "documentId", "documentType", "occurredAt", "eventVersion" }));
        Assert.That(root.GetProperty("eventId").GetGuid(), Is.EqualTo(firstEvent.EventId));
        Assert.That(root.GetProperty("documentId").GetGuid(), Is.EqualTo(firstEvent.DocumentId));
        Assert.That(root.GetProperty("documentType").GetInt32(), Is.EqualTo((int)firstEvent.DocumentType));
        Assert.That(root.GetProperty("occurredAt").GetDateTimeOffset().EqualsExact(firstEvent.OccurredAt), Is.True);
        Assert.That(root.GetProperty("eventVersion").GetInt32(), Is.EqualTo(firstEvent.EventVersion));
    }

    [Test]
    public async Task Publish_UnboundQueueReturnsUnroutableInsteadOfConfirmed()
    {
        var options = Options();
        await using var publisher = Publisher(options);
        Assert.That(await publisher.PublishAsync(Event(), CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));
        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueueUnbindAsync(options.Queue, options.Exchange, options.RoutingKey);

        var result = await publisher.PublishAsync(Event(), CancellationToken.None);

        Assert.That(result, Is.EqualTo(PublicationStatus.Unroutable));
        var queue = await channel.QueueDeclarePassiveAsync(options.Queue);
        Assert.That(queue.MessageCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Publish_DeclaresDurableQueueAndExchange()
    {
        var options = Options();
        await using var publisher = Publisher(options);
        Assert.That(await publisher.PublishAsync(Event(), CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));
        await using var connection = await Connect();
        await using var queueChannel = await connection.CreateChannelAsync();
        await using var exchangeChannel = await connection.CreateChannelAsync();

        var queueError = Assert.ThrowsAsync<OperationInterruptedException>(
            async () => await queueChannel.QueueDeclareAsync(options.Queue, durable: false, exclusive: false, autoDelete: false));
        var exchangeError = Assert.ThrowsAsync<OperationInterruptedException>(
            async () => await exchangeChannel.ExchangeDeclareAsync(options.Exchange, ExchangeType.Direct, durable: false));

        Assert.That(queueError!.ShutdownReason!.ReplyCode, Is.EqualTo(406));
        Assert.That(exchangeError!.ShutdownReason!.ReplyCode, Is.EqualTo(406));
    }

    [Test]
    public async Task Publish_InvalidCredentialsReturnsUnavailable()
    {
        var options = Options();
        options.Password = "invalid-synthetic-password";
        await using var publisher = Publisher(options);

        var result = await publisher.PublishAsync(Event(), CancellationToken.None);

        Assert.That(result, Is.EqualTo(PublicationStatus.Unavailable));
    }

    [Test]
    public async Task Publish_RepeatedEventPreservesMessageId()
    {
        var options = Options();
        var ingestionEvent = Event();
        await using var publisher = Publisher(options);

        Assert.That(await publisher.PublishAsync(ingestionEvent, CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));
        Assert.That(await publisher.PublishAsync(ingestionEvent, CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));

        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        var first = await channel.BasicGetAsync(options.Queue, autoAck: true);
        var second = await channel.BasicGetAsync(options.Queue, autoAck: true);
        Assert.That(first!.BasicProperties.MessageId, Is.EqualTo(ingestionEvent.EventId.ToString("D")));
        Assert.That(second!.BasicProperties.MessageId, Is.EqualTo(first.BasicProperties.MessageId));
        Assert.That(second.Body.ToArray(), Is.EqualTo(first.Body.ToArray()));
    }

    [Test]
    public async Task Publish_SyntheticLegacyPayloadPreservesContractAfterExplicitConversion()
    {
        const string legacy = """
            {"eventId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","documentId":"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb","documentType":2,"occurredAt":"2025-01-02T10:30:00.1234567+00:00","eventVersion":1}
            """;
        var ingestionEvent = JsonSerializer.Deserialize<FiscalDocumentIngested>(
            legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.That(ingestionEvent, Is.Not.Null);
        var options = Options();
        await using var publisher = Publisher(options);

        var result = await publisher.PublishAsync(ingestionEvent!, CancellationToken.None);

        Assert.That(result, Is.EqualTo(PublicationStatus.Confirmed));
        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        var message = await channel.BasicGetAsync(options.Queue, autoAck: true);
        Assert.That(message, Is.Not.Null);
        Assert.That(message!.BasicProperties.MessageId, Is.EqualTo(ingestionEvent!.EventId.ToString("D")));
        using var expected = JsonDocument.Parse(legacy);
        using var actual = JsonDocument.Parse(message.Body);
        Assert.That(JsonElement.DeepEquals(expected.RootElement, actual.RootElement), Is.True);
    }

    [Test]
    public async Task Publish_IncompatibleExistingTopologyIsRejected()
    {
        var options = Options();
        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(options.Exchange, ExchangeType.Fanout, durable: true);
        await using var publisher = Publisher(options);

        var result = await publisher.PublishAsync(Event(), CancellationToken.None);

        Assert.That(result, Is.EqualTo(PublicationStatus.TopologyRejected));
    }

    [Test]
    public async Task Publish_ConcurrentCallsAreConfirmedWithoutChannelInterleaving()
    {
        var options = Options();
        await using var publisher = Publisher(options);
        var events = Enumerable.Range(0, 10).Select(_ => Event()).ToArray();

        var results = await Task.WhenAll(events.Select(x => publisher.PublishAsync(x, CancellationToken.None)));

        Assert.That(results, Is.All.EqualTo(PublicationStatus.Confirmed));
        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        var received = new List<string?>();
        foreach (var _ in events)
        {
            var message = await channel.BasicGetAsync(options.Queue, autoAck: true);
            Assert.That(message, Is.Not.Null);
            received.Add(message!.BasicProperties.MessageId);
        }

        Assert.That(received, Is.EquivalentTo(events.Select(x => x.EventId.ToString("D"))));
    }

    private RabbitMqOptions Options() => new()
    {
        Host = container.Hostname,
        Port = container.GetMappedPublicPort(5672),
        VirtualHost = VirtualHost,
        UserName = UserName,
        Password = password,
        Exchange = "fiscal.test." + Guid.NewGuid().ToString("N"),
        Queue = "fiscal.test." + Guid.NewGuid().ToString("N"),
        RoutingKey = "fiscal_document_ingested",
        Timeout = TimeSpan.FromSeconds(10)
    };

    private Task<IConnection> Connect() => new ConnectionFactory
    {
        HostName = container.Hostname,
        Port = container.GetMappedPublicPort(5672),
        VirtualHost = VirtualHost,
        UserName = UserName,
        Password = password,
        AutomaticRecoveryEnabled = false
    }.CreateConnectionAsync();

    private static RabbitMqEventPublisher Publisher(RabbitMqOptions options) =>
        new(options, NullLogger<RabbitMqEventPublisher>.Instance);

    private static FiscalDocumentIngested Event() =>
        new(Guid.NewGuid(), Guid.NewGuid(), FiscalDocumentType.NFe,
            new DateTimeOffset(2025, 1, 2, 10, 30, 0, TimeSpan.Zero), 1);
}

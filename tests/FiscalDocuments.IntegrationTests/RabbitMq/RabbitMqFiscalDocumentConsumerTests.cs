using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDocuments.Application;
using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using FiscalDocuments.Infrastructure.Xml;
using FiscalDocuments.Infrastructure.Xml.Strategies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace FiscalDocuments.IntegrationTests.RabbitMq;

[TestFixture]
[Category("PostgreSql")]
[Category("RabbitMq")]
[NonParallelizable]
public sealed class RabbitMqFiscalDocumentConsumerTests
{
    private const string UserName = "fiscal_test";
    private const string VirtualHost = "fiscal_test";
    private readonly string password = Guid.NewGuid().ToString("N");
    private PostgreSqlContainer database = null!;
    private RabbitMqContainer broker = null!;
    private string connectionString = null!;

    [OneTimeSetUp]
    public async Task StartInfrastructure()
    {
        database = new PostgreSqlBuilder("postgres:17.12-bookworm")
            .WithDatabase("fiscal_test")
            .WithUsername("fiscal_test")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .WithCommand("-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on")
            .WithCreateParameterModifier(parameters =>
            {
                var bindings = parameters.HostConfig?.PortBindings
                    ?? throw new InvalidOperationException("The PostgreSQL port binding is missing.");
                foreach (var binding in bindings.Values.SelectMany(x => x))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            .WithLabel("fiscaldocuments.phase5c", "true")
            .Build();
        broker = new RabbitMqBuilder("rabbitmq:4.4.2-management-alpine")
            .WithUsername(UserName)
            .WithPassword(password)
            .WithEnvironment("RABBITMQ_DEFAULT_VHOST", VirtualHost)
            .WithPortBinding(15672, true)
            .WithCreateParameterModifier(parameters =>
            {
                var bindings = parameters.HostConfig?.PortBindings
                    ?? throw new InvalidOperationException("The RabbitMQ port binding is missing.");
                foreach (var binding in bindings.Values.SelectMany(x => x))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            .WithLabel("fiscaldocuments.phase5c", "true")
            .Build();

        try
        {
            await database.StartAsync();
            connectionString = database.GetConnectionString();
            await using (var context = CreateContext())
            {
                await context.Database.MigrateAsync();
            }

            await broker.StartAsync();
        }
        catch
        {
            await broker.DisposeAsync();
            await database.DisposeAsync();
            throw;
        }
    }

    [OneTimeTearDown]
    public async Task StopInfrastructure()
    {
        if (broker is not null)
        {
            await broker.DisposeAsync();
        }

        if (database is not null)
        {
            await database.DisposeAsync();
        }
    }

    [SetUp]
    public async Task ClearDatabase()
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE fiscal_document_inbox, fiscal_document_summaries, fiscal_document_contents, " +
            "fiscal_documents, administrative_audits, outbox_messages");
    }

    [Test]
    public async Task Consumer_ProcessesAndAcknowledgesDuplicatePublicationsOnlyOnce()
    {
        var (document, ingestionEvent) = await CreatePersistedEventAsync();
        var options = CreateRabbitOptions();
        using var logs = new ConsumerTestLoggerProvider();
        using var provider = CreateConsumerProvider(options, loggerProvider: logs);
        var consumer = provider.GetRequiredService<RabbitMqFiscalDocumentConsumer>();
        using var cancellation = new CancellationTokenSource();
        var run = consumer.RunAsync(cancellation.Token);

        try
        {
            await using var publisher = Publisher(options);
            Assert.That(await publisher.PublishAsync(ingestionEvent, CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));
            Assert.That(await publisher.PublishAsync(ingestionEvent, CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));

            await logs.WaitForAsync("Duplicate");
            await StopConsumerAsync(cancellation, run);
            Assert.That(await ReadMessageAsync(options.Queue), Is.Null);
            await using var verify = CreateContext();
            Assert.Multiple(() =>
            {
                Assert.That(verify.FiscalDocumentInbox.Count(), Is.EqualTo(1));
                Assert.That(verify.FiscalDocumentSummaries.Count(), Is.EqualTo(1));
                Assert.That(verify.FiscalDocumentSummaries.Single().DocumentId, Is.EqualTo(document.Id));
            });
        }
        finally
        {
            await StopConsumerAsync(cancellation, run);
        }
    }

    [Test]
    public async Task Consumer_QuarantinesInvalidPayloadAndAcknowledgesOnlyAfterConfirmedPublication()
    {
        var options = CreateRabbitOptions();
        using var logs = new ConsumerTestLoggerProvider();
        using var provider = CreateConsumerProvider(options, loggerProvider: logs);
        var consumer = provider.GetRequiredService<RabbitMqFiscalDocumentConsumer>();
        using var cancellation = new CancellationTokenSource();
        var run = consumer.RunAsync(cancellation.Token);

        try
        {
            await DeclareTestTopologyAsync(options);
            await using var connection = await ConnectAsync();
            await using var channel = await connection.CreateChannelAsync();
            var messageId = "synthetic-invalid-event";
            var properties = new BasicProperties
            {
                MessageId = messageId,
                Type = "fiscal_document_ingested",
                ContentType = "application/json",
                ContentEncoding = "utf-8",
                Headers = new Dictionary<string, object?>
                {
                    ["synthetic-sensitive-header"] = Encoding.UTF8.GetBytes("synthetic-value")
                },
                Persistent = true
            };
            await channel.BasicPublishAsync(
                options.Exchange,
                options.RoutingKey,
                mandatory: true,
                properties,
                Encoding.UTF8.GetBytes("{"),
                CancellationToken.None);

            await logs.WaitForAsync("quarantined with code InvalidPayload");
            await StopConsumerAsync(cancellation, run);
            Assert.That(await ReadMessageAsync(options.Queue), Is.Null);
            var rejected = await ReadRejectedMessageAsync(options);
            Assert.That(rejected, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(rejected!.BasicProperties.MessageId, Is.EqualTo(messageId));
                Assert.That(Encoding.UTF8.GetString((byte[])rejected.BasicProperties.Headers!["fiscal-failure-code"]!),
                    Is.EqualTo("InvalidPayload"));
                Assert.That(rejected.BasicProperties.Headers.ContainsKey("synthetic-sensitive-header"), Is.False);
                Assert.That(rejected.Body.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes("{")));
            });

            await using var verify = CreateContext();
            Assert.That(await verify.FiscalDocumentInbox.CountAsync(), Is.Zero);
            Assert.That(await verify.FiscalDocumentSummaries.CountAsync(), Is.Zero);
        }
        finally
        {
            await StopConsumerAsync(cancellation, run);
        }
    }

    [Test]
    public async Task Consumer_RetainsOriginalWhenQuarantineRouteIsUnavailableAndRecoversAfterBindingReturns()
    {
        var options = CreateRabbitOptions();
        await DeclareTestTopologyAsync(options);
        using var logs = new ConsumerTestLoggerProvider();
        using var provider = CreateConsumerProvider(options, TimeSpan.FromSeconds(10), logs);
        var consumer = provider.GetRequiredService<RabbitMqFiscalDocumentConsumer>();
        var messageId = "synthetic-invalid-event";

        using (var firstCancellation = new CancellationTokenSource())
        {
            var firstRun = consumer.RunAsync(firstCancellation.Token);
            try
            {
                await WaitForConsumerAsync(options.Queue, firstRun);
                await UnbindRejectedQueueAsync(options);
                await PublishInvalidMessageAsync(options, messageId);
                await logs.WaitForAsync("was not acknowledged; retrying after");
            }
            finally
            {
                await StopConsumerAsync(firstCancellation, firstRun);
            }
        }

        await using (var connection = await ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            var original = await channel.BasicGetAsync(options.Queue, autoAck: false);
            Assert.That(original, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(original!.BasicProperties.MessageId, Is.EqualTo(messageId));
                Assert.That(original.Redelivered, Is.True);
                Assert.That(original.Body.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes("{")));
            });
            await channel.BasicNackAsync(original!.DeliveryTag, multiple: false, requeue: true);
            await channel.QueueBindAsync(
                options.RejectedQueue, options.RejectedExchange, options.RejectedRoutingKey);
        }

        using var secondCancellation = new CancellationTokenSource();
        var secondRun = consumer.RunAsync(secondCancellation.Token);
        try
        {
            await logs.WaitForAsync("quarantined with code InvalidPayload");
            await StopConsumerAsync(secondCancellation, secondRun);
            Assert.That(await ReadMessageAsync(options.Queue), Is.Null);
            var quarantined = await ReadRejectedMessageAsync(options);
            Assert.That(quarantined, Is.Not.Null);
            Assert.That(quarantined!.BasicProperties.MessageId, Is.EqualTo(messageId));
            Assert.That(quarantined.Body.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes("{")));
        }
        finally
        {
            await StopConsumerAsync(secondCancellation, secondRun);
        }
    }

    [Test]
    public async Task Consumer_QuarantinesOversizedPayloadWithoutTruncatingItsBody()
    {
        var options = CreateRabbitOptions();
        await DeclareTestTopologyAsync(options);
        using var logs = new ConsumerTestLoggerProvider();
        using var provider = CreateConsumerProvider(
            options, loggerProvider: logs, maximumMessageBytes: 2);
        var consumer = provider.GetRequiredService<RabbitMqFiscalDocumentConsumer>();
        using var cancellation = new CancellationTokenSource();
        var run = consumer.RunAsync(cancellation.Token);
        var body = Encoding.UTF8.GetBytes("oversized-synthetic-payload");
        const string messageId = "synthetic-oversized-event";

        try
        {
            await WaitForConsumerAsync(options.Queue, run);
            await PublishMessageAsync(options, messageId, body);
            await logs.WaitForAsync("quarantined with code MessageTooLarge");
            await StopConsumerAsync(cancellation, run);
            Assert.That(await ReadMessageAsync(options.Queue), Is.Null);
            var quarantined = await ReadRejectedMessageAsync(options);
            Assert.That(quarantined, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(quarantined!.BasicProperties.MessageId, Is.EqualTo(messageId));
                Assert.That(Encoding.UTF8.GetString((byte[])quarantined.BasicProperties.Headers!["fiscal-failure-code"]!),
                    Is.EqualTo("MessageTooLarge"));
                Assert.That(quarantined.Body.ToArray(), Is.EqualTo(body));
            });
        }
        finally
        {
            await StopConsumerAsync(cancellation, run);
        }
    }

    [Test]
    public async Task Consumer_RedeliversUnacknowledgedMessageAfterTransientDatabaseFailureAndShutdown()
    {
        var (_, ingestionEvent) = await CreatePersistedEventAsync();
        var options = CreateRabbitOptions();
        await using (var setup = CreateContext())
        {
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE SEQUENCE fiscal_consumer_test_failure_sequence START WITH 1;
                CREATE FUNCTION fiscal_consumer_test_reject_summary() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    PERFORM nextval('fiscal_consumer_test_failure_sequence');
                    RAISE EXCEPTION 'synthetic transient failure' USING ERRCODE = 'P0001';
                END;
                $$;
                CREATE TRIGGER fiscal_consumer_test_reject_summary
                BEFORE INSERT ON fiscal_document_summaries FOR EACH ROW
                EXECUTE FUNCTION fiscal_consumer_test_reject_summary();
                """);
        }

        try
        {
            using var logs = new ConsumerTestLoggerProvider();
            using var provider = CreateConsumerProvider(options, TimeSpan.FromSeconds(10), logs);
            var consumer = provider.GetRequiredService<RabbitMqFiscalDocumentConsumer>();
            await using var publisher = Publisher(options);
            Assert.That(await publisher.PublishAsync(ingestionEvent, CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));

            using (var firstCancellation = new CancellationTokenSource())
            {
                var firstRun = consumer.RunAsync(firstCancellation.Token);
                try
                {
                    await WaitForFailureSequenceAsync(firstRun);
                }
                finally
                {
                    await StopConsumerAsync(firstCancellation, firstRun);
                }
            }

            await using (var verifyRollback = CreateContext())
            {
                Assert.That(await verifyRollback.FiscalDocumentInbox.CountAsync(), Is.Zero);
                Assert.That(await verifyRollback.FiscalDocumentSummaries.CountAsync(), Is.Zero);
            }

            await DropFailureTriggerAsync();
            using var secondCancellation = new CancellationTokenSource();
            var secondRun = consumer.RunAsync(secondCancellation.Token);
            try
            {
                await logs.WaitForAsync("Processed");
                await StopConsumerAsync(secondCancellation, secondRun);
                Assert.That(await ReadMessageAsync(options.Queue), Is.Null);
                await using var verify = CreateContext();
                Assert.Multiple(() =>
                {
                    Assert.That(verify.FiscalDocumentInbox.Count(), Is.EqualTo(1));
                    Assert.That(verify.FiscalDocumentSummaries.Count(), Is.EqualTo(1));
                });
            }
            finally
            {
                await StopConsumerAsync(secondCancellation, secondRun);
            }
        }
        finally
        {
            await DropFailureTriggerAsync();
        }
    }

    [Test]
    public async Task Consumer_RedeliversAfterCommitBeforeAcknowledgementWithoutDuplicatingEffects()
    {
        var (document, ingestionEvent) = await CreatePersistedEventAsync();
        var options = CreateRabbitOptions();
        var gate = new PostCommitGate();
        using var logs = new ConsumerTestLoggerProvider();
        using var firstProvider = CreateConsumerProvider(
            options,
            loggerProvider: logs,
            storeOverride: provider => new BlockingEventProcessingStore(
                new FiscalDocumentEventProcessingStore(provider.GetRequiredService<FiscalDocumentsDbContext>()),
                gate));
        var consumer = firstProvider.GetRequiredService<RabbitMqFiscalDocumentConsumer>();
        await using var publisher = Publisher(options);
        Assert.That(await publisher.PublishAsync(ingestionEvent, CancellationToken.None), Is.EqualTo(PublicationStatus.Confirmed));

        using (var firstCancellation = new CancellationTokenSource())
        {
            var firstRun = consumer.RunAsync(firstCancellation.Token);
            try
            {
                await gate.Committed.Task.WaitAsync(TimeSpan.FromSeconds(20));
                await using var verifyCommit = CreateContext();
                Assert.Multiple(() =>
                {
                    Assert.That(verifyCommit.FiscalDocumentInbox.Count(), Is.EqualTo(1));
                    Assert.That(verifyCommit.FiscalDocumentSummaries.Count(), Is.EqualTo(1));
                });
            }
            finally
            {
                await StopConsumerAsync(firstCancellation, firstRun);
            }

        }

        using var secondProvider = CreateConsumerProvider(options, loggerProvider: logs);
        consumer = secondProvider.GetRequiredService<RabbitMqFiscalDocumentConsumer>();
        using var secondCancellation = new CancellationTokenSource();
        var secondRun = consumer.RunAsync(secondCancellation.Token);
        try
        {
            await logs.WaitForAsync("Duplicate");
            await StopConsumerAsync(secondCancellation, secondRun);
            Assert.That(await ReadMessageAsync(options.Queue), Is.Null);
            await using var verify = CreateContext();
            Assert.Multiple(() =>
            {
                Assert.That(verify.FiscalDocumentInbox.Count(), Is.EqualTo(1));
                Assert.That(verify.FiscalDocumentSummaries.Count(), Is.EqualTo(1));
                Assert.That(verify.FiscalDocumentSummaries.Single().DocumentId, Is.EqualTo(document.Id));
            });
        }
        finally
        {
            await StopConsumerAsync(secondCancellation, secondRun);
        }
    }

    private FiscalDocumentsDbContext CreateContext()
    {
        var builder = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new FiscalDocumentsDbContext(builder);
    }

    private ServiceProvider CreateConsumerProvider(
        RabbitMqOptions options,
        TimeSpan? retryDelay = null,
        ILoggerProvider? loggerProvider = null,
        Func<IServiceProvider, IFiscalDocumentEventProcessingStore>? storeOverride = null,
        int maximumMessageBytes = 64 * 1024)
    {
        var consumerOptions = new FiscalDocumentConsumerOptions
        {
            Enabled = true,
            MaximumMessageBytes = maximumMessageBytes,
            InitialRetryDelay = retryDelay ?? TimeSpan.FromMilliseconds(20),
            MaximumRetryDelay = retryDelay ?? TimeSpan.FromMilliseconds(50),
            InitialReconnectDelay = TimeSpan.FromMilliseconds(20),
            MaximumReconnectDelay = TimeSpan.FromMilliseconds(50),
            RetryJitterRatio = 0,
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        };
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddInfrastructure(connectionString);
        if (storeOverride is not null)
        {
            services.AddScoped(storeOverride);
        }
        services.AddSingleton<ICurrentActor>(new SyntheticActor());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddRabbitMqConsuming(options, consumerOptions);
        services.AddLogging(builder =>
        {
            if (loggerProvider is not null)
            {
                builder.AddProvider(loggerProvider);
            }
        });
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
    }

    private async Task<(FiscalDocument Document, FiscalDocumentIngested Event)> CreatePersistedEventAsync()
    {
        var originalBytes = await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "samples", "xml", "nfe", "nfe.xml"));
        var processor = CreateXmlProcessor();
        var parsed = await processor.ProcessAsync(originalBytes, CancellationToken.None);
        Assert.That(parsed.Error, Is.Null);
        var document = FiscalDocument.Create(
            parsed.Identity!,
            ContentHash.Create(Convert.ToHexStringLower(SHA256.HashData(originalBytes))),
            parsed.AdministrativeData!,
            new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var ingestionEvent = new FiscalDocumentIngested(
            Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);
        await using var context = CreateContext();
        var result = await new FiscalDocumentIngestionStore(context).CreateAsync(
            document, originalBytes, ingestionEvent, CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(IngestionWriteStatus.Created));
        return (document, ingestionEvent);
    }

    private RabbitMqOptions CreateRabbitOptions() => new()
    {
        Host = broker.Hostname,
        Port = broker.GetMappedPublicPort(5672),
        VirtualHost = VirtualHost,
        UserName = UserName,
        Password = password,
        Exchange = "fiscal.test." + Guid.NewGuid().ToString("N"),
        Queue = "fiscal.test." + Guid.NewGuid().ToString("N"),
        RoutingKey = "fiscal_document_ingested",
        RejectedExchange = "fiscal.test.dead." + Guid.NewGuid().ToString("N"),
        RejectedQueue = "fiscal.test.rejected." + Guid.NewGuid().ToString("N"),
        RejectedRoutingKey = "fiscal_document_ingested.rejected",
        Timeout = TimeSpan.FromSeconds(10)
    };

    private RabbitMqEventPublisher Publisher(RabbitMqOptions options) =>
        new(options, NullLogger<RabbitMqEventPublisher>.Instance);

    private Task<IConnection> ConnectAsync() => new ConnectionFactory
    {
        HostName = broker.Hostname,
        Port = broker.GetMappedPublicPort(5672),
        VirtualHost = VirtualHost,
        UserName = UserName,
        Password = password,
        AutomaticRecoveryEnabled = false
    }.CreateConnectionAsync();

    private async Task DeclareTestTopologyAsync(RabbitMqOptions options)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclareAsync(options.Exchange, ExchangeType.Direct, durable: true);
        await channel.QueueDeclareAsync(options.Queue, durable: true, exclusive: false, autoDelete: false);
        await channel.QueueBindAsync(options.Queue, options.Exchange, options.RoutingKey);
        await channel.ExchangeDeclareAsync(options.RejectedExchange, ExchangeType.Direct, durable: true);
        await channel.QueueDeclareAsync(options.RejectedQueue, durable: true, exclusive: false, autoDelete: false);
        await channel.QueueBindAsync(
            options.RejectedQueue, options.RejectedExchange, options.RejectedRoutingKey);
    }

    private async Task UnbindRejectedQueueAsync(RabbitMqOptions options)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.QueueUnbindAsync(
            options.RejectedQueue, options.RejectedExchange, options.RejectedRoutingKey);
    }

    private async Task PublishInvalidMessageAsync(RabbitMqOptions options, string messageId)
    {
        await PublishMessageAsync(options, messageId, Encoding.UTF8.GetBytes("{"));
    }

    private async Task PublishMessageAsync(RabbitMqOptions options, string messageId, byte[] body)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        var properties = new BasicProperties
        {
            MessageId = messageId,
            Type = "fiscal_document_ingested",
            ContentType = "application/json",
            ContentEncoding = "utf-8",
            Persistent = true
        };
        await channel.BasicPublishAsync(
            options.Exchange, options.RoutingKey, mandatory: true, properties,
            body, CancellationToken.None);
    }

    private async Task WaitForConsumerAsync(string queue, Task consumerRun)
    {
        using var client = new HttpClient();
        client.BaseAddress = new Uri($"http://{broker.Hostname}:{broker.GetMappedPublicPort(15672)}");
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{UserName}:{password}")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!timeout.IsCancellationRequested)
        {
            if (consumerRun.IsFaulted)
            {
                await consumerRun;
            }

            using var response = await client.GetAsync(
                $"/api/queues/{Uri.EscapeDataString(VirtualHost)}/{Uri.EscapeDataString(queue)}",
                timeout.Token);
            response.EnsureSuccessStatusCode();
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (payload.RootElement.GetProperty("consumer_details").GetArrayLength() > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }

        Assert.Fail("RabbitMQ did not register the Consumer subscription.");
    }

    private async Task<BasicGetResult?> ReadRejectedMessageAsync(RabbitMqOptions options)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        return await channel.BasicGetAsync(options.RejectedQueue, autoAck: true);
    }

    private async Task<BasicGetResult?> ReadMessageAsync(string queue)
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        return await channel.BasicGetAsync(queue, autoAck: true);
    }

    private async Task WaitForFailureSequenceAsync(Task consumerRun)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(timeout.Token);
        while (!timeout.IsCancellationRequested)
        {
            if (consumerRun.IsFaulted)
            {
                await consumerRun;
            }

            await using var command = new NpgsqlCommand(
                "SELECT is_called FROM fiscal_consumer_test_failure_sequence", connection);
            if (await command.ExecuteScalarAsync(timeout.Token) is true)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }

        Assert.Fail("The synthetic database failure was not observed.");
    }

    private async Task DropFailureTriggerAsync()
    {
        await using var cleanup = CreateContext();
        await cleanup.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER IF EXISTS fiscal_consumer_test_reject_summary ON fiscal_document_summaries;
            DROP FUNCTION IF EXISTS fiscal_consumer_test_reject_summary();
            DROP SEQUENCE IF EXISTS fiscal_consumer_test_failure_sequence;
            """);
    }

    private static async Task StopConsumerAsync(CancellationTokenSource cancellation, Task consumerRun)
    {
        cancellation.Cancel();
        await consumerRun.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static FiscalXmlProcessor CreateXmlProcessor() =>
        new(new FiscalXmlStrategyFactory(new NFeXmlStrategy(), new CTeXmlStrategy(), new NFSeXmlStrategy()));

    private sealed class SyntheticActor : ICurrentActor
    {
        public string? ActorId => "synthetic-consumer";
    }

    private sealed class PostCommitGate
    {
        public TaskCompletionSource Committed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BlockingEventProcessingStore(
        IFiscalDocumentEventProcessingStore inner,
        PostCommitGate gate) : IFiscalDocumentEventProcessingStore
    {
        public Task<OriginalFiscalDocumentContent?> GetOriginalContentAsync(
            Guid documentId,
            CancellationToken cancellationToken) =>
            inner.GetOriginalContentAsync(documentId, cancellationToken);

        public async Task<EventProcessingWriteResult> RecordAsync(
            FiscalDocumentIngested ingestionEvent,
            FiscalDocumentProcessingSummary? summary,
            CancellationToken cancellationToken)
        {
            var result = await inner.RecordAsync(ingestionEvent, summary, cancellationToken);
            if (result.Status == EventProcessingWriteStatus.Recorded)
            {
                gate.Committed.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return result;
        }
    }

    private sealed class ConsumerTestLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> messages = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> waiters = new(StringComparer.Ordinal);

        public ILogger CreateLogger(string categoryName) => new ConsumerTestLogger(this);

        public void Dispose()
        {
        }

        public async Task WaitForAsync(string expected)
        {
            if (messages.Any(message => message.Contains(expected, StringComparison.Ordinal)))
            {
                return;
            }

            var waiter = waiters.GetOrAdd(
                expected, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (messages.Any(message => message.Contains(expected, StringComparison.Ordinal)))
            {
                waiter.TrySetResult();
            }

            await waiter.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }

        private void Record(string message)
        {
            messages.Enqueue(message);
            foreach (var (expected, waiter) in waiters)
            {
                if (message.Contains(expected, StringComparison.Ordinal))
                {
                    waiter.TrySetResult();
                }
            }
        }

        private sealed class ConsumerTestLogger(ConsumerTestLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                owner.Record(formatter(state, exception));
        }
    }
}

using System.Text.Json;
using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Outbox;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

namespace FiscalDocuments.IntegrationTests.Dispatcher;

[TestFixture]
[Category("Dispatcher")]
[Category("PostgreSql")]
[Category("RabbitMq")]
[NonParallelizable]
public sealed class OutboxRabbitMqDispatchTests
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
            .WithLabel("fiscaldocuments.phase5b", "true")
            .Build();
        broker = new RabbitMqBuilder("rabbitmq:4.4.2-management-alpine")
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
            .WithLabel("fiscaldocuments.phase5b", "true")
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
    public async Task Dispatch_PublishesPersistedPayloadConfirmsOutboxAndDoesNotRepublish()
    {
        var (eventToPublish, options) = await CreatePendingEvent();
        await using var publisher = Publisher(options);

        var handled = await DispatchOnce(publisher);
        var received = await ReadMessage(options);

        using var expected = JsonDocument.Parse(FiscalDocumentIngestedJson.Serialize(eventToPublish));
        using var actual = JsonDocument.Parse(received!.Body);
        Assert.Multiple(() =>
        {
            Assert.That(handled, Is.EqualTo(1));
            Assert.That(received.BasicProperties.MessageId, Is.EqualTo(eventToPublish.EventId.ToString("D")));
            Assert.That(JsonElement.DeepEquals(actual.RootElement, expected.RootElement), Is.True);
        });

        await using (var verify = CreateContext())
        {
            var stored = await verify.OutboxMessages.SingleAsync(x => x.EventId == eventToPublish.EventId);
            Assert.Multiple(() =>
            {
                Assert.That(stored.ProcessedAtUtcTicks, Is.Not.Null);
                Assert.That(stored.LeaseId, Is.Null);
                Assert.That(stored.NextAttemptUtcTicks, Is.Null);
            });
        }

        Assert.That(await DispatchOnce(publisher), Is.Zero);
        Assert.That(await ReadMessage(options), Is.Null);
    }

    [Test]
    public async Task Dispatch_HoldsNoPostgreSqlReservationLockWhilePublisherWaits()
    {
        var (eventToPublish, options) = await CreatePendingEvent();
        await using var publisher = Publisher(options);
        var blockingPublisher = new BlockingPublisher(publisher);
        await using var context = CreateContext();
        var dispatcher = CreateDispatcher(new OutboxDispatchStore(context), blockingPublisher);

        var dispatch = dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None);
        await blockingPublisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await using (var lockContext = CreateContext())
        await using (var transaction = await lockContext.Database.BeginTransactionAsync())
        await using (var command = new NpgsqlCommand(
            "SELECT event_id FROM outbox_messages WHERE event_id = @event_id FOR UPDATE NOWAIT",
            (NpgsqlConnection)lockContext.Database.GetDbConnection(),
            (NpgsqlTransaction)transaction.GetDbTransaction()))
        {
            command.Parameters.AddWithValue("event_id", eventToPublish.EventId);
            Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(eventToPublish.EventId));
            await transaction.CommitAsync();
        }

        blockingPublisher.Release.TrySetResult();
        Assert.That(await dispatch.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(1));
        Assert.That(await ReadMessage(options), Is.Not.Null);
    }

    [Test]
    public async Task Dispatch_ConfirmedMessageWithFailedDatabaseUpdateIsRecoverableWithSameEventId()
    {
        var (eventToPublish, options) = await CreatePendingEvent();
        await using var publisher = Publisher(options);
        await InstallRejectConfirmationTrigger();

        try
        {
            var dispatcher = CreateDispatcher(new OutboxDispatchStore(CreateContext()), publisher);
            Assert.ThrowsAsync<PostgresException>(async () =>
                await dispatcher.DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None));
        }
        finally
        {
            await RemoveRejectConfirmationTrigger();
        }

        var firstDelivery = await ReadMessage(options);
        Assert.That(firstDelivery!.BasicProperties.MessageId, Is.EqualTo(eventToPublish.EventId.ToString("D")));
        await ExpireLease(eventToPublish.EventId);

        Assert.That(await DispatchOnce(publisher), Is.EqualTo(1));
        var secondDelivery = await ReadMessage(options);
        Assert.That(secondDelivery!.BasicProperties.MessageId, Is.EqualTo(eventToPublish.EventId.ToString("D")));

        await using (var verify = CreateContext())
        {
            var stored = await verify.OutboxMessages.SingleAsync(x => x.EventId == eventToPublish.EventId);
            Assert.That(stored.ProcessedAtUtcTicks, Is.Not.Null);
        }
        Assert.That(await DispatchOnce(publisher), Is.Zero);
    }

    [Test]
    public async Task Dispatch_RecoversAfterBrokerUnavailableAndRetainsEventIdentity()
    {
        var (eventToPublish, options) = await CreatePendingEvent();
        var unavailable = new RabbitMqOptions
        {
            Host = "127.0.0.1",
            Port = 1,
            VirtualHost = VirtualHost,
            UserName = UserName,
            Password = password,
            Exchange = options.Exchange,
            Queue = options.Queue,
            RoutingKey = options.RoutingKey,
            Timeout = TimeSpan.FromSeconds(1)
        };
        await using (var unavailablePublisher = Publisher(unavailable))
        {
            Assert.That(await DispatchOnce(unavailablePublisher), Is.EqualTo(1));
        }

        await using (var inspect = CreateContext())
        {
            var stored = await inspect.OutboxMessages.SingleAsync(x => x.EventId == eventToPublish.EventId);
            Assert.Multiple(() =>
            {
                Assert.That(stored.ProcessedAtUtcTicks, Is.Null);
                Assert.That(stored.AttemptCount, Is.EqualTo(1));
                Assert.That(stored.LastFailureCode, Is.EqualTo((short)OutboxFailureCode.PublisherUnavailable));
                Assert.That(stored.NextAttemptUtcTicks, Is.GreaterThan(DateTimeOffset.UtcNow.UtcTicks));
            });
        }

        await MakeRetryDue(eventToPublish.EventId);
        await using var publisher = Publisher(options);
        Assert.That(await DispatchOnce(publisher), Is.EqualTo(1));
        var delivered = await ReadMessage(options);
        Assert.That(delivered!.BasicProperties.MessageId, Is.EqualTo(eventToPublish.EventId.ToString("D")));
    }

    private FiscalDocumentsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new FiscalDocumentsDbContext(options);
    }

    private async Task<(FiscalDocumentIngested Event, RabbitMqOptions Options)> CreatePendingEvent()
    {
        var identity = FiscalIdentity.Create(FiscalDocumentType.NFe, new string('0', 44));
        var hash = ContentHash.Create(Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"));
        var createdAt = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var document = FiscalDocument.Create(
            identity,
            hash,
            FiscalDocumentAdministrativeData.Create("SYNTHETIC-ISSUER", createdAt, null, null, null, null),
            createdAt);
        var ingestionEvent = new FiscalDocumentIngested(
            Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);
        await using var context = CreateContext();
        await new FiscalDocumentIngestionStore(context).CreateAsync(
            document, new byte[] { 0x3c, 0x78, 0x2f, 0x3e }, ingestionEvent, CancellationToken.None);
        return (ingestionEvent, Options());
    }

    private RabbitMqOptions Options() => new()
    {
        Host = broker.Hostname,
        Port = broker.GetMappedPublicPort(5672),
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
        HostName = broker.Hostname,
        Port = broker.GetMappedPublicPort(5672),
        VirtualHost = VirtualHost,
        UserName = UserName,
        Password = password,
        AutomaticRecoveryEnabled = false
    }.CreateConnectionAsync();

    private async Task<BasicGetResult?> ReadMessage(RabbitMqOptions options)
    {
        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        return await channel.BasicGetAsync(options.Queue, autoAck: true);
    }

    private async Task<int> DispatchOnce(IFiscalDocumentEventPublisher publisher)
    {
        await using var context = CreateContext();
        return await CreateDispatcher(new OutboxDispatchStore(context), publisher)
            .DispatchBatchAsync(Guid.NewGuid(), CancellationToken.None);
    }

    private static OutboxDispatcher CreateDispatcher(
        IOutboxDispatchStore store,
        IFiscalDocumentEventPublisher publisher) =>
        new(store, publisher, new OutboxDispatcherOptions(), NullLogger<OutboxDispatcher>.Instance);

    private async Task ExpireLease(Guid eventId)
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE outbox_messages
            SET next_attempt_utc_ticks = 1, lease_expires_at_utc_ticks = 1
            WHERE event_id = {eventId}
            """);
    }

    private async Task MakeRetryDue(Guid eventId)
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE outbox_messages
            SET next_attempt_utc_ticks = 1
            WHERE event_id = {eventId} AND lease_id IS NULL
            """);
    }

    private async Task InstallRejectConfirmationTrigger()
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            CREATE FUNCTION reject_outbox_confirmation() RETURNS trigger AS $$
            BEGIN
                IF NEW.processed_at_utc_ticks IS NOT NULL THEN
                    RAISE EXCEPTION 'synthetic outbox confirmation failure';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER reject_outbox_confirmation
            BEFORE UPDATE ON outbox_messages
            FOR EACH ROW EXECUTE FUNCTION reject_outbox_confirmation();
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task RemoveRejectConfirmationTrigger()
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            DROP TRIGGER IF EXISTS reject_outbox_confirmation ON outbox_messages;
            DROP FUNCTION IF EXISTS reject_outbox_confirmation();
            """, connection);
        await command.ExecuteNonQueryAsync();
    }

    private RabbitMqEventPublisher Publisher(RabbitMqOptions options) =>
        new(options, NullLogger<RabbitMqEventPublisher>.Instance);

    private sealed class BlockingPublisher(IFiscalDocumentEventPublisher inner) : IFiscalDocumentEventPublisher
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<EventPublicationOutcome> PublishAsync(
            FiscalDocumentIngested ingestionEvent,
            CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await inner.PublishAsync(ingestionEvent, cancellationToken);
        }
    }
}

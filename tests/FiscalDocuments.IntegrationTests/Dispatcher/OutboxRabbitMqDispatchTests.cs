using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FiscalDocuments.Application;
using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Documents;
using FiscalDocuments.Application.Documents.Delete;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.ProcessIngestedEvent;
using FiscalDocuments.Application.Documents.Update;
using FiscalDocuments.Application.Outbox;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Models;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using FiscalDocuments.Infrastructure.Xml;
using FiscalDocuments.Infrastructure.Xml.Strategies;
using FiscalDocuments.Worker;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
            .WithPortBinding(5672, true)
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

    [TestCase("nfe", "nfe.xml", FiscalDocumentType.NFe, "SP", "123.45", "2025-01-02T10:30:00-03:00")]
    [TestCase("cte", "cte.xml", FiscalDocumentType.CTe, "RJ", "25.50", "2025-01-02T13:30:00+00:00")]
    [TestCase("nfse", "nfse-nacional.xml", FiscalDocumentType.NFSe, null, "87.25", "2025-01-02T10:30:00-03:00")]
    public async Task Pipeline_IngestsDispatchesAndProcessesOriginalXmlForEverySupportedType(
        string folder,
        string file,
        FiscalDocumentType expectedType,
        string? expectedState,
        string expectedAmount,
        string expectedIssuedAt)
    {
        var options = WorkerRabbitOptions();
        using var logs = new PipelineLoggerProvider();
        using var host = CreateWorkerHost(
            options, dispatcherEnabled: true, consumerEnabled: true, loggerProvider: logs);
        await host.StartAsync();
        try
        {
            var content = await ReadSyntheticXmlAsync(folder, file);
            var created = await SendIngestAsync(host, content);
            var duplicate = await SendIngestAsync(host, content);
            var modified = await SendIngestAsync(host, AppendSyntheticComment(folder, content));

            Assert.Multiple(() =>
            {
                Assert.That(created.IsSuccess, Is.True);
                Assert.That(created.Value.Status, Is.EqualTo(IngestStatus.Created));
                Assert.That(duplicate.Value.Status, Is.EqualTo(IngestStatus.AlreadyExists));
                Assert.That(duplicate.Value.DocumentId, Is.EqualTo(created.Value.DocumentId));
                Assert.That(modified.Error, Is.EqualTo(ApplicationError.FiscalIdentityConflict));
            });

            var parsedOriginal = await host.Services.GetRequiredService<IFiscalDocumentXmlProcessor>()
                .ProcessAsync(content, CancellationToken.None);
            Assert.That(parsedOriginal.Error, Is.Null);
            Assert.That(parsedOriginal.Identity!.Type, Is.EqualTo(expectedType));
            Assert.That(parsedOriginal.AdministrativeData!.StateCode, Is.EqualTo(expectedState));
            Assert.That(parsedOriginal.AdministrativeData.TotalAmount,
                Is.EqualTo(decimal.Parse(expectedAmount, CultureInfo.InvariantCulture)));
            var expectedIssueDate = DateTimeOffset.Parse(expectedIssuedAt, CultureInfo.InvariantCulture);
            Assert.That(parsedOriginal.AdministrativeData.IssuedAt, Is.EqualTo(expectedIssueDate));

            var outbox = await WaitForPipelineAsync(created.Value.DocumentId);
            var ingestionEvent = FiscalDocumentIngestedJson.Deserialize(outbox.Payload);
            await logs.WaitForAsync($"type {expectedType}, version 1: Processed");
            await AssertPipelineStateAsync(
                created.Value.DocumentId, content, parsedOriginal.Identity.CanonicalValue,
                expectedType, expectedIssueDate, decimal.Parse(expectedAmount, CultureInfo.InvariantCulture),
                expectedState, expectedAttemptCount: 1);
            Assert.That(await ReadMessage(options), Is.Null);

            await MakePublishedEventPending(ingestionEvent.EventId);
            await logs.WaitForAsync($"type {expectedType}, version 1: Duplicate");
            await WaitForOutboxAttemptAsync(ingestionEvent.EventId, 2, published: true);
            await AssertPipelineStateAsync(
                created.Value.DocumentId, content, parsedOriginal.Identity.CanonicalValue,
                expectedType, expectedIssueDate, decimal.Parse(expectedAmount, CultureInfo.InvariantCulture),
                expectedState, expectedAttemptCount: 2);

            var current = await GetDetailsAsync(host, created.Value.DocumentId);
            var updated = await SendUpdateAsync(
                host,
                new UpdateFiscalDocumentCommand(
                    current.Id,
                    current.Version,
                    "SYNTHETIC-ISSUER-CORRECTED",
                    current.IssuedAt.AddMinutes(1),
                    "SYNTHETIC-RECIPIENT-CORRECTED",
                    "MG",
                    999.99m,
                    "Synthetic administrative correction",
                    "Synthetic phase 5D integration check"));
            Assert.That(updated.Changed, Is.True);
            await AssertOriginalContentAndSummaryAsync(
                created.Value.DocumentId, content, parsedOriginal.Identity.CanonicalValue,
                expectedType, expectedIssueDate, decimal.Parse(expectedAmount, CultureInfo.InvariantCulture),
                expectedState);

            var deleted = await SendDeleteAsync(
                host, new DeleteFiscalDocumentCommand(created.Value.DocumentId, updated.Document.Version));
            Assert.That(deleted.DocumentId, Is.EqualTo(created.Value.DocumentId));
            await AssertDeletedDocumentKeepsInboxAsync(created.Value.DocumentId, ingestionEvent.EventId);
        }
        finally
        {
            await StopWorkerHostAsync(host);
        }
    }

    [Test]
    public async Task Pipeline_ConcurrentIngestionCreatesOneDocumentAndOutboxEvent()
    {
        var options = WorkerRabbitOptions();
        var barrier = new ConcurrentIngestionBarrier();
        using var logs = new PipelineLoggerProvider();
        using var host = CreateWorkerHost(
            options,
            dispatcherEnabled: true,
            consumerEnabled: true,
            loggerProvider: logs,
            configureServices: services =>
            {
                services.AddSingleton(barrier);
                services.RemoveAll<IFiscalDocumentIngestionStore>();
                services.AddScoped<IFiscalDocumentIngestionStore>(provider =>
                    new BarrierIngestionStore(
                        new FiscalDocumentIngestionStore(
                            provider.GetRequiredService<FiscalDocumentsDbContext>()),
                        provider.GetRequiredService<ConcurrentIngestionBarrier>()));
            });
        await host.StartAsync();
        try
        {
            var content = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
            var results = await Task.WhenAll(SendIngestAsync(host, content), SendIngestAsync(host, content));

            Assert.That(results.All(x => x.IsSuccess), Is.True);
            Assert.That(results.Select(x => x.Value.Status),
                Is.EquivalentTo(new[] { IngestStatus.Created, IngestStatus.AlreadyExists }));
            Assert.That(results.Select(x => x.Value.DocumentId).Distinct().Count(), Is.EqualTo(1));

            var documentId = results[0].Value.DocumentId;
            var outbox = await WaitForPipelineAsync(documentId);
            await logs.WaitForAsync("type NFe, version 1: Processed");
            await AssertPipelineCountsAsync(documentId, outbox.EventId, expectedAttempts: 1);
            Assert.That(await ReadMessage(options), Is.Null);
        }
        finally
        {
            await StopWorkerHostAsync(host);
        }
    }

    [Test]
    public async Task Pipeline_ConflictingFingerprintIsQuarantinedWithoutChangingPersistedEffects()
    {
        var options = WorkerRabbitOptions();
        using var logs = new PipelineLoggerProvider();
        using var host = CreateWorkerHost(
            options, dispatcherEnabled: true, consumerEnabled: true, loggerProvider: logs);
        await host.StartAsync();
        try
        {
            var content = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
            var created = await SendIngestAsync(host, content);
            var outbox = await WaitForPipelineAsync(created.Value.DocumentId);
            var originalEvent = FiscalDocumentIngestedJson.Deserialize(outbox.Payload);
            await logs.WaitForAsync("type NFe, version 1: Processed");

            await using var publisher = Publisher(options);
            var conflictingEvent = originalEvent with { OccurredAt = originalEvent.OccurredAt.AddTicks(1) };
            Assert.That(
                await publisher.PublishAsync(conflictingEvent, CancellationToken.None),
                Is.EqualTo(PublicationStatus.Confirmed));

            await logs.WaitForAsync("quarantined with code EventIdentityConflict");
            var rejected = await ReadRejectedMessage(options);
            Assert.That(rejected, Is.Not.Null);
            Assert.That(rejected!.BasicProperties.MessageId, Is.EqualTo(originalEvent.EventId.ToString("D")));
            var rejectedEvent = FiscalDocumentIngestedJson.Deserialize(Encoding.UTF8.GetString(rejected.Body.Span));
            Assert.That(rejectedEvent, Is.EqualTo(conflictingEvent));
            await AssertPipelineCountsAsync(created.Value.DocumentId, originalEvent.EventId, expectedAttempts: 1);
        }
        finally
        {
            await StopWorkerHostAsync(host);
        }
    }

    [Test]
    public async Task Pipeline_RestartsWorkerWithDurableMessageBetweenDispatchAndConsumption()
    {
        var options = WorkerRabbitOptions();
        var content = await ReadSyntheticXmlAsync("cte", "cte.xml");
        var documentId = Guid.Empty;
        OutboxMessageRecord dispatched = null!;

        using (var logs = new PipelineLoggerProvider())
        using (var dispatcherHost = CreateWorkerHost(
            options, dispatcherEnabled: true, consumerEnabled: false, loggerProvider: logs))
        {
            await dispatcherHost.StartAsync();
            try
            {
                var created = await SendIngestAsync(dispatcherHost, content);
                Assert.That(created.IsSuccess, Is.True);
                documentId = created.Value.DocumentId;
                dispatched = await WaitForOutboxPublishedAsync(documentId);
                await using var verify = CreateContext();
                Assert.That(await verify.FiscalDocumentInbox.CountAsync(), Is.Zero);
                Assert.That(await verify.FiscalDocumentSummaries.CountAsync(), Is.Zero);
            }
            finally
            {
                await StopWorkerHostAsync(dispatcherHost);
            }
        }

        using var consumerLogs = new PipelineLoggerProvider();
        using var consumerHost = CreateWorkerHost(
            options, dispatcherEnabled: false, consumerEnabled: true, loggerProvider: consumerLogs);
        await consumerHost.StartAsync();
        try
        {
            await consumerLogs.WaitForAsync("type CTe, version 1: Processed");
            await AssertPipelineStateAsync(
                documentId,
                content,
                "00000000000000000000000000000000000000000003",
                FiscalDocumentType.CTe,
                DateTimeOffset.Parse("2025-01-02T13:30:00+00:00", CultureInfo.InvariantCulture),
                25.50m,
                "RJ",
                expectedAttemptCount: 1);
            Assert.That(dispatched.ProcessedAtUtcTicks, Is.Not.Null);
        }
        finally
        {
            await StopWorkerHostAsync(consumerHost);
        }
    }

    [Test]
    public async Task Pipeline_LateEventForDeletedDocumentIsTerminalAndDoesNotRecreateDocument()
    {
        var options = WorkerRabbitOptions();
        var content = await ReadSyntheticXmlAsync("cte", "cte.xml");
        Guid documentId;
        Guid eventId;
        using var logs = new PipelineLoggerProvider();

        using (var dispatcherHost = CreateWorkerHost(
            options, dispatcherEnabled: true, consumerEnabled: false))
        {
            await dispatcherHost.StartAsync();
            try
            {
                var created = await SendIngestAsync(dispatcherHost, content);
                documentId = created.Value.DocumentId;
                var outbox = await WaitForOutboxPublishedAsync(documentId);
                eventId = outbox.EventId;
                var document = await GetDetailsAsync(dispatcherHost, documentId);
                var deleted = await SendDeleteAsync(
                    dispatcherHost,
                    new DeleteFiscalDocumentCommand(documentId, document.Version));
                Assert.That(deleted.DocumentId, Is.EqualTo(documentId));

                await using var verify = CreateContext();
                Assert.Multiple(() =>
                {
                    Assert.That(verify.FiscalDocuments.Any(x => x.Id == documentId), Is.False);
                    Assert.That(verify.FiscalDocumentInbox.Any(x => x.EventId == eventId), Is.False);
                });
            }
            finally
            {
                await StopWorkerHostAsync(dispatcherHost);
            }
        }

        using (var consumerHost = CreateWorkerHost(
            options, dispatcherEnabled: false, consumerEnabled: true, loggerProvider: logs))
        {
            await consumerHost.StartAsync();
            try
            {
                await logs.WaitForAsync("type CTe, version 1: DocumentDeleted");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (true)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    await using var context = CreateContext();
                    var inbox = await context.FiscalDocumentInbox
                        .SingleOrDefaultAsync(x => x.EventId == eventId, timeout.Token);
                    if (inbox is not null)
                    {
                        Assert.Multiple(() =>
                        {
                            Assert.That(inbox.Outcome, Is.EqualTo((short)2));
                            Assert.That(context.FiscalDocuments.Any(x => x.Id == documentId), Is.False);
                            Assert.That(context.FiscalDocumentContents.Any(x => x.DocumentId == documentId), Is.False);
                            Assert.That(context.FiscalDocumentSummaries.Any(x => x.DocumentId == documentId), Is.False);
                        });
                        break;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
                }

                Assert.That(await ReadMessage(options), Is.Null);
            }
            finally
            {
                await StopWorkerHostAsync(consumerHost);
            }
        }
    }

    [Test]
    public async Task Pipeline_RollsBackAfterInjectedPostgreSqlTriggerFailureAndWorkerRestart()
    {
        var options = WorkerRabbitOptions();
        using var logs = new PipelineLoggerProvider();
        await InstallSummaryFailureTriggerAsync();
        try
        {
            Guid documentId;
            Guid eventId;
            using (var firstHost = CreateWorkerHost(
                options, dispatcherEnabled: true, consumerEnabled: true, logs))
            {
                await firstHost.StartAsync();
                try
                {
                    var content = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
                    var created = await SendIngestAsync(firstHost, content);
                    documentId = created.Value.DocumentId;
                    var outbox = await WaitForOutboxPublishedAsync(documentId);
                    eventId = outbox.EventId;
                    await WaitForSummaryFailureAsync();
                    await using var verify = CreateContext();
                    Assert.Multiple(() =>
                    {
                        Assert.That(verify.FiscalDocumentInbox.Count(), Is.Zero);
                        Assert.That(verify.FiscalDocumentSummaries.Count(), Is.Zero);
                    });
                }
                finally
                {
                    await StopWorkerHostAsync(firstHost);
                }
            }

            await RemoveSummaryFailureTriggerAsync();
            using (var restartedHost = CreateWorkerHost(
                options, dispatcherEnabled: false, consumerEnabled: true, logs))
            {
                await restartedHost.StartAsync();
                try
                {
                    await logs.WaitForAsync("type NFe, version 1: Processed");
                    await WaitForPipelineAsync(documentId);
                    await AssertPipelineCountsAsync(documentId, eventId, expectedAttempts: 1);
                }
                finally
                {
                    await StopWorkerHostAsync(restartedHost);
                }
            }
        }
        finally
        {
            await RemoveSummaryFailureTriggerAsync();
        }
    }

    [Test]
    public async Task Pipeline_ReconnectsToRabbitMqAfterBrokerApplicationRestartsWithoutRestartingWorker()
    {
        var options = WorkerRabbitOptions();
        options.Timeout = TimeSpan.FromMilliseconds(500);
        var dispatcherOptions = FastDispatcherOptions(options.Timeout);
        var consumerOptions = FastConsumerOptions();
        using var logs = new PipelineLoggerProvider();
        var mappedPort = broker.GetMappedPublicPort(5672);
        using var host = CreateWorkerHost(
            options, true, true, logs, dispatcherOptions, consumerOptions);
        await host.StartAsync();
        var brokerApplicationStopped = false;
        try
        {
            var warmupContent = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
            var warmup = await SendIngestAsync(host, warmupContent);
            await WaitForPipelineAsync(warmup.Value.DocumentId);

            brokerApplicationStopped = true;
            Assert.That(await RunRabbitMqControlCommandAsync("stop_app"), Is.Zero);
            await logs.WaitForAsync($"RabbitMQ consumer for queue {options.Queue} will reconnect");

            var recoveryContent = await ReadSyntheticXmlAsync("cte", "cte.xml");
            var created = await SendIngestAsync(host, recoveryContent);
            var failedAttempt = await WaitForOutboxRetryAsync(created.Value.DocumentId);
            var applicationLifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            await using (var verify = CreateContext())
            {
                Assert.Multiple(() =>
                {
                    Assert.That(failedAttempt.ProcessedAtUtcTicks, Is.Null);
                    Assert.That(
                        failedAttempt.LastFailureCode,
                        Is.AnyOf(
                            (short)OutboxFailureCode.PublisherUnavailable,
                            (short)OutboxFailureCode.IndeterminatePublication));
                    Assert.That(failedAttempt.TerminalAtUtcTicks, Is.Null);
                    Assert.That(failedAttempt.NextAttemptUtcTicks, Is.Not.Null);
                    Assert.That(verify.FiscalDocumentInbox.Any(x => x.DocumentId == created.Value.DocumentId), Is.False);
                    Assert.That(
                        verify.FiscalDocumentSummaries.Any(x => x.DocumentId == created.Value.DocumentId), Is.False);
                    Assert.That(applicationLifetime.ApplicationStopped.IsCancellationRequested, Is.False);
                });
            }

            Assert.That(broker.GetMappedPublicPort(5672), Is.EqualTo(mappedPort));
            Assert.That(await RunRabbitMqControlCommandAsync("start_app"), Is.Zero);
            brokerApplicationStopped = false;
            Assert.That(broker.GetMappedPublicPort(5672), Is.EqualTo(mappedPort));

            await WaitForConsumersAsync(options, 1);
            await logs.WaitForAsync("type CTe, version 1: Processed");
            var published = await WaitForPipelineAsync(created.Value.DocumentId);
            Assert.That(
                host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped
                    .IsCancellationRequested,
                Is.False);
            Assert.That(published.ProcessedAtUtcTicks, Is.Not.Null);
            Assert.That(published.AttemptCount, Is.GreaterThanOrEqualTo(2));
            await AssertPipelineStateAsync(
                created.Value.DocumentId,
                recoveryContent,
                "00000000000000000000000000000000000000000003",
                FiscalDocumentType.CTe,
                DateTimeOffset.Parse("2025-01-02T13:30:00+00:00", CultureInfo.InvariantCulture),
                25.50m,
                "RJ",
                expectedAttemptCount: published.AttemptCount);
            Assert.That(await ReadMessage(options), Is.Null);
        }
        finally
        {
            try
            {
                if (brokerApplicationStopped)
                {
                    var exitCode = await RunRabbitMqControlCommandAsync("start_app");
                    if (exitCode != 0)
                    {
                        throw new InvalidOperationException(
                            "The disposable RabbitMQ application could not be restored.");
                    }

                    brokerApplicationStopped = false;
                }
            }
            finally
            {
                await StopWorkerHostAsync(host);
            }
        }
    }

    [Test]
    public async Task Pipeline_RetriesAfterPostgreSqlConnectivityReturnsWithoutRestartingWorker()
    {
        var options = WorkerRabbitOptions();
        var consumerOptions = FastConsumerOptions();
        consumerOptions.InitialRetryDelay = TimeSpan.FromMilliseconds(100);
        consumerOptions.MaximumRetryDelay = TimeSpan.FromMilliseconds(100);
        using var logs = new PipelineLoggerProvider();
        Guid documentId;
        Guid eventId;

        using (var dispatcherHost = CreateWorkerHost(
            options, dispatcherEnabled: true, consumerEnabled: false))
        {
            await dispatcherHost.StartAsync();
            try
            {
                var content = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
                var created = await SendIngestAsync(dispatcherHost, content);
                documentId = created.Value.DocumentId;
                var published = await WaitForOutboxPublishedAsync(documentId);
                eventId = published.EventId;
            }
            finally
            {
                await StopWorkerHostAsync(dispatcherHost);
            }
        }

        var mappedPort = database.GetMappedPublicPort(5432);
        await database.PauseAsync();
        var databasePaused = true;
        try
        {
            var boundedConnection = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Timeout = 1,
                CommandTimeout = 1,
                Pooling = false
            };
            using var consumerHost = CreateWorkerHost(
                options,
                dispatcherEnabled: false,
                consumerEnabled: true,
                loggerProvider: logs,
                consumerOptions: consumerOptions,
                workerConnectionString: boundedConnection.ConnectionString);
            await consumerHost.StartAsync();
            try
            {
                await WaitForConsumersAsync(options, 1);
                await logs.WaitForCountAsync("was not acknowledged; retrying", 2);
                await WaitForUnacknowledgedMessageAsync(options, 1);
                Assert.That(
                    consumerHost.Services.GetRequiredService<IHostApplicationLifetime>()
                        .ApplicationStopped.IsCancellationRequested,
                    Is.False);

                await database.UnpauseAsync();
                databasePaused = false;
                Assert.That(database.GetMappedPublicPort(5432), Is.EqualTo(mappedPort));

                await WaitForPipelineAsync(documentId);
                await logs.WaitForAsync("type NFe, version 1: Processed");
                await AssertPipelineStateAsync(
                    documentId,
                    await ReadSyntheticXmlAsync("nfe", "nfe.xml"),
                    "00000000000000000000000000000000000000000001",
                    FiscalDocumentType.NFe,
                    DateTimeOffset.Parse("2025-01-02T10:30:00-03:00", CultureInfo.InvariantCulture),
                    123.45m,
                    "SP",
                    expectedAttemptCount: 1);
                Assert.That(
                    consumerHost.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped
                        .IsCancellationRequested,
                    Is.False);
                await using var verify = CreateContext();
                Assert.That(
                    await verify.FiscalDocumentInbox.CountAsync(x => x.EventId == eventId),
                    Is.EqualTo(1));
                Assert.That(await ReadMessage(options), Is.Null);
            }
            finally
            {
                if (databasePaused)
                {
                    await database.UnpauseAsync();
                    databasePaused = false;
                }

                await StopWorkerHostAsync(consumerHost);
            }
        }
        finally
        {
            if (databasePaused)
            {
                await database.UnpauseAsync();
            }
        }
    }

    [Test]
    public async Task Pipeline_TwoWorkerHostsCoordinateDispatchAndConcurrentDuplicateConsumption()
    {
        var options = WorkerRabbitOptions();
        var duplicateGate = new ConcurrentDuplicateGate();
        using var logs = new PipelineLoggerProvider();
        using var firstHost = CreateWorkerHost(
            options, true, true, logs, configureServices: services =>
                AddDuplicateGate(services, duplicateGate));
        using var secondHost = CreateWorkerHost(
            options, true, true, logs, configureServices: services =>
                AddDuplicateGate(services, duplicateGate));
        await firstHost.StartAsync();
        try
        {
            await secondHost.StartAsync();
            try
            {
                await WaitForConsumersAsync(options, 2);
                var content = await ReadSyntheticXmlAsync("nfe", "nfe.xml");
                var created = await SendIngestAsync(firstHost, content);
                var outbox = await WaitForPipelineAsync(created.Value.DocumentId);
                var ingestionEvent = FiscalDocumentIngestedJson.Deserialize(outbox.Payload);
                await logs.WaitForAsync("type NFe, version 1: Processed");

                duplicateGate.Arm(ingestionEvent.EventId);
                await using var publisher = Publisher(options);
                Assert.That(
                    await publisher.PublishAsync(ingestionEvent, CancellationToken.None),
                    Is.EqualTo(PublicationStatus.Confirmed));
                Assert.That(
                    await publisher.PublishAsync(ingestionEvent, CancellationToken.None),
                    Is.EqualTo(PublicationStatus.Confirmed));
                await logs.WaitForCountAsync("type NFe, version 1: Duplicate", 2);
                await AssertPipelineCountsAsync(created.Value.DocumentId, ingestionEvent.EventId, expectedAttempts: 1);
            }
            finally
            {
                await StopWorkerHostAsync(secondHost);
            }

            await WaitForConsumersAsync(options, 1);
        }
        finally
        {
            await StopWorkerHostAsync(firstHost);
        }
    }

    [Test]
    public async Task WorkerHost_StartsWithoutExternalDependenciesWhenBothServicesAreDisabled()
    {
        using var host = CreateWorkerHost(
            rabbitOptions: null, dispatcherEnabled: false, consumerEnabled: false);
        await host.StartAsync();
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(host.Services.GetService<OutboxDispatcherHostedService>(), Is.Null);
                Assert.That(host.Services.GetService<FiscalDocumentConsumerHostedService>(), Is.Null);
                Assert.That(host.Services.GetService<FiscalDocumentsDbContext>(), Is.Null);
            });
        }
        finally
        {
            await StopWorkerHostAsync(host);
        }
    }

    private IHost CreateWorkerHost(
        RabbitMqOptions? rabbitOptions,
        bool dispatcherEnabled,
        bool consumerEnabled,
        PipelineLoggerProvider? loggerProvider = null,
        OutboxDispatcherOptions? dispatcherOptions = null,
        FiscalDocumentConsumerOptions? consumerOptions = null,
        Action<IServiceCollection>? configureServices = null,
        string? workerConnectionString = null)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["OutboxDispatcher:Enabled"] = dispatcherEnabled.ToString(CultureInfo.InvariantCulture),
            ["FiscalDocumentConsumer:Enabled"] = consumerEnabled.ToString(CultureInfo.InvariantCulture)
        };
        if (dispatcherEnabled || consumerEnabled)
        {
            ArgumentNullException.ThrowIfNull(rabbitOptions);
            values["ConnectionStrings:FiscalDocuments"] = workerConnectionString ?? connectionString;
            values["RabbitMq:Host"] = rabbitOptions.Host;
            values["RabbitMq:Port"] = rabbitOptions.Port.ToString(CultureInfo.InvariantCulture);
            values["RabbitMq:VirtualHost"] = rabbitOptions.VirtualHost;
            values["RabbitMq:UserName"] = rabbitOptions.UserName;
            values["RabbitMq:Password"] = rabbitOptions.Password;
            values["RabbitMq:Exchange"] = rabbitOptions.Exchange;
            values["RabbitMq:Queue"] = rabbitOptions.Queue;
            values["RabbitMq:RoutingKey"] = rabbitOptions.RoutingKey;
            values["RabbitMq:RejectedExchange"] = rabbitOptions.RejectedExchange;
            values["RabbitMq:RejectedQueue"] = rabbitOptions.RejectedQueue;
            values["RabbitMq:RejectedRoutingKey"] = rabbitOptions.RejectedRoutingKey;
            values["RabbitMq:Timeout"] = rabbitOptions.Timeout.ToString("c", CultureInfo.InvariantCulture);

            if (dispatcherEnabled)
            {
                var options = dispatcherOptions ?? FastDispatcherOptions(rabbitOptions.Timeout);
                values["OutboxDispatcher:PollInterval"] = options.PollInterval.ToString("c", CultureInfo.InvariantCulture);
                values["OutboxDispatcher:BatchSize"] = options.BatchSize.ToString(CultureInfo.InvariantCulture);
                values["OutboxDispatcher:LeaseDuration"] = options.LeaseDuration.ToString("c", CultureInfo.InvariantCulture);
                values["OutboxDispatcher:InitialRetryDelay"] = options.InitialRetryDelay.ToString("c", CultureInfo.InvariantCulture);
                values["OutboxDispatcher:MaximumRetryDelay"] = options.MaximumRetryDelay.ToString("c", CultureInfo.InvariantCulture);
                values["OutboxDispatcher:RetryJitterRatio"] = options.RetryJitterRatio.ToString(CultureInfo.InvariantCulture);
                values["OutboxDispatcher:FinalizationTimeout"] =
                    options.FinalizationTimeout.ToString("c", CultureInfo.InvariantCulture);
                values["OutboxDispatcher:LeaseSafetyMargin"] =
                    options.LeaseSafetyMargin.ToString("c", CultureInfo.InvariantCulture);
                values["OutboxDispatcher:ShutdownTimeout"] =
                    options.ShutdownTimeout.ToString("c", CultureInfo.InvariantCulture);
            }

            if (consumerEnabled)
            {
                var options = consumerOptions ?? FastConsumerOptions();
                values["FiscalDocumentConsumer:MaximumMessageBytes"] =
                    options.MaximumMessageBytes.ToString(CultureInfo.InvariantCulture);
                values["FiscalDocumentConsumer:InitialRetryDelay"] =
                    options.InitialRetryDelay.ToString("c", CultureInfo.InvariantCulture);
                values["FiscalDocumentConsumer:MaximumRetryDelay"] =
                    options.MaximumRetryDelay.ToString("c", CultureInfo.InvariantCulture);
                values["FiscalDocumentConsumer:InitialReconnectDelay"] =
                    options.InitialReconnectDelay.ToString("c", CultureInfo.InvariantCulture);
                values["FiscalDocumentConsumer:MaximumReconnectDelay"] =
                    options.MaximumReconnectDelay.ToString("c", CultureInfo.InvariantCulture);
                values["FiscalDocumentConsumer:RetryJitterRatio"] =
                    options.RetryJitterRatio.ToString(CultureInfo.InvariantCulture);
                values["FiscalDocumentConsumer:ShutdownTimeout"] =
                    options.ShutdownTimeout.ToString("c", CultureInfo.InvariantCulture);
            }
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new HostBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                if (loggerProvider is not null)
                {
                    logging.AddProvider(loggerProvider);
                }
            })
            .ConfigureServices(services =>
            {
                services.AddFiscalDocumentsWorker(configuration);
                if (dispatcherEnabled || consumerEnabled)
                {
                    services.AddSingleton<ICurrentActor>(new SyntheticActor());
                }

                configureServices?.Invoke(services);
            })
            .Build();
    }

    private static OutboxDispatcherOptions FastDispatcherOptions(TimeSpan publisherTimeout) => new()
    {
        Enabled = true,
        PollInterval = TimeSpan.FromMilliseconds(25),
        BatchSize = 10,
        LeaseDuration = TimeSpan.FromSeconds(20),
        InitialRetryDelay = TimeSpan.FromMilliseconds(50),
        MaximumRetryDelay = TimeSpan.FromMilliseconds(150),
        RetryJitterRatio = 0,
        FinalizationTimeout = publisherTimeout < TimeSpan.FromSeconds(1)
            ? publisherTimeout
            : TimeSpan.FromSeconds(1),
        LeaseSafetyMargin = TimeSpan.FromSeconds(1),
        ShutdownTimeout = TimeSpan.FromSeconds(10)
    };

    private static FiscalDocumentConsumerOptions FastConsumerOptions() => new()
    {
        Enabled = true,
        MaximumMessageBytes = 64 * 1024,
        InitialRetryDelay = TimeSpan.FromMilliseconds(25),
        MaximumRetryDelay = TimeSpan.FromMilliseconds(100),
        InitialReconnectDelay = TimeSpan.FromMilliseconds(25),
        MaximumReconnectDelay = TimeSpan.FromMilliseconds(100),
        RetryJitterRatio = 0,
        ShutdownTimeout = TimeSpan.FromSeconds(10)
    };

    private RabbitMqOptions WorkerRabbitOptions()
    {
        return new RabbitMqOptions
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
            Timeout = TimeSpan.FromSeconds(2)
        };
    }

    private static async Task<byte[]> ReadSyntheticXmlAsync(string folder, string file)
    {
        var xml = await File.ReadAllTextAsync(Path.Combine(
            TestContext.CurrentContext.TestDirectory, "samples", "xml", folder, file));
        var encoding = folder == "nfse" ? Encoding.Unicode : Encoding.UTF8;
        if (folder == "nfse")
        {
            xml = xml.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.Ordinal);
        }

        return encoding.GetPreamble().Concat(encoding.GetBytes(xml)).ToArray();
    }

    private static byte[] AppendSyntheticComment(string folder, byte[] original)
    {
        var encoding = folder == "nfse" ? Encoding.Unicode : Encoding.UTF8;
        return original.Concat(encoding.GetBytes("\n<!-- synthetic content change -->")).ToArray();
    }

    private static async Task<ApplicationResult<IngestFiscalDocumentResult>> SendIngestAsync(
        IHost host,
        byte[] content)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISender>()
            .Send(new IngestFiscalDocumentCommand(content));
    }

    private static async Task<UpdateFiscalDocumentResult> SendUpdateAsync(
        IHost host,
        UpdateFiscalDocumentCommand command)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ISender>().Send(command)).Value;
    }

    private static async Task<DeleteFiscalDocumentResult> SendDeleteAsync(
        IHost host,
        DeleteFiscalDocumentCommand command)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ISender>().Send(command)).Value;
    }

    private static async Task<FiscalDocumentDetails> GetDetailsAsync(IHost host, Guid documentId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IFiscalDocumentReadStore>()
            .GetByIdAsync(documentId, CancellationToken.None))!;
    }

    private async Task<OutboxMessageRecord> WaitForPipelineAsync(Guid documentId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var outbox = await context.OutboxMessages.SingleOrDefaultAsync(
                x => x.DocumentId == documentId, timeout.Token);
            if (outbox?.ProcessedAtUtcTicks is not null
                && await context.FiscalDocumentInbox.AnyAsync(x => x.EventId == outbox.EventId, timeout.Token)
                && await context.FiscalDocumentSummaries.AnyAsync(x => x.DocumentId == documentId, timeout.Token))
            {
                return outbox;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private async Task<OutboxMessageRecord> WaitForOutboxPublishedAsync(Guid documentId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var outbox = await context.OutboxMessages.SingleOrDefaultAsync(
                x => x.DocumentId == documentId, timeout.Token);
            if (outbox?.ProcessedAtUtcTicks is not null)
            {
                return outbox;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private async Task<OutboxMessageRecord> WaitForOutboxRetryAsync(Guid documentId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var outbox = await context.OutboxMessages.SingleOrDefaultAsync(
                x => x.DocumentId == documentId, timeout.Token);
            if (outbox is
                {
                    AttemptCount: > 0,
                    ProcessedAtUtcTicks: null,
                    NextAttemptUtcTicks: not null,
                    TerminalAtUtcTicks: null
                }
                && outbox.LastFailureCode is (short)OutboxFailureCode.PublisherUnavailable
                    or (short)OutboxFailureCode.IndeterminatePublication)
            {
                return outbox;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private async Task WaitForUnacknowledgedMessageAsync(RabbitMqOptions options, int expectedCount)
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://{broker.Hostname}:{broker.GetMappedPublicPort(15672)}")
        };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.UserName}:{options.Password}")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            using var response = await client.GetAsync(
                $"/api/queues/{Uri.EscapeDataString(options.VirtualHost)}/{Uri.EscapeDataString(options.Queue)}",
                timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
                continue;
            }

            response.EnsureSuccessStatusCode();
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var queue = payload.RootElement;
            if (queue.GetProperty("messages_unacknowledged").GetInt32() == expectedCount)
            {
                Assert.That(queue.GetProperty("messages_ready").GetInt32(), Is.Zero);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private async Task WaitForOutboxAttemptAsync(Guid eventId, int attempts, bool published)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var outbox = await context.OutboxMessages.SingleAsync(x => x.EventId == eventId, timeout.Token);
            if (outbox.AttemptCount == attempts
                && (outbox.ProcessedAtUtcTicks is not null) == published)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private async Task AssertPipelineStateAsync(
        Guid documentId,
        byte[] expectedContent,
        string expectedIdentity,
        FiscalDocumentType expectedType,
        DateTimeOffset expectedIssuedAt,
        decimal expectedTotal,
        string? expectedState,
        int expectedAttemptCount)
    {
        await using var context = CreateContext();
        var document = await context.FiscalDocuments.SingleAsync(x => x.Id == documentId);
        var content = await context.FiscalDocumentContents.SingleAsync(x => x.DocumentId == documentId);
        var outbox = await context.OutboxMessages.SingleAsync(x => x.DocumentId == documentId);
        var inbox = await context.FiscalDocumentInbox.SingleAsync(x => x.EventId == outbox.EventId);
        var summary = await context.FiscalDocumentSummaries.SingleAsync(x => x.DocumentId == documentId);
        var ingestionEvent = FiscalDocumentIngestedJson.Deserialize(outbox.Payload);
        var expectedFingerprint = SHA256.HashData(
            Encoding.UTF8.GetBytes(FiscalDocumentIngestedJson.Serialize(ingestionEvent)));

        Assert.Multiple(() =>
        {
            Assert.That(document.DocumentType, Is.EqualTo((int)expectedType));
            Assert.That(document.FiscalIdentity, Is.EqualTo(expectedIdentity));
            Assert.That(document.ContentHash, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(expectedContent))));
            Assert.That(content.OriginalContent, Is.EqualTo(expectedContent));
            Assert.That(outbox.EventId, Is.EqualTo(ingestionEvent.EventId));
            Assert.That(outbox.DocumentId, Is.EqualTo(documentId));
            Assert.That(outbox.EventType, Is.EqualTo(FiscalDocumentIngestedJson.EventType));
            Assert.That(outbox.EventVersion, Is.EqualTo(1));
            Assert.That(outbox.OccurredAtUtcTicks, Is.EqualTo(ingestionEvent.OccurredAt.UtcTicks));
            Assert.That(ingestionEvent.DocumentType, Is.EqualTo(expectedType));
            Assert.That(ingestionEvent.EventVersion, Is.EqualTo(1));
            Assert.That(ingestionEvent.OccurredAt.Offset, Is.EqualTo(TimeSpan.Zero));
            Assert.That(outbox.AttemptCount, Is.EqualTo(expectedAttemptCount));
            Assert.That(outbox.ProcessedAtUtcTicks, Is.Not.Null);
            Assert.That(outbox.LeaseId, Is.Null);
            Assert.That(outbox.NextAttemptUtcTicks, Is.Null);
            Assert.That(inbox.DocumentId, Is.EqualTo(documentId));
            Assert.That(inbox.EventType, Is.EqualTo(FiscalDocumentIngestedJson.EventType));
            Assert.That(inbox.DocumentType, Is.EqualTo((int)expectedType));
            Assert.That(inbox.EventVersion, Is.EqualTo(1));
            Assert.That(inbox.PayloadFingerprint, Is.EqualTo(expectedFingerprint));
            Assert.That(inbox.Outcome, Is.EqualTo((short)1));
            Assert.That(summary.DocumentType, Is.EqualTo((int)expectedType));
            Assert.That(summary.IssuedAtUtcTicks, Is.EqualTo(expectedIssuedAt.UtcTicks));
            Assert.That(summary.IssuedAtOffsetMinutes, Is.EqualTo(expectedIssuedAt.Offset.TotalMinutes));
            Assert.That(summary.TotalAmount, Is.EqualTo(expectedTotal));
            Assert.That(summary.StateCode, Is.EqualTo(expectedState));
        });
    }

    private async Task AssertOriginalContentAndSummaryAsync(
        Guid documentId,
        byte[] expectedContent,
        string expectedIdentity,
        FiscalDocumentType expectedType,
        DateTimeOffset expectedIssuedAt,
        decimal expectedTotal,
        string? expectedState)
    {
        await using var context = CreateContext();
        var document = await context.FiscalDocuments.SingleAsync(x => x.Id == documentId);
        var content = await context.FiscalDocumentContents.SingleAsync(x => x.DocumentId == documentId);
        var summary = await context.FiscalDocumentSummaries.SingleAsync(x => x.DocumentId == documentId);
        var outboxEventCount = await context.OutboxMessages.CountAsync(x => x.DocumentId == documentId);
        Assert.Multiple(() =>
        {
            Assert.That(document.DocumentType, Is.EqualTo((int)expectedType));
            Assert.That(document.FiscalIdentity, Is.EqualTo(expectedIdentity));
            Assert.That(document.ContentHash, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(expectedContent))));
            Assert.That(content.OriginalContent, Is.EqualTo(expectedContent));
            Assert.That(summary.DocumentType, Is.EqualTo((int)expectedType));
            Assert.That(summary.IssuedAtUtcTicks, Is.EqualTo(expectedIssuedAt.UtcTicks));
            Assert.That(summary.IssuedAtOffsetMinutes, Is.EqualTo(expectedIssuedAt.Offset.TotalMinutes));
            Assert.That(summary.TotalAmount, Is.EqualTo(expectedTotal));
            Assert.That(summary.StateCode, Is.EqualTo(expectedState));
            Assert.That(outboxEventCount, Is.EqualTo(1));
        });
    }

    private async Task AssertPipelineCountsAsync(Guid documentId, Guid eventId, int? expectedAttempts)
    {
        await using var context = CreateContext();
        var outbox = await context.OutboxMessages.SingleAsync(x => x.EventId == eventId);
        Assert.Multiple(() =>
        {
            Assert.That(context.FiscalDocuments.Count(x => x.Id == documentId), Is.EqualTo(1));
            Assert.That(context.FiscalDocumentContents.Count(x => x.DocumentId == documentId), Is.EqualTo(1));
            Assert.That(context.OutboxMessages.Count(x => x.DocumentId == documentId), Is.EqualTo(1));
            Assert.That(context.FiscalDocumentInbox.Count(x => x.EventId == eventId), Is.EqualTo(1));
            Assert.That(context.FiscalDocumentSummaries.Count(x => x.DocumentId == documentId), Is.EqualTo(1));
            Assert.That(outbox.ProcessedAtUtcTicks, Is.Not.Null);
            Assert.That(outbox.AttemptCount, Is.EqualTo(expectedAttempts));
        });
    }

    private async Task AssertDeletedDocumentKeepsInboxAsync(Guid documentId, Guid eventId)
    {
        await using var context = CreateContext();
        Assert.Multiple(() =>
        {
            Assert.That(context.FiscalDocuments.Count(x => x.Id == documentId), Is.Zero);
            Assert.That(context.FiscalDocumentContents.Count(x => x.DocumentId == documentId), Is.Zero);
            Assert.That(context.FiscalDocumentSummaries.Count(x => x.DocumentId == documentId), Is.Zero);
            Assert.That(context.FiscalDocumentInbox.Count(x => x.EventId == eventId), Is.EqualTo(1));
            Assert.That(context.OutboxMessages.Count(x => x.EventId == eventId), Is.EqualTo(1));
        });
    }

    private async Task MakePublishedEventPending(Guid eventId)
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE outbox_messages
            SET processed_at_utc_ticks = NULL,
                next_attempt_utc_ticks = 1,
                last_failure_code = NULL,
                lease_id = NULL,
                lease_expires_at_utc_ticks = NULL
            WHERE event_id = {eventId}
            """);
    }

    private async Task<BasicGetResult?> ReadRejectedMessage(RabbitMqOptions options)
    {
        await using var connection = await Connect();
        await using var channel = await connection.CreateChannelAsync();
        return await channel.BasicGetAsync(options.RejectedQueue, autoAck: true);
    }

    private async Task WaitForConsumersAsync(RabbitMqOptions options, int expectedCount)
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri($"http://{broker.Hostname}:{broker.GetMappedPublicPort(15672)}")
        };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.UserName}:{options.Password}")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            using var response = await client.GetAsync(
                $"/api/queues/{Uri.EscapeDataString(options.VirtualHost)}/{Uri.EscapeDataString(options.Queue)}",
                timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
                continue;
            }

            response.EnsureSuccessStatusCode();
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (payload.RootElement.GetProperty("consumer_details").GetArrayLength() == expectedCount)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private async Task<long> RunRabbitMqControlCommandAsync(string action)
    {
        var result = await broker.ExecAsync(["rabbitmqctl", action]);
        return result.ExitCode
            ?? throw new InvalidOperationException("The RabbitMQ control command returned no exit code.");
    }

    private async Task InstallSummaryFailureTriggerAsync()
    {
        await RemoveSummaryFailureTriggerAsync();
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE fiscal_pipeline_failure_sequence START WITH 1;
            CREATE FUNCTION fiscal_pipeline_reject_summary() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM nextval('fiscal_pipeline_failure_sequence');
                RAISE EXCEPTION 'synthetic pipeline persistence failure' USING ERRCODE = 'P0001';
            END;
            $$;
            CREATE TRIGGER fiscal_pipeline_reject_summary
            BEFORE INSERT ON fiscal_document_summaries FOR EACH ROW
            EXECUTE FUNCTION fiscal_pipeline_reject_summary();
            """);
    }

    private async Task RemoveSummaryFailureTriggerAsync()
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER IF EXISTS fiscal_pipeline_reject_summary ON fiscal_document_summaries;
            DROP FUNCTION IF EXISTS fiscal_pipeline_reject_summary();
            DROP SEQUENCE IF EXISTS fiscal_pipeline_failure_sequence;
            """);
    }

    private async Task WaitForSummaryFailureAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(timeout.Token);
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await using var command = new NpgsqlCommand(
                "SELECT is_called FROM fiscal_pipeline_failure_sequence", connection);
            if (await command.ExecuteScalarAsync(timeout.Token) is true)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private static async Task StopWorkerHostAsync(IHost host)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await host.StopAsync(timeout.Token);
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

    private static void AddDuplicateGate(IServiceCollection services, ConcurrentDuplicateGate gate)
    {
        services.AddSingleton(gate);
        services.RemoveAll<IFiscalDocumentEventProcessingStore>();
        services.AddScoped<IFiscalDocumentEventProcessingStore>(provider =>
            new BarrierEventProcessingStore(
                new FiscalDocumentEventProcessingStore(
                    provider.GetRequiredService<FiscalDocumentsDbContext>()),
                provider.GetRequiredService<ConcurrentDuplicateGate>()));
    }

    private sealed record SyntheticActor : ICurrentActor
    {
        public string? ActorId => "synthetic-phase5d-support";
    }

    private sealed class ConcurrentIngestionBarrier
    {
        private readonly PairBarrier hashLookups = new();
        private readonly PairBarrier identityLookups = new();

        public Task AfterHashLookupAsync(CancellationToken cancellationToken) =>
            hashLookups.ArriveAsync(cancellationToken);

        public Task AfterIdentityLookupAsync(CancellationToken cancellationToken) =>
            identityLookups.ArriveAsync(cancellationToken);
    }

    private sealed class PairBarrier
    {
        private readonly TaskCompletionSource release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public async Task ArriveAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref arrivals) == 2)
            {
                release.TrySetResult();
            }

            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        }
    }

    private sealed class BarrierIngestionStore(
        IFiscalDocumentIngestionStore inner,
        ConcurrentIngestionBarrier barrier) : IFiscalDocumentIngestionStore
    {
        public async Task<ExistingFiscalDocument?> FindByHashAsync(
            ContentHash hash,
            CancellationToken cancellationToken)
        {
            var result = await inner.FindByHashAsync(hash, cancellationToken);
            await barrier.AfterHashLookupAsync(cancellationToken);
            return result;
        }

        public async Task<ExistingFiscalDocument?> FindByIdentityAsync(
            FiscalIdentity identity,
            CancellationToken cancellationToken)
        {
            var result = await inner.FindByIdentityAsync(identity, cancellationToken);
            await barrier.AfterIdentityLookupAsync(cancellationToken);
            return result;
        }

        public Task<IngestionWriteResult> CreateAsync(
            FiscalDocument document,
            ReadOnlyMemory<byte> originalContent,
            FiscalDocumentIngested ingestionEvent,
            CancellationToken cancellationToken) =>
            inner.CreateAsync(document, originalContent, ingestionEvent, cancellationToken);
    }

    private sealed class ConcurrentDuplicateGate
    {
        private readonly object sync = new();
        private readonly PairBarrier barrier = new();
        private Guid eventId;
        private bool armed;

        public void Arm(Guid value)
        {
            lock (sync)
            {
                eventId = value;
                armed = true;
            }
        }

        public Task WaitIfArmedAsync(Guid candidateEventId, CancellationToken cancellationToken)
        {
            lock (sync)
            {
                return armed && eventId == candidateEventId
                    ? barrier.ArriveAsync(cancellationToken)
                    : Task.CompletedTask;
            }
        }
    }

    private sealed class BarrierEventProcessingStore(
        IFiscalDocumentEventProcessingStore inner,
        ConcurrentDuplicateGate gate) : IFiscalDocumentEventProcessingStore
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
            await gate.WaitIfArmedAsync(ingestionEvent.EventId, cancellationToken);
            return await inner.RecordAsync(ingestionEvent, summary, cancellationToken);
        }
    }

    private sealed class PipelineLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> messages = new();
        private readonly SemaphoreSlim changed = new(0);

        public ILogger CreateLogger(string categoryName) => new PipelineLogger(this);

        public void Dispose()
        {
        }

        public async Task WaitForAsync(string expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                while (!messages.Any(message => message.Contains(expected, StringComparison.Ordinal)))
                {
                    await changed.WaitAsync(timeout.Token);
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Expected log message '{expected}' was not observed. Recent logs: {string.Join(" | ", messages.TakeLast(20))}");
            }
        }

        public async Task WaitForCountAsync(string expected, int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (messages.Count(message => message.Contains(expected, StringComparison.Ordinal)) < count)
            {
                await changed.WaitAsync(timeout.Token);
            }
        }

        private void Record(string message)
        {
            messages.Enqueue(message);
            changed.Release();
        }

        private sealed class PipelineLogger(PipelineLoggerProvider owner) : ILogger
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

using System.Text;
using System.Text.Json;
using FiscalDocuments.Application.Common;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.ProcessIngestedEvent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace FiscalDocuments.Infrastructure.Messaging;

public sealed class RabbitMqFiscalDocumentConsumer(
    RabbitMqOptions rabbitOptions,
    FiscalDocumentConsumerOptions consumerOptions,
    IServiceScopeFactory scopeFactory,
    TimeProvider timeProvider,
    ILogger<RabbitMqFiscalDocumentConsumer> logger)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly RabbitMqOptions rabbitOptions =
        (rabbitOptions ?? throw new ArgumentNullException(nameof(rabbitOptions))).ValidatedCopy();
    private readonly FiscalDocumentConsumerOptions consumerOptions =
        (consumerOptions ?? throw new ArgumentNullException(nameof(consumerOptions))).ValidatedCopy();
    private readonly IServiceScopeFactory scopeFactory =
        scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    private readonly TimeProvider timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly ILogger<RabbitMqFiscalDocumentConsumer> logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var reconnectAttempt = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                await RunSessionAsync(stoppingToken);
                stoppingToken.ThrowIfCancellationRequested();
                throw new IOException("The RabbitMQ consumer session ended unexpectedly.");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                reconnectAttempt = IncrementSaturated(reconnectAttempt);
                delay = ExponentialBackoffRetryPolicy.GetDelay(
                    reconnectAttempt,
                    consumerOptions.InitialReconnectDelay,
                    consumerOptions.MaximumReconnectDelay,
                    consumerOptions.RetryJitterRatio,
                    Random.Shared.NextDouble());
                logger.LogWarning(
                    "RabbitMQ consumer for queue {Queue} will reconnect after {Delay}; attempt {Attempt}, failure type {FailureType}",
                    rabbitOptions.Queue, delay, reconnectAttempt, exception.GetType().Name);
                if (!stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(delay, timeProvider, stoppingToken);
                }
            }
        }
    }

    private async Task RunSessionAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = rabbitOptions.Host,
            Port = rabbitOptions.Port,
            VirtualHost = rabbitOptions.VirtualHost,
            UserName = rabbitOptions.UserName,
            Password = rabbitOptions.Password,
            RequestedConnectionTimeout = rabbitOptions.Timeout,
            ContinuationTimeout = rabbitOptions.Timeout,
            AutomaticRecoveryEnabled = false,
            TopologyRecoveryEnabled = false,
            ClientProvidedName = "fiscal-documents-consumer"
        };
        await using var connection = await factory.CreateConnectionAsync(stoppingToken);
        await using var consumerChannel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
        await using var quarantineChannel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true),
            stoppingToken);

        await DeclareTopologyAsync(consumerChannel, quarantineChannel, stoppingToken);
        await consumerChannel.BasicQosAsync(0, 1, global: false, stoppingToken);

        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionFailure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        consumerChannel.ChannelShutdownAsync += (_, _) =>
        {
            shutdown.TrySetResult();
            return Task.CompletedTask;
        };

        var consumer = new AsyncEventingBasicConsumer(consumerChannel);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            try
            {
                await HandleDeliveryAsync(delivery, consumerChannel, quarantineChannel, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                shutdown.TrySetResult();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                sessionFailure.TrySetResult(exception);
            }
        };

        var consumerTag = await consumerChannel.BasicConsumeAsync(
            rabbitOptions.Queue,
            autoAck: false,
            consumer,
            stoppingToken);
        using var cancellationRegistration = stoppingToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            shutdown);

        await Task.WhenAny(shutdown.Task, sessionFailure.Task).WaitAsync(stoppingToken);
        stoppingToken.ThrowIfCancellationRequested();
        if (sessionFailure.Task.IsCompletedSuccessfully)
        {
            throw await sessionFailure.Task;
        }

        if (consumerChannel.IsOpen)
        {
            await consumerChannel.BasicCancelAsync(consumerTag, noWait: true, CancellationToken.None);
        }

        if (!stoppingToken.IsCancellationRequested)
        {
            throw new IOException("The RabbitMQ consumer channel closed.");
        }
    }

    private async Task DeclareTopologyAsync(
        IChannel consumerChannel,
        IChannel quarantineChannel,
        CancellationToken cancellationToken)
    {
        await consumerChannel.ExchangeDeclareAsync(
            rabbitOptions.Exchange, ExchangeType.Direct, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);
        await consumerChannel.QueueDeclareAsync(
            rabbitOptions.Queue, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: cancellationToken);
        await consumerChannel.QueueBindAsync(
            rabbitOptions.Queue, rabbitOptions.Exchange, rabbitOptions.RoutingKey,
            cancellationToken: cancellationToken);

        await quarantineChannel.ExchangeDeclareAsync(
            rabbitOptions.RejectedExchange, ExchangeType.Direct, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);
        await quarantineChannel.QueueDeclareAsync(
            rabbitOptions.RejectedQueue, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: cancellationToken);
        await quarantineChannel.QueueBindAsync(
            rabbitOptions.RejectedQueue, rabbitOptions.RejectedExchange, rabbitOptions.RejectedRoutingKey,
            cancellationToken: cancellationToken);
    }

    private async Task HandleDeliveryAsync(
        BasicDeliverEventArgs delivery,
        IChannel consumerChannel,
        IChannel quarantineChannel,
        CancellationToken cancellationToken)
    {
        var body = delivery.Body.Length <= consumerOptions.MaximumMessageBytes
            ? new ReadOnlyMemory<byte>(delivery.Body.ToArray())
            : delivery.Body;
        var validation = Validate(delivery.BasicProperties, body);
        var attempt = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (validation.FailureCode is { } validationFailure)
                {
                    await PublishRejectedAsync(
                        quarantineChannel, delivery.BasicProperties, body, validationFailure, cancellationToken);
                    await consumerChannel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);
                    LogRejected(delivery.BasicProperties, validation.IngestionEvent, validationFailure);
                    return;
                }

                var ingestionEvent = validation.IngestionEvent
                    ?? throw new InvalidOperationException("The validated event is missing.");
                using var scope = scopeFactory.CreateScope();
                var sender = scope.ServiceProvider.GetRequiredService<MediatR.ISender>();
                var result = await sender.Send(
                    new ProcessFiscalDocumentIngestedCommand(ingestionEvent),
                    cancellationToken);

                if (result.Status == FiscalDocumentEventProcessingStatus.PermanentFailure)
                {
                    var failureCode = result.FailureCode?.ToString() ?? "UnclassifiedProcessingFailure";
                    await PublishRejectedAsync(
                        quarantineChannel, delivery.BasicProperties, body, failureCode, cancellationToken);
                    await consumerChannel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);
                    logger.LogError(
                        "Fiscal event {EventId} for document {DocumentId}, type {DocumentType}, version {EventVersion} " +
                        "was quarantined with code {FailureCode}",
                        ingestionEvent.EventId, ingestionEvent.DocumentId, ingestionEvent.DocumentType,
                        ingestionEvent.EventVersion, failureCode);
                    return;
                }

                await consumerChannel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);
                logger.LogInformation(
                    "Fiscal event {EventId} for document {DocumentId}, type {DocumentType}, version {EventVersion}: {Result}",
                    ingestionEvent.EventId, ingestionEvent.DocumentId, ingestionEvent.DocumentType,
                    ingestionEvent.EventVersion, result.Status);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (!consumerChannel.IsOpen)
                {
                    throw;
                }

                attempt = IncrementSaturated(attempt);
                var delay = ExponentialBackoffRetryPolicy.GetDelay(
                    attempt,
                    consumerOptions.InitialRetryDelay,
                    consumerOptions.MaximumRetryDelay,
                    consumerOptions.RetryJitterRatio,
                    Random.Shared.NextDouble());
                logger.LogWarning(
                    "Fiscal event {EventId} for document {DocumentId} was not acknowledged; retrying after {Delay}, " +
                    "attempt {Attempt}, failure type {FailureType}",
                    validation.IngestionEvent?.EventId, validation.IngestionEvent?.DocumentId,
                    delay, attempt, exception.GetType().Name);
                await Task.Delay(delay, timeProvider, cancellationToken);
            }
        }
    }

    private async Task PublishRejectedAsync(
        IChannel quarantineChannel,
        IReadOnlyBasicProperties originalProperties,
        ReadOnlyMemory<byte> body,
        string failureCode,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["fiscal-failure-code"] = failureCode
        };
        var properties = new BasicProperties
        {
            MessageId = originalProperties.MessageId,
            Type = originalProperties.Type,
            ContentType = originalProperties.ContentType,
            ContentEncoding = originalProperties.ContentEncoding,
            Headers = headers,
            Persistent = true
        };

        await quarantineChannel.BasicPublishAsync(
            rabbitOptions.RejectedExchange,
            rabbitOptions.RejectedRoutingKey,
            mandatory: true,
            properties,
            body,
            cancellationToken);
    }

    private MessageValidationResult Validate(
        IReadOnlyBasicProperties properties,
        ReadOnlyMemory<byte> body)
    {
        if (body.Length > consumerOptions.MaximumMessageBytes)
        {
            return new MessageValidationResult(null, "MessageTooLarge");
        }

        if (!string.Equals(properties.Type, FiscalDocumentIngestedJson.EventType, StringComparison.Ordinal))
        {
            return new MessageValidationResult(null, "UnsupportedEventType");
        }

        if (!string.Equals(properties.ContentType, "application/json", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(properties.ContentEncoding, "utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return new MessageValidationResult(null, "UnsupportedContentEncoding");
        }

        FiscalDocumentIngested ingestionEvent;
        try
        {
            ingestionEvent = FiscalDocumentIngestedJson.Deserialize(StrictUtf8.GetString(body.Span));
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            return new MessageValidationResult(null, "InvalidPayload");
        }

        if (ingestionEvent.EventId == Guid.Empty
            || ingestionEvent.DocumentId == Guid.Empty
            || !Enum.IsDefined(ingestionEvent.DocumentType)
            || ingestionEvent.OccurredAt == default
            || ingestionEvent.OccurredAt.Offset != TimeSpan.Zero)
        {
            return new MessageValidationResult(null, "InvalidPayload");
        }

        if (ingestionEvent.EventVersion != 1)
        {
            return new MessageValidationResult(ingestionEvent, "UnsupportedEventVersion");
        }

        if (!Guid.TryParseExact(properties.MessageId, "D", out var messageId)
            || messageId != ingestionEvent.EventId
            || !string.Equals(properties.MessageId, ingestionEvent.EventId.ToString("D"), StringComparison.Ordinal))
        {
            return new MessageValidationResult(ingestionEvent, "MetadataMismatch");
        }

        return new MessageValidationResult(ingestionEvent, null);
    }

    private void LogRejected(
        IReadOnlyBasicProperties properties,
        FiscalDocumentIngested? ingestionEvent,
        string failureCode)
    {
        if (ingestionEvent is null)
        {
            logger.LogError(
                "Invalid fiscal event with AMQP message identifier {MessageId} was quarantined with code {FailureCode}",
                Guid.TryParseExact(properties.MessageId, "D", out var eventId) ? eventId : null,
                failureCode);
            return;
        }

        logger.LogError(
            "Fiscal event {EventId} for document {DocumentId}, type {DocumentType}, version {EventVersion} " +
            "was quarantined with code {FailureCode}",
            ingestionEvent.EventId, ingestionEvent.DocumentId, ingestionEvent.DocumentType,
            ingestionEvent.EventVersion, failureCode);
    }

    private static int IncrementSaturated(int value) => value < int.MaxValue ? value + 1 : value;

    private sealed record MessageValidationResult(
        FiscalDocumentIngested? IngestionEvent,
        string? FailureCode);
}

using System.Net.Sockets;
using System.Text;
using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Documents.Ingest;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace FiscalDocuments.Infrastructure.Messaging;

public enum PublicationStatus
{
    Confirmed,
    Unroutable,
    NegativeAcknowledgement,
    TopologyRejected,
    Unavailable,
    Indeterminate
}

public sealed class RabbitMqEventPublisher : IFiscalDocumentEventPublisher, IAsyncDisposable
{
    private readonly RabbitMqOptions options;
    private readonly ILogger<RabbitMqEventPublisher> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private IConnection? connection;
    private IChannel? channel;
    private bool disposed;
    private bool needsReset;

    public RabbitMqEventPublisher(RabbitMqOptions options, ILogger<RabbitMqEventPublisher> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options.ValidatedCopy();
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    internal RabbitMqEventPublisher(
        RabbitMqOptions options, ILogger<RabbitMqEventPublisher> logger, IConnection connection, IChannel channel)
        : this(options, logger)
    {
        this.connection = connection ?? throw new ArgumentNullException(nameof(connection));
        this.channel = channel ?? throw new ArgumentNullException(nameof(channel));
    }

    public async Task<PublicationStatus> PublishAsync(
        FiscalDocumentIngested ingestionEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ingestionEvent);
        cancellationToken.ThrowIfCancellationRequested();
        if (ingestionEvent.EventId == Guid.Empty || ingestionEvent.DocumentId == Guid.Empty
            || !Enum.IsDefined(ingestionEvent.DocumentType) || ingestionEvent.EventVersion <= 0
            || ingestionEvent.OccurredAt == default || ingestionEvent.OccurredAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The ingestion event is invalid.", nameof(ingestionEvent));
        }

        var body = Encoding.UTF8.GetBytes(FiscalDocumentIngestedJson.Serialize(ingestionEvent));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        try
        {
            await gate.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Publication for event {EventId}, document {DocumentId}, type {EventType}: {Result}, reason {Reason}",
                ingestionEvent.EventId, ingestionEvent.DocumentId, FiscalDocumentIngestedJson.EventType,
                PublicationStatus.Unavailable, "TimeoutWaitingForChannel");
            return PublicationStatus.Unavailable;
        }

        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var publishing = false;
            PublicationStatus result;
            string reason;
            try
            {
                var activeChannel = await GetChannelAsync(timeout.Token);
                var properties = new BasicProperties
                {
                    MessageId = ingestionEvent.EventId.ToString("D"),
                    Type = FiscalDocumentIngestedJson.EventType,
                    ContentType = "application/json",
                    ContentEncoding = "utf-8",
                    Persistent = true
                };
                publishing = true;
                await activeChannel.BasicPublishAsync(
                    options.Exchange, options.RoutingKey, mandatory: true, properties, body, timeout.Token);
                result = PublicationStatus.Confirmed;
                reason = "Confirmed";
            }
            catch (PublishException exception)
            {
                result = exception.IsReturn ? PublicationStatus.Unroutable : PublicationStatus.NegativeAcknowledgement;
                reason = exception.IsReturn ? "Unroutable" : "NegativeAcknowledgement";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await ResetAsync();
                logger.LogWarning("Publication cancelled for event {EventId}, document {DocumentId}, type {EventType}; delivery may be unknown",
                    ingestionEvent.EventId, ingestionEvent.DocumentId, FiscalDocumentIngestedJson.EventType);
                throw;
            }
            catch (OperationInterruptedException exception) when (!publishing
                && exception is not AlreadyClosedException && exception.ShutdownReason?.Initiator == ShutdownInitiator.Peer)
            {
                await ResetAsync();
                cancellationToken.ThrowIfCancellationRequested();
                result = PublicationStatus.TopologyRejected;
                reason = "TopologyRejected";
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                await ResetAsync();
                cancellationToken.ThrowIfCancellationRequested();
                result = publishing ? PublicationStatus.Indeterminate : PublicationStatus.Unavailable;
                reason = "Timeout";
            }
            catch (Exception exception) when (exception is BrokerUnreachableException or ChannelAllocationException
                or IOException or SocketException or OperationInterruptedException)
            {
                await ResetAsync();
                cancellationToken.ThrowIfCancellationRequested();
                result = publishing ? PublicationStatus.Indeterminate : PublicationStatus.Unavailable;
                reason = timeout.IsCancellationRequested ? "Timeout" : "ConnectionFailure";
            }

            if (result == PublicationStatus.Confirmed)
            {
                logger.LogInformation("Publication for event {EventId}, document {DocumentId}, type {EventType}: {Result}",
                    ingestionEvent.EventId, ingestionEvent.DocumentId, FiscalDocumentIngestedJson.EventType, result);
            }
            else
            {
                logger.LogWarning("Publication for event {EventId}, document {DocumentId}, type {EventType}: {Result}, reason {Reason}",
                    ingestionEvent.EventId, ingestionEvent.DocumentId, FiscalDocumentIngestedJson.EventType, result, reason);
            }
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    async Task<EventPublicationOutcome> IFiscalDocumentEventPublisher.PublishAsync(
        FiscalDocumentIngested ingestionEvent,
        CancellationToken cancellationToken)
    {
        var status = await PublishAsync(ingestionEvent, cancellationToken);
        return status switch
        {
            PublicationStatus.Confirmed => EventPublicationOutcome.Confirmed,
            PublicationStatus.Unavailable => EventPublicationOutcome.Unavailable,
            PublicationStatus.Unroutable => EventPublicationOutcome.Unroutable,
            PublicationStatus.NegativeAcknowledgement => EventPublicationOutcome.NegativeAcknowledgement,
            PublicationStatus.TopologyRejected => EventPublicationOutcome.TopologyRejected,
            PublicationStatus.Indeterminate => EventPublicationOutcome.Indeterminate,
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (!needsReset && channel is { IsOpen: true } && connection is { IsOpen: true })
        {
            return channel;
        }

        if (!await ResetAsync())
        {
            throw new InvalidOperationException("RabbitMQ resource cleanup failed.");
        }
        var factory = new ConnectionFactory
        {
            HostName = options.Host,
            Port = options.Port,
            VirtualHost = options.VirtualHost,
            UserName = options.UserName,
            Password = options.Password,
            RequestedConnectionTimeout = options.Timeout,
            ContinuationTimeout = options.Timeout,
            AutomaticRecoveryEnabled = false,
            TopologyRecoveryEnabled = false,
            ClientProvidedName = "fiscal-documents-publisher"
        };
        connection = await factory.CreateConnectionAsync(cancellationToken);
        channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);
        await channel.ExchangeDeclareAsync(options.Exchange, ExchangeType.Direct, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);
        await channel.QueueDeclareAsync(options.Queue, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: cancellationToken);
        await channel.QueueBindAsync(options.Queue, options.Exchange, options.RoutingKey, cancellationToken: cancellationToken);
        return channel;
    }

    private async Task<bool> ResetAsync()
    {
        needsReset = true;
        var succeeded = true;
        try
        {
            if (channel is not null)
            {
                await channel.DisposeAsync();
                channel = null;
            }
        }
        catch (Exception exception) when (IsCleanupFailure(exception))
        {
            succeeded = false;
            logger.LogWarning("RabbitMQ channel cleanup failed; resource release could not be confirmed");
        }
        finally
        {
            try
            {
                if (connection is not null)
                {
                    await connection.DisposeAsync();
                    connection = null;
                }
            }
            catch (Exception exception) when (IsCleanupFailure(exception))
            {
                succeeded = false;
                logger.LogWarning("RabbitMQ connection cleanup failed; resource release could not be confirmed");
            }
        }

        needsReset = !succeeded;
        return succeeded;
    }

    private static bool IsCleanupFailure(Exception exception) =>
        exception is IOException or SocketException or TimeoutException or OperationCanceledException
            or OperationInterruptedException or ObjectDisposedException;

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (!disposed || channel is not null || connection is not null)
            {
                disposed = true;
                if (!await ResetAsync())
                {
                    throw new InvalidOperationException("RabbitMQ resource cleanup failed.");
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }
}

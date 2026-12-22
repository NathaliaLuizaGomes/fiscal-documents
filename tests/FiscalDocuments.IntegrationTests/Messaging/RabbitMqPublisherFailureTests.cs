using System.Reflection;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Infrastructure.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace FiscalDocuments.IntegrationTests.Messaging;

[TestFixture]
[Category("Messaging")]
public sealed class RabbitMqPublisherFailureTests
{
    [TestCase(false, PublicationStatus.NegativeAcknowledgement)]
    [TestCase(true, PublicationStatus.Unroutable)]
    public async Task Publish_SimulatedBrokerRejectionIsNeverConfirmed(bool isReturn, PublicationStatus expected)
    {
        var (publisher, _, channel) = CreatePublisher();
        await using (publisher)
        {
            channel.Publish = _ => Task.FromException(new PublishException(1, isReturn));

            var result = await publisher.PublishAsync(Event(), CancellationToken.None);

            Assert.That(result, Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task Publish_SimulatedConnectionLossAfterSendIsIndeterminate()
    {
        var (publisher, connection, channel) = CreatePublisher();
        await using (publisher)
        {
            channel.Publish = _ => Task.FromException(new IOException("Synthetic connection loss"));

            var result = await publisher.PublishAsync(Event(), CancellationToken.None);

            Assert.That(result, Is.EqualTo(PublicationStatus.Indeterminate));
            Assert.That(channel.Disposals, Is.EqualTo(1));
            Assert.That(connection.Disposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Publish_CleanupFailureDoesNotMaskIndeterminateResult()
    {
        var logger = new RecordingLogger();
        var (publisher, connection, channel) = CreatePublisher(logger: logger);
        await using (publisher)
        {
            channel.Publish = _ => Task.FromException(new IOException("Synthetic connection loss"));
            channel.DisposeCallback = () => ValueTask.FromException(new IOException("Synthetic sensitive cleanup failure"));

            var result = await publisher.PublishAsync(Event(), CancellationToken.None);

            Assert.That(result, Is.EqualTo(PublicationStatus.Indeterminate));
            Assert.That(channel.Disposals, Is.EqualTo(1));
            Assert.That(connection.Disposals, Is.EqualTo(1));
            Assert.That(logger.Messages.Any(x => x.Contains("channel cleanup failed", StringComparison.Ordinal)), Is.True);
            Assert.That(logger.Messages.All(x => !x.Contains("Synthetic sensitive", StringComparison.Ordinal)), Is.True);
            var exception = Assert.ThrowsAsync<InvalidOperationException>(
                async () => await publisher.PublishAsync(Event(), CancellationToken.None));
            Assert.That(exception!.Message, Does.Not.Contain("Synthetic sensitive"));
            Assert.That(channel.Publications, Is.EqualTo(1));
            channel.DisposeCallback = () => ValueTask.CompletedTask;
            await publisher.DisposeAsync();
            Assert.That(channel.Disposals, Is.EqualTo(3));
            Assert.That(connection.Disposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Dispose_SimulatedConnectionCleanupFailureIsReportedWithoutSensitiveDetails()
    {
        var logger = new RecordingLogger();
        var (publisher, connection, channel) = CreatePublisher(logger: logger);
        connection.DisposeCallback = () => ValueTask.FromException(new IOException("Synthetic sensitive cleanup failure"));

        var exception = Assert.ThrowsAsync<InvalidOperationException>(async () => await publisher.DisposeAsync());

        Assert.That(exception!.Message, Does.Not.Contain("Synthetic sensitive"));
        Assert.That(channel.Disposals, Is.EqualTo(1));
        Assert.That(connection.Disposals, Is.EqualTo(1));
        Assert.That(logger.Messages.Any(x => x.Contains("connection cleanup failed", StringComparison.Ordinal)), Is.True);
        Assert.That(logger.Messages.All(x => !x.Contains("Synthetic sensitive", StringComparison.Ordinal)), Is.True);
        connection.DisposeCallback = () => ValueTask.CompletedTask;
        await publisher.DisposeAsync();
        Assert.That(connection.Disposals, Is.EqualTo(2));
    }

    [Test]
    public async Task Publish_SimulatedTimeoutAfterSendIsIndeterminate()
    {
        var (publisher, connection, channel) = CreatePublisher(TimeSpan.FromMilliseconds(200));
        await using (publisher)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.Publish = async token =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            };

            var publication = publisher.PublishAsync(Event(), CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var result = await publication.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(result, Is.EqualTo(PublicationStatus.Indeterminate));
            Assert.That(channel.Disposals, Is.EqualTo(1));
            Assert.That(connection.Disposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Publish_SimulatedCancellationAfterSendPropagatesAndDisposesResources()
    {
        var (publisher, connection, channel) = CreatePublisher();
        await using (publisher)
        using (var cancellation = new CancellationTokenSource())
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.Publish = async token =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            };

            var publication = publisher.PublishAsync(Event(), cancellation.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();

            Assert.That(async () => await publication.WaitAsync(TimeSpan.FromSeconds(10)),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(channel.Disposals, Is.EqualTo(1));
            Assert.That(connection.Disposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Publish_CleanupFailureDoesNotMaskCancellation()
    {
        var (publisher, connection, channel) = CreatePublisher();
        await using (publisher)
        using (var cancellation = new CancellationTokenSource())
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.DisposeCallback = () => ValueTask.FromException(new IOException("Synthetic cleanup failure"));
            channel.Publish = async token =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            };

            var publication = publisher.PublishAsync(Event(), cancellation.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();

            Assert.That(async () => await publication.WaitAsync(TimeSpan.FromSeconds(10)),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(channel.Disposals, Is.EqualTo(1));
            Assert.That(connection.Disposals, Is.EqualTo(1));
            channel.DisposeCallback = () => ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task Publish_CancelWhileWaitingAndDisposeDuringPublicationAreSerialized()
    {
        var (publisher, connection, channel) = CreatePublisher();
        await using (publisher)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.Publish = async token =>
            {
                started.TrySetResult();
                await complete.Task.WaitAsync(token);
            };

            var publication = publisher.PublishAsync(Event(), CancellationToken.None);
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using var cancellation = new CancellationTokenSource();
                var waiting = publisher.PublishAsync(Event(), cancellation.Token);
                cancellation.Cancel();
                Assert.That(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(10)),
                    Throws.InstanceOf<OperationCanceledException>());

                var disposal = publisher.DisposeAsync().AsTask();
                Assert.That(disposal.IsCompleted, Is.False);
                complete.TrySetResult();
                Assert.That(await publication.WaitAsync(TimeSpan.FromSeconds(10)), Is.EqualTo(PublicationStatus.Confirmed));
                await disposal.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.That(channel.Publications, Is.EqualTo(1));
                Assert.That(channel.Disposals, Is.EqualTo(1));
                Assert.That(connection.Disposals, Is.EqualTo(1));
                Assert.ThrowsAsync<ObjectDisposedException>(
                    async () => await publisher.PublishAsync(Event(), CancellationToken.None));
            }
            finally
            {
                complete.TrySetResult();
            }
        }
    }

    private static (RabbitMqEventPublisher Publisher, ConnectionProxy Connection, ChannelProxy Channel)
        CreatePublisher(TimeSpan? timeout = null, ILogger<RabbitMqEventPublisher>? logger = null)
    {
        var connection = DispatchProxy.Create<IConnection, ConnectionProxy>();
        var channel = DispatchProxy.Create<IChannel, ChannelProxy>();
        var options = new RabbitMqOptions
        {
            VirtualHost = "synthetic",
            UserName = "synthetic",
            Password = "synthetic-secret",
            Timeout = timeout ?? TimeSpan.FromSeconds(10)
        };
        var publisher = new RabbitMqEventPublisher(
            options, logger ?? NullLogger<RabbitMqEventPublisher>.Instance, connection, channel);
        return (publisher, (ConnectionProxy)connection, (ChannelProxy)channel);
    }

    private static FiscalDocumentIngested Event() =>
        new(Guid.NewGuid(), Guid.NewGuid(), FiscalDocumentType.NFe,
            new DateTimeOffset(2025, 1, 2, 10, 30, 0, TimeSpan.Zero), 1);

    public class ConnectionProxy : DispatchProxy
    {
        public Func<ValueTask> DisposeCallback { get; set; } = () => ValueTask.CompletedTask;
        public int Disposals { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_IsOpen" => true,
            nameof(IAsyncDisposable.DisposeAsync) => DisposeConnection(),
            _ => throw new NotSupportedException($"Unexpected connection method: {method?.Name}")
        };

        private ValueTask DisposeConnection()
        {
            Disposals++;
            return DisposeCallback();
        }
    }

    public class ChannelProxy : DispatchProxy
    {
        public Func<CancellationToken, Task> Publish { get; set; } = _ => Task.CompletedTask;
        public Func<ValueTask> DisposeCallback { get; set; } = () => ValueTask.CompletedTask;
        public int Publications { get; private set; }
        public int Disposals { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_IsOpen" => true,
            nameof(IChannel.BasicPublishAsync) => PublishMessage((CancellationToken)args![^1]!),
            nameof(IAsyncDisposable.DisposeAsync) => DisposeChannel(),
            _ => throw new NotSupportedException($"Unexpected channel method: {method?.Name}")
        };

        private ValueTask PublishMessage(CancellationToken token)
        {
            Publications++;
            return new ValueTask(Publish(token));
        }

        private ValueTask DisposeChannel()
        {
            Disposals++;
            return DisposeCallback();
        }
    }

    private sealed class RecordingLogger : ILogger<RabbitMqEventPublisher>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}

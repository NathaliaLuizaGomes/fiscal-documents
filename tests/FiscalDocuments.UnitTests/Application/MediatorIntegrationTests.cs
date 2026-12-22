using FiscalDocuments.Application;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Security;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Application.Behaviors;
using FiscalDocuments.Application.Common.Errors;
using FiscalDocuments.Application.Common.Pagination;
using FiscalDocuments.Application.Documents;
using FiscalDocuments.Application.Documents.Delete;
using FiscalDocuments.Application.Documents.GetById;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Application.Documents.List;
using FiscalDocuments.Application.Documents.ProcessIngestedEvent;
using FiscalDocuments.Application.Documents.Update;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FiscalDocuments.UnitTests.Application;

[TestFixture]
public sealed class MediatorIntegrationTests
{
    [Test]
    public async Task Sender_ResolvesHandlersAndExecutesAllOperationsThroughPipeline()
    {
        var document = TestData.Document();
        var ingestion = new IngestionStoreStub();
        var processor = new XmlProcessorStub();
        var read = new ReadStoreStub { Details = FiscalDocumentDetails.FromDomain(document, "v1") };
        var administrative = new AdministrativeStoreStub { Stored = new(document, "v1") };
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IFiscalDocumentIngestionStore>(ingestion);
        services.AddSingleton<IFiscalDocumentEventProcessingStore>(new EventProcessingStoreStub());
        services.AddSingleton<IFiscalDocumentXmlProcessor>(processor);
        services.AddSingleton<IFiscalDocumentReadStore>(read);
        services.AddSingleton<IFiscalDocumentAdministrativeStore>(administrative);
        services.AddSingleton<ICurrentActor>(new TestActor("actor-1"));
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(TestData.Now));
        services.AddLogging(builder => builder.AddProvider(logs));
        services.AddApplication();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();

        Assert.That(scope.ServiceProvider.GetRequiredService<IRequestHandler<IngestFiscalDocumentCommand, ApplicationResult<IngestFiscalDocumentResult>>>(), Is.InstanceOf<IngestFiscalDocumentCommandHandler>());
        Assert.That(scope.ServiceProvider.GetRequiredService<IRequestHandler<ProcessFiscalDocumentIngestedCommand, FiscalDocumentEventProcessingResult>>(), Is.InstanceOf<ProcessFiscalDocumentIngestedCommandHandler>());
        Assert.That(scope.ServiceProvider.GetRequiredService<IRequestHandler<UpdateFiscalDocumentCommand, ApplicationResult<UpdateFiscalDocumentResult>>>(), Is.InstanceOf<UpdateFiscalDocumentCommandHandler>());
        Assert.That(scope.ServiceProvider.GetRequiredService<IRequestHandler<DeleteFiscalDocumentCommand, ApplicationResult<DeleteFiscalDocumentResult>>>(), Is.InstanceOf<DeleteFiscalDocumentCommandHandler>());
        Assert.That(scope.ServiceProvider.GetRequiredService<IRequestHandler<GetFiscalDocumentByIdQuery, ApplicationResult<FiscalDocumentDetails>>>(), Is.InstanceOf<GetFiscalDocumentByIdQueryHandler>());
        Assert.That(scope.ServiceProvider.GetRequiredService<IRequestHandler<ListFiscalDocumentsQuery, ApplicationResult<PagedResult<FiscalDocumentListItem>>>>(), Is.InstanceOf<ListFiscalDocumentsQueryHandler>());

        using var cts = new CancellationTokenSource();
        var ingested = await sender.Send(new IngestFiscalDocumentCommand(new byte[] { 1, 2, 3 }), cts.Token);
        var found = await sender.Send(new GetFiscalDocumentByIdQuery(document.Id), cts.Token);
        var listed = await sender.Send(new ListFiscalDocumentsQuery(), cts.Token);
        var updated = await sender.Send(TestData.Request(document.Id), cts.Token);
        var deleted = await sender.Send(new DeleteFiscalDocumentCommand(document.Id, "v1"), cts.Token);
        var invalid = await sender.Send(new GetFiscalDocumentByIdQuery(Guid.Empty), cts.Token);

        Assert.That(ingested.Value.Status, Is.EqualTo(IngestStatus.Created));
        Assert.That(found.Value, Is.SameAs(read.Details));
        Assert.That(listed.Value.Items, Is.Empty);
        Assert.That(updated.Value.Changed, Is.True);
        Assert.That(deleted.Value.DocumentId, Is.EqualTo(document.Id));
        Assert.That(invalid.Error, Is.EqualTo(ApplicationError.InvalidInput));
        Assert.That(ingestion.LastToken, Is.EqualTo(cts.Token));
        Assert.That(processor.LastToken, Is.EqualTo(cts.Token));
        Assert.That(read.LastToken, Is.EqualTo(cts.Token));
        Assert.That(administrative.LastToken, Is.EqualTo(cts.Token));
        var behaviorLogs = logs.Entries.Where(entry => entry.Category.Contains("ObservabilityBehavior", StringComparison.Ordinal)).ToArray();
        Assert.That(behaviorLogs, Has.Length.EqualTo(12));
        Assert.That(behaviorLogs.Count(entry => entry.Message.Contains("ExpectedFailure", StringComparison.Ordinal)), Is.EqualTo(1));

        cts.Cancel();
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await sender.Send(new ListFiscalDocumentsQuery(), cts.Token));
        Assert.That(logs.Entries.Any(entry => entry.Category.Contains("ObservabilityBehavior", StringComparison.Ordinal)
            && entry.Message.Contains("Cancelled", StringComparison.Ordinal)), Is.True);
    }

    [TestCase(true, "Success")]
    [TestCase(false, "ExpectedFailure")]
    public async Task Behavior_ReturnsSameResultAndInvokesNextOnce(bool success, string outcome)
    {
        var logs = new CapturingLoggerProvider();
        var behavior = new ObservabilityBehavior<SensitiveRequest, ApplicationResult<string>>(
            logs.CreateTypedLogger<ObservabilityBehavior<SensitiveRequest, ApplicationResult<string>>>());
        var expected = success
            ? ApplicationResult<string>.Success("sensitive-response")
            : ApplicationResult<string>.Failure(ApplicationError.InvalidInput);
        var calls = 0;
        using var cts = new CancellationTokenSource();
        var actual = await behavior.Handle(new SensitiveRequest("sensitive-request"), token =>
        {
            calls++;
            Assert.That(token, Is.EqualTo(cts.Token));
            return Task.FromResult(expected);
        }, cts.Token);

        Assert.That(actual, Is.SameAs(expected));
        Assert.That(calls, Is.EqualTo(1));
        AssertSafeLogs(logs, outcome);
    }

    [TestCase(false, "UnexpectedFailure")]
    [TestCase(true, "Cancelled")]
    public void Behavior_RethrowsExceptionsWithoutLoggingTheirDetails(bool cancelled, string outcome)
    {
        var logs = new CapturingLoggerProvider();
        var behavior = new ObservabilityBehavior<SensitiveRequest, ApplicationResult<string>>(
            logs.CreateTypedLogger<ObservabilityBehavior<SensitiveRequest, ApplicationResult<string>>>());
        Exception expected = cancelled
            ? new OperationCanceledException("sensitive-exception")
            : new InvalidOperationException("sensitive-exception");
        var calls = 0;
        var actual = Assert.ThrowsAsync(cancelled ? typeof(OperationCanceledException) : typeof(InvalidOperationException),
            async () => await behavior.Handle(new SensitiveRequest("sensitive-request"), _ =>
            {
                calls++;
                return Task.FromException<ApplicationResult<string>>(expected);
            }, CancellationToken.None));

        Assert.That(actual, Is.SameAs(expected));
        Assert.That(calls, Is.EqualTo(1));
        AssertSafeLogs(logs, outcome);
        Assert.That(logs.Entries[1].Level, Is.EqualTo(cancelled ? LogLevel.Information : LogLevel.Error));
    }

    [Test]
    public void Requests_ToString_DoesNotRevealPayloadOrIdentifiers()
    {
        var id = Guid.NewGuid();
        const string secret = "sensitive-value";
        object[] requests =
        [
            new IngestFiscalDocumentCommand(new byte[] { 1, 2, 3 }),
            new GetFiscalDocumentByIdQuery(id),
            new ListFiscalDocumentsQuery(TaxId: secret),
            new UpdateFiscalDocumentCommand(id, secret, secret, TestData.Issued, secret, null, null, secret, secret),
            new DeleteFiscalDocumentCommand(id, secret)
        ];

        foreach (var request in requests)
        {
            Assert.That(request.ToString(), Is.EqualTo(request.GetType().Name));
            Assert.That(request.ToString(), Does.Not.Contain(secret).And.Not.Contain(id.ToString()));
        }
    }

    private static void AssertSafeLogs(CapturingLoggerProvider logs, string outcome)
    {
        Assert.That(logs.Entries, Has.Count.EqualTo(2));
        Assert.That(logs.Entries[0].Message, Does.Contain(nameof(SensitiveRequest)).And.Contain("started"));
        Assert.That(logs.Entries[1].Message, Does.Contain(nameof(SensitiveRequest)).And.Contain(outcome));
        Assert.That(logs.Entries[1].Properties.Any(pair => pair.Key == "ElapsedMilliseconds"
            && pair.Value is double elapsed && elapsed >= 0), Is.True);
        foreach (var entry in logs.Entries)
        {
            Assert.That(entry.Exception, Is.Null);
            Assert.That(entry.Message, Does.Not.Contain("sensitive"));
            Assert.That(entry.Properties.Any(pair => pair.Value?.ToString()?.Contains("sensitive", StringComparison.Ordinal) == true), Is.False);
        }
    }

    private sealed record SensitiveRequest(string Value);
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public List<CapturedLog> Entries { get; } = [];

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

    public ILogger<T> CreateTypedLogger<T>() => new TypedLogger<T>(CreateLogger(typeof(T).FullName!));

    public void Dispose() { }

    private sealed class CapturingLogger(string category, List<CapturedLog> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> structured
                ? structured.ToArray()
                : [];
            entries.Add(new CapturedLog(category, logLevel, formatter(state, exception), exception, properties));
        }
    }

    private sealed class TypedLogger<T>(ILogger inner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }
}

internal sealed record CapturedLog(
    string Category, LogLevel Level, string Message, Exception? Exception,
    IReadOnlyList<KeyValuePair<string, object?>> Properties);

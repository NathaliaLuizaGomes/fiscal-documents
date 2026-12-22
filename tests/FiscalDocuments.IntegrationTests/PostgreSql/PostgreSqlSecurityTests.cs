using System.Collections.Concurrent;
using System.Text;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task Logging_RealPersistenceFailureDoesNotExposeSyntheticMarkersOrCredentials()
    {
        const string taxMarker = "synthetic-sensitive-tax-marker";
        const string reasonMarker = "synthetic-sensitive-reason-marker";
        const string xmlMarker = "synthetic-sensitive-xml-marker";
        var buffer = new CapturedLogs();
        using var loggerFactory = LoggerFactory.Create(builder =>
            builder.SetMinimumLevel(LogLevel.Information).AddProvider(buffer));
        var connection = new NpgsqlConnectionStringBuilder(container.GetConnectionString());
        var sourceBuilder = new NpgsqlDataSourceBuilder(connection.ConnectionString);
        sourceBuilder.UseLoggerFactory(loggerFactory);
        await using var source = sourceBuilder.Build();
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(source)
            .UseLoggerFactory(loggerFactory)
            .Options;
        await using var context = new FiscalDocumentsDbContext(options);
        var settings = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();
        var document = Document(1, 1, issuer: taxMarker);
        await Create(context, document, Encoding.UTF8.GetBytes(xmlMarker));
        var store = new FiscalDocumentAdministrativeStore(context);
        var loaded = (await store.GetForChangeAsync(document.Id, CancellationToken.None))!;
        loaded.Document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create(taxMarker + "-changed", Created), Created.AddTicks(1));
        var audit = Audit(document.Id, Created.AddTicks(1)) with { Reason = reasonMarker + new string('x', 501) };

        var failure = Assert.ThrowsAsync<DbUpdateException>(async () =>
            await store.UpdateAsync(loaded.Document, loaded.Version, audit, CancellationToken.None));
        AssertPostgresFailure(failure, PostgresErrorCodes.StringDataRightTruncation);

        var captured = string.Join('\n', buffer.Messages);
        Assert.That(settings?.IsSensitiveDataLoggingEnabled ?? false, Is.False);
        Assert.That(connection.IncludeErrorDetail, Is.False);
        Assert.That(connection.LogParameters, Is.False);
        Assert.That(buffer.Messages, Is.Not.Empty);
        Assert.That(buffer.EventIds, Does.Contain(CoreEventId.SaveChangesFailed.Id));
        Assert.That(captured.Contains(taxMarker, StringComparison.Ordinal), Is.False);
        Assert.That(captured.Contains(reasonMarker, StringComparison.Ordinal), Is.False);
        Assert.That(captured.Contains(xmlMarker, StringComparison.Ordinal), Is.False);
        Assert.That(captured.Contains(Convert.ToHexString(Encoding.UTF8.GetBytes(xmlMarker)),
            StringComparison.OrdinalIgnoreCase), Is.False);
        Assert.That(captured.Contains(connection.Password!, StringComparison.Ordinal), Is.False);
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ConcurrentQueue<int> EventIds { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturedLogger(Messages, EventIds);
        public void Dispose() { }
    }

    private sealed class CapturedLogger(ConcurrentQueue<string> messages, ConcurrentQueue<int> eventIds) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            eventIds.Enqueue(eventId.Id);
            messages.Enqueue(formatter(state, exception) + exception);
        }
    }
}

using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Documents.Ingest;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

[TestFixture]
[Category("PostgreSql")]
[NonParallelizable]
public sealed partial class PostgreSqlIntegrationTests
{
    private static readonly DateTimeOffset Created = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private PostgreSqlContainer container = null!;

    [OneTimeSetUp]
    public async Task StartDatabase()
    {
        container = new PostgreSqlBuilder("postgres:17.12-bookworm")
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
            .WithLabel("fiscaldocuments.phase3c", "true")
            .Build();
        try
        {
            await container.StartAsync();
            await using var context = CreateContext();
            await context.Database.MigrateAsync();
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    [OneTimeTearDown]
    public async Task StopDatabase()
    {
        if (container is not null)
        {
            await container.DisposeAsync();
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

    private FiscalDocumentsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(container.GetConnectionString())
            .Options;
        return new FiscalDocumentsDbContext(options);
    }

    private static FiscalDocument Document(
        int identity,
        int hash,
        FiscalDocumentType type = FiscalDocumentType.NFe,
        DateTimeOffset? issuedAt = null,
        decimal? amount = null,
        string? recipient = null,
        string? state = null,
        string? description = null,
        string? issuer = null)
    {
        var fiscalIdentity = type == FiscalDocumentType.NFSe
            ? FiscalIdentity.CreateNfse("synthetic|scope", $"synthetic:{identity}")
            : FiscalIdentity.Create(type, identity.ToString("D44"));
        return FiscalDocument.Create(
            fiscalIdentity,
            ContentHash.Create(hash.ToString("x64")),
            FiscalDocumentAdministrativeData.Create(
                issuer ?? $"synthetic-issuer-{identity}", issuedAt ?? Created.AddTicks(7),
                recipient, state, amount, description),
            Created);
    }

    private static FiscalDocumentIngested Event(FiscalDocument document) =>
        new(Guid.NewGuid(), document.Id, document.Type, document.CreatedAt, 1);

    private static Task<IngestionWriteResult> Create(
        FiscalDocumentsDbContext context, FiscalDocument document, byte[]? content = null,
        FiscalDocumentIngested? ingestionEvent = null) =>
        new FiscalDocumentIngestionStore(context).CreateAsync(
            document, content ?? [0x3c, 0x78, 0x2f, 0x3e], ingestionEvent ?? Event(document),
            CancellationToken.None);

    private static void AssertPostgresFailure(DbUpdateException? exception, string sqlState, string? constraint = null)
    {
        Assert.That(exception?.InnerException, Is.TypeOf<PostgresException>());
        var postgres = (PostgresException)exception!.InnerException!;
        Assert.That(postgres.SqlState, Is.EqualTo(sqlState));
        if (constraint is not null)
        {
            Assert.That(postgres.ConstraintName, Is.EqualTo(constraint));
        }
    }
}

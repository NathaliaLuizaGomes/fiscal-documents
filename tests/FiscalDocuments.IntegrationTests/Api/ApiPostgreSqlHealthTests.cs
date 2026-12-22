using FiscalDocuments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FiscalDocuments.IntegrationTests.Api;

[TestFixture]
[Category("PostgreSql")]
[NonParallelizable]
public sealed class ApiPostgreSqlHealthTests
{
    private PostgreSqlContainer readyContainer = null!;
    private PostgreSqlContainer unmigratedContainer = null!;

    [OneTimeSetUp]
    public async Task StartDatabases()
    {
        readyContainer = CreateContainer("fiscal_api_ready");
        unmigratedContainer = CreateContainer("fiscal_api_unmigrated");
        try
        {
            await readyContainer.StartAsync();
            await unmigratedContainer.StartAsync();
            var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
                .UseNpgsql(readyContainer.GetConnectionString())
                .Options;
            await using var context = new FiscalDocumentsDbContext(options);
            await context.Database.MigrateAsync();
        }
        catch
        {
            await readyContainer.DisposeAsync();
            await unmigratedContainer.DisposeAsync();
            throw;
        }
    }

    [OneTimeTearDown]
    public async Task StopDatabases()
    {
        if (readyContainer is not null)
        {
            await readyContainer.DisposeAsync();
        }

        if (unmigratedContainer is not null)
        {
            await unmigratedContainer.DisposeAsync();
        }
    }

    [Test]
    public async Task ReadyHealthCheck_ReturnsHealthyForMigratedPostgreSql()
    {
        using var factory = new FiscalDocumentsApiFactory(readyContainer.GetConnectionString());
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.OK));
        Assert.That(body, Does.Contain("Healthy"));
        Assert.That(body, Does.Not.Contain("fiscal_documents"));
    }

    [Test]
    public async Task ReadyHealthCheck_ReturnsUnhealthyWhenDatabaseConnectsWithoutSchema()
    {
        var connectionString = unmigratedContainer.GetConnectionString();
        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
        }

        using var factory = new FiscalDocumentsApiFactory(connectionString);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(System.Net.HttpStatusCode.ServiceUnavailable));
        Assert.That(body, Does.Contain("Unhealthy"));
        Assert.That(body, Does.Not.Contain("42P01"));
        Assert.That(body, Does.Not.Contain("__EFMigrationsHistory"));
    }

    private static PostgreSqlContainer CreateContainer(string database) =>
        new PostgreSqlBuilder("postgres:17.12-bookworm")
            .WithDatabase(database)
            .WithUsername("fiscal_api_test")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .WithCreateParameterModifier(parameters =>
            {
                var bindings = parameters.HostConfig?.PortBindings
                    ?? throw new InvalidOperationException("The PostgreSQL port binding is missing.");
                foreach (var binding in bindings.Values.SelectMany(value => value))
                {
                    binding.HostIP = "127.0.0.1";
                }
            })
            .WithLabel("fiscaldocuments.phase6a", "true")
            .Build();
}

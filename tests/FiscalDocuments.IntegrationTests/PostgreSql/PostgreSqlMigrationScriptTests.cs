using System.Diagnostics;
using FiscalDocuments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task MigrationScript_AppliesPendingMigrationsAndCanBeRerunOnAnIsolatedDatabase()
    {
        const string databaseName = "migration_script_test";
        await using (var adminConnection = new NpgsqlConnection(container.GetConnectionString()))
        {
            await adminConnection.OpenAsync();
            await using var createDatabase = new NpgsqlCommand(
                $"CREATE DATABASE {new NpgsqlCommandBuilder().QuoteIdentifier(databaseName)}", adminConnection);
            await createDatabase.ExecuteNonQueryAsync();
        }

        var connection = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Database = databaseName
        };
        var repositoryRoot = FindRepositoryRoot();
        var password = connection.Password
            ?? throw new InvalidOperationException("The disposable PostgreSQL password is unavailable.");

        var firstRun = await RunMigrationScriptAsync(repositoryRoot, connection);
        AssertMigrationScriptSucceeded(firstRun, password);

        await using (var context = CreateContext(connection.ConnectionString))
        {
            var appliedMigrations = await context.Database.GetAppliedMigrationsAsync();
            var availableMigrations = context.Database.GetMigrations();
            Assert.That(appliedMigrations, Is.EquivalentTo(availableMigrations));
        }

        var secondRun = await RunMigrationScriptAsync(repositoryRoot, connection);
        AssertMigrationScriptSucceeded(secondRun, password);

        await using var verify = CreateContext(connection.ConnectionString);
        Assert.That(await verify.Database.GetAppliedMigrationsAsync(),
            Is.EquivalentTo(verify.Database.GetMigrations()));
    }

    private static async Task<(int ExitCode, string Output)> RunMigrationScriptAsync(
        string repositoryRoot,
        NpgsqlConnectionStringBuilder connection)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = "powershell.exe";
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(Path.Combine("scripts", "migrate.ps1"));
        }
        else
        {
            startInfo.FileName = "bash";
            startInfo.ArgumentList.Add(Path.Combine("scripts", "migrate.sh"));
        }

        startInfo.Environment["POSTGRES_DB"] = connection.Database;
        startInfo.Environment["POSTGRES_USER"] = connection.Username;
        startInfo.Environment["POSTGRES_PASSWORD"] = connection.Password;
        startInfo.Environment["POSTGRES_PORT"] = connection.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        startInfo.Environment["RABBITMQ_USER"] = "synthetic";
        startInfo.Environment["RABBITMQ_PASSWORD"] = Guid.NewGuid().ToString("N");
        startInfo.Environment["RABBITMQ_VHOST"] = "synthetic";
        startInfo.Environment["RABBITMQ_AMQP_PORT"] = "5672";
        startInfo.Environment["RABBITMQ_MANAGEMENT_PORT"] = "15672";
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment.Remove("ConnectionStrings__FiscalDocuments");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("The migration script process could not be started.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException exception)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync();
            var output = $"{await standardOutput}{await standardError}"
                .Replace(connection.Password ?? string.Empty, "[REDACTED]", StringComparison.Ordinal);
            throw new TimeoutException($"The migration script exceeded its execution limit. {output}", exception);
        }

        return (process.ExitCode, $"{await standardOutput}{await standardError}");
    }

    private FiscalDocumentsDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>()
            .UseNpgsql(connectionString)
            .Options;
        return new FiscalDocumentsDbContext(options);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "FiscalDocuments.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("The repository root could not be located.");
    }

    private static void AssertMigrationScriptSucceeded((int ExitCode, string Output) result, string password)
    {
        Assert.That(result.ExitCode, Is.Zero, "The migration script should complete successfully.");
        Assert.That(result.Output.Contains(password, StringComparison.Ordinal), Is.False,
            "The migration script must not write the database password to output.");
    }
}

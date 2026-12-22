using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Npgsql;

namespace FiscalDocuments.Infrastructure.Persistence;

public sealed class FiscalDocumentsDesignTimeFactory : IDesignTimeDbContextFactory<FiscalDocumentsDbContext>
{
    private const string ConnectionStringEnvironmentVariable = "ConnectionStrings__FiscalDocuments";
    private static readonly string[] ComposePostgresVariables =
    [
        "POSTGRES_DB",
        "POSTGRES_USER",
        "POSTGRES_PASSWORD",
        "POSTGRES_PORT"
    ];

    public FiscalDocumentsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>();
        var connectionString = ResolveConnectionString();
        if (connectionString is null)
        {
            options.UseNpgsql();
        }
        else
        {
            options.UseNpgsql(DependencyInjection.ValidateConnectionString(connectionString));
        }

        return new FiscalDocumentsDbContext(options.Options);
    }

    private static string? ResolveConnectionString()
    {
        var configuredConnectionString = Environment.GetEnvironmentVariable(ConnectionStringEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configuredConnectionString))
        {
            return DependencyInjection.ValidateConnectionString(configuredConnectionString);
        }

        var values = ComposePostgresVariables.ToDictionary(
            name => name,
            name => Environment.GetEnvironmentVariable(name),
            StringComparer.Ordinal);
        if (values.Values.All(string.IsNullOrWhiteSpace))
        {
            return null;
        }

        var missingVariables = values
            .Where(pair => string.IsNullOrWhiteSpace(pair.Value))
            .Select(pair => pair.Key)
            .ToArray();
        if (missingVariables.Length > 0)
        {
            throw new InvalidOperationException(
                $"Design-time PostgreSQL configuration is incomplete. Set {ConnectionStringEnvironmentVariable} " +
                $"or provide: {string.Join(", ", missingVariables)}.");
        }

        if (!int.TryParse(values["POSTGRES_PORT"], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            throw new InvalidOperationException("POSTGRES_PORT must be an integer between 1 and 65535.");
        }

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Database = values["POSTGRES_DB"]!,
            Username = values["POSTGRES_USER"]!,
            Password = values["POSTGRES_PASSWORD"]!
        };
        return DependencyInjection.ValidateConnectionString(builder.ConnectionString);
    }
}

using FiscalDocuments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace FiscalDocuments.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        var safeConnectionString = ValidateConnectionString(connectionString);
        services.AddDbContext<FiscalDocumentsDbContext>(options => options.UseNpgsql(safeConnectionString));
        return services;
    }

    internal static string ValidateConnectionString(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            throw new ArgumentException("The database connection string is invalid.", nameof(connectionString));
        }

        if (builder.IncludeErrorDetail || builder.LogParameters)
        {
            throw new ArgumentException("Database error details and parameter logging must be disabled.", nameof(connectionString));
        }

        return builder.ConnectionString;
    }
}

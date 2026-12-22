using FiscalDocuments.Application.Abstractions.Messaging;
using FiscalDocuments.Application.Abstractions.Outbox;
using FiscalDocuments.Application.Abstractions.Persistence;
using FiscalDocuments.Application.Abstractions.Xml;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using FiscalDocuments.Infrastructure.Xml;
using FiscalDocuments.Infrastructure.Xml.Strategies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace FiscalDocuments.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddRabbitMqPublishing(this IServiceCollection services, RabbitMqOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        var settings = options.ValidatedCopy();
        services.AddLogging();
        services.TryAddSingleton(settings);
        services.TryAddSingleton<RabbitMqEventPublisher>();
        services.TryAddSingleton<IFiscalDocumentEventPublisher>(
            provider => provider.GetRequiredService<RabbitMqEventPublisher>());
        return services;
    }

    public static IServiceCollection AddRabbitMqConsuming(
        this IServiceCollection services,
        RabbitMqOptions rabbitMqOptions,
        FiscalDocumentConsumerOptions consumerOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(rabbitMqOptions);
        ArgumentNullException.ThrowIfNull(consumerOptions);
        var rabbitSettings = rabbitMqOptions.ValidatedCopy();
        var consumerSettings = consumerOptions.ValidatedCopy();
        services.AddLogging();
        services.TryAddSingleton(rabbitSettings);
        services.TryAddSingleton(consumerSettings);
        services.TryAddSingleton<RabbitMqFiscalDocumentConsumer>();
        return services;
    }

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        var safeConnectionString = ValidateConnectionString(connectionString);
        services.AddDbContext<FiscalDocumentsDbContext>(options => options.UseNpgsql(safeConnectionString));
        services.TryAddScoped<IFiscalDocumentIngestionStore, FiscalDocumentIngestionStore>();
        services.TryAddScoped<IFiscalDocumentReadStore, FiscalDocumentReadStore>();
        services.TryAddScoped<IFiscalDocumentAdministrativeStore, FiscalDocumentAdministrativeStore>();
        services.TryAddScoped<IOutboxDispatchStore, OutboxDispatchStore>();
        services.TryAddScoped<IFiscalDocumentEventProcessingStore, FiscalDocumentEventProcessingStore>();
        services.TryAddSingleton<NFeXmlStrategy>();
        services.TryAddSingleton<CTeXmlStrategy>();
        services.TryAddSingleton<NFSeXmlStrategy>();
        services.TryAddSingleton<FiscalXmlStrategyFactory>();
        services.TryAddSingleton<IFiscalDocumentXmlProcessor, FiscalXmlProcessor>();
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

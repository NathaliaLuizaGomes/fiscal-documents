using FiscalDocuments.Application;
using FiscalDocuments.Application.Outbox;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FiscalDocuments.Worker;

public static class FiscalDocumentsWorkerRegistration
{
    public static IServiceCollection AddFiscalDocumentsWorker(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var dispatcherOptions = configuration.GetSection("OutboxDispatcher").Get<OutboxDispatcherOptions>()
            ?? new OutboxDispatcherOptions();
        var consumerOptions = configuration.GetSection("FiscalDocumentConsumer")
            .Get<FiscalDocumentConsumerOptions>() ?? new FiscalDocumentConsumerOptions();
        if (!dispatcherOptions.Enabled && !consumerOptions.Enabled)
        {
            return services;
        }

        var rabbitMqOptions = configuration.GetSection("RabbitMq").Get<RabbitMqOptions>()
            ?? new RabbitMqOptions();
        if (dispatcherOptions.Enabled)
        {
            dispatcherOptions.Validate(rabbitMqOptions.Timeout);
        }

        var connectionString = configuration.GetConnectionString("FiscalDocuments");
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        services.AddApplication();
        services.AddInfrastructure(connectionString);
        var shutdownTimeout = TimeSpan.Zero;
        if (dispatcherOptions.Enabled)
        {
            services.AddRabbitMqPublishing(rabbitMqOptions);
            services.AddSingleton(dispatcherOptions);
            services.AddScoped<OutboxDispatcher>();
            services.AddHostedService<OutboxDispatcherHostedService>();
            shutdownTimeout = dispatcherOptions.ShutdownTimeout;
        }

        if (consumerOptions.Enabled)
        {
            services.AddRabbitMqConsuming(rabbitMqOptions, consumerOptions);
            services.AddHostedService<FiscalDocumentConsumerHostedService>();
            shutdownTimeout = shutdownTimeout > consumerOptions.ShutdownTimeout
                ? shutdownTimeout
                : consumerOptions.ShutdownTimeout;
        }

        services.Configure<HostOptions>(options => options.ShutdownTimeout = shutdownTimeout);
        return services;
    }
}

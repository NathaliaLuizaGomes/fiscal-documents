using FiscalDocuments.Application;
using FiscalDocuments.Application.Outbox;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Worker;
using Microsoft.Extensions.DependencyInjection;

var builder = Host.CreateApplicationBuilder(args);

var dispatcherOptions = builder.Configuration.GetSection("OutboxDispatcher").Get<OutboxDispatcherOptions>()
    ?? new OutboxDispatcherOptions();
var consumerOptions = builder.Configuration.GetSection("FiscalDocumentConsumer")
    .Get<FiscalDocumentConsumerOptions>() ?? new FiscalDocumentConsumerOptions();
if (dispatcherOptions.Enabled || consumerOptions.Enabled)
{
    var rabbitMqOptions = builder.Configuration.GetSection("RabbitMq").Get<RabbitMqOptions>()
        ?? new RabbitMqOptions();
    if (dispatcherOptions.Enabled)
    {
        dispatcherOptions.Validate(rabbitMqOptions.Timeout);
    }

    var connectionString = builder.Configuration.GetConnectionString("FiscalDocuments");
    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

    builder.Services.AddApplication();
    builder.Services.AddInfrastructure(connectionString);
    var shutdownTimeout = TimeSpan.Zero;
    if (dispatcherOptions.Enabled)
    {
        builder.Services.AddRabbitMqPublishing(rabbitMqOptions);
        builder.Services.AddSingleton(dispatcherOptions);
        builder.Services.AddScoped<OutboxDispatcher>();
        builder.Services.AddHostedService<OutboxDispatcherHostedService>();
        shutdownTimeout = dispatcherOptions.ShutdownTimeout;
    }

    if (consumerOptions.Enabled)
    {
        builder.Services.AddRabbitMqConsuming(rabbitMqOptions, consumerOptions);
        builder.Services.AddHostedService<FiscalDocumentConsumerHostedService>();
        shutdownTimeout = shutdownTimeout > consumerOptions.ShutdownTimeout
            ? shutdownTimeout
            : consumerOptions.ShutdownTimeout;
    }

    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = shutdownTimeout);
}

using IHost host = builder.Build();
await host.RunAsync();

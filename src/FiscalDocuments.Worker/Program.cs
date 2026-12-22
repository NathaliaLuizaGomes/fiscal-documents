using FiscalDocuments.Application;
using FiscalDocuments.Application.Outbox;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Messaging;
using FiscalDocuments.Worker;
using Microsoft.Extensions.DependencyInjection;

var builder = Host.CreateApplicationBuilder(args);

var dispatcherOptions = builder.Configuration.GetSection("OutboxDispatcher").Get<OutboxDispatcherOptions>()
    ?? new OutboxDispatcherOptions();
if (dispatcherOptions.Enabled)
{
    var rabbitMqOptions = builder.Configuration.GetSection("RabbitMq").Get<RabbitMqOptions>()
        ?? new RabbitMqOptions();
    dispatcherOptions.Validate(rabbitMqOptions.Timeout);

    var connectionString = builder.Configuration.GetConnectionString("FiscalDocuments");
    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

    builder.Services.AddApplication();
    builder.Services.AddInfrastructure(connectionString);
    builder.Services.AddRabbitMqPublishing(rabbitMqOptions);
    builder.Services.AddSingleton(dispatcherOptions);
    builder.Services.AddScoped<OutboxDispatcher>();
    builder.Services.AddHostedService<OutboxDispatcherHostedService>();
    builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = dispatcherOptions.ShutdownTimeout);
}

using IHost host = builder.Build();
await host.RunAsync();

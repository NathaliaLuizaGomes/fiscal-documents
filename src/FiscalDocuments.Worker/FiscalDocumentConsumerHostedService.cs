using FiscalDocuments.Infrastructure.Messaging;
using Microsoft.Extensions.Hosting;

namespace FiscalDocuments.Worker;

public sealed class FiscalDocumentConsumerHostedService(
    RabbitMqFiscalDocumentConsumer consumer) : BackgroundService
{
    private readonly RabbitMqFiscalDocumentConsumer consumer =
        consumer ?? throw new ArgumentNullException(nameof(consumer));

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        consumer.RunAsync(stoppingToken);
}

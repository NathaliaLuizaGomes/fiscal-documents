using System.Data.Common;
using FiscalDocuments.Application.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FiscalDocuments.Worker;

public sealed class OutboxDispatcherHostedService(
    IServiceScopeFactory scopeFactory,
    OutboxDispatcherOptions options,
    ILogger<OutboxDispatcherHostedService> logger) : BackgroundService
{
    private readonly IServiceScopeFactory scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    private readonly OutboxDispatcherOptions options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly ILogger<OutboxDispatcherHostedService> logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly Guid instanceId = Guid.NewGuid();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var handled = 0;
            var failed = false;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                handled = await dispatcher.DispatchBatchAsync(instanceId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                failed = true;
                logger.LogWarning(
                    "Outbox dispatcher instance {InstanceId} reached an operation timeout; retrying after the polling interval",
                    instanceId);
            }
            catch (DbException)
            {
                failed = true;
                logger.LogWarning(
                    "Outbox dispatcher instance {InstanceId} could not reach PostgreSQL; retrying after the polling interval",
                    instanceId);
            }
            catch (TimeoutException)
            {
                failed = true;
                logger.LogWarning(
                    "Outbox dispatcher instance {InstanceId} timed out during a dispatch cycle; retrying after the polling interval",
                    instanceId);
            }

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            if (failed || handled < options.BatchSize)
            {
                try
                {
                    await Task.Delay(options.PollInterval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}

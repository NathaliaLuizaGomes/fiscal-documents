using System.Diagnostics;
using FiscalDocuments.Application.Common.Errors;
using MediatR;
using Microsoft.Extensions.Logging;

namespace FiscalDocuments.Application.Behaviors;

public sealed class ObservabilityBehavior<TRequest, TResponse>(
    ILogger<ObservabilityBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        var operation = typeof(TRequest).Name;
        var started = Stopwatch.GetTimestamp();
        logger.LogInformation("Operation {Operation} started", operation);

        try
        {
            var result = await next(cancellationToken);
            var outcome = result is IApplicationResult { IsSuccess: false } ? "ExpectedFailure" : "Success";
            logger.LogInformation(
                "Operation {Operation} finished with {Outcome} in {ElapsedMilliseconds} ms",
                operation, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return result;
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation(
                "Operation {Operation} finished with {Outcome} in {ElapsedMilliseconds} ms",
                operation, "Cancelled", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        catch
        {
            logger.LogError(
                "Operation {Operation} finished with {Outcome} in {ElapsedMilliseconds} ms",
                operation, "UnexpectedFailure", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
    }
}

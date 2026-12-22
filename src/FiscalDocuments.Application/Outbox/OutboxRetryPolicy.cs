using FiscalDocuments.Application.Common;

namespace FiscalDocuments.Application.Outbox;

public static class OutboxRetryPolicy
{
    public static TimeSpan GetDelay(
        int attemptCount,
        TimeSpan initialDelay,
        TimeSpan maximumDelay,
        double jitterRatio,
        double jitterSample)
    {
        return ExponentialBackoffRetryPolicy.GetDelay(
            attemptCount, initialDelay, maximumDelay, jitterRatio, jitterSample);
    }
}

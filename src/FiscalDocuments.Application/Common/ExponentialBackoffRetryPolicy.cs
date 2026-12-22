namespace FiscalDocuments.Application.Common;

public static class ExponentialBackoffRetryPolicy
{
    public static TimeSpan GetDelay(
        int attemptCount,
        TimeSpan initialDelay,
        TimeSpan maximumDelay,
        double jitterRatio,
        double jitterSample)
    {
        if (attemptCount < 1
            || initialDelay <= TimeSpan.Zero
            || maximumDelay < initialDelay
            || !double.IsFinite(jitterRatio)
            || jitterRatio is < 0 or > 1
            || !double.IsFinite(jitterSample)
            || jitterSample is < 0 or >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(attemptCount), "Retry policy inputs are invalid.");
        }

        var maximumDoublings = Math.Max(0,
            (int)Math.Ceiling(Math.Log2(maximumDelay.Ticks / (double)initialDelay.Ticks)));
        var doublings = Math.Min(attemptCount - 1, maximumDoublings);
        var baseTicks = Math.Min(maximumDelay.Ticks, initialDelay.Ticks * Math.Pow(2, doublings));
        var jitteredTicks = Math.Min(maximumDelay.Ticks, baseTicks * (1 + jitterRatio * jitterSample));
        return jitteredTicks >= maximumDelay.Ticks
            ? maximumDelay
            : TimeSpan.FromTicks(Math.Max(1, (long)jitteredTicks));
    }
}

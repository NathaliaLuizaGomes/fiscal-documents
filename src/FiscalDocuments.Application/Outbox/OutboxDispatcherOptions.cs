namespace FiscalDocuments.Application.Outbox;

public sealed class OutboxDispatcherOptions
{
    public bool Enabled { get; set; }
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
    public int BatchSize { get; set; } = 10;
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaximumRetryDelay { get; set; } = TimeSpan.FromMinutes(5);
    public double RetryJitterRatio { get; set; } = 0.2;
    public TimeSpan FinalizationTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan LeaseSafetyMargin { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public void Validate(TimeSpan publisherTimeout)
    {
        var maximumDelayInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (PollInterval <= TimeSpan.Zero
            || PollInterval > maximumDelayInterval
            || BatchSize is < 1 or > 100
            || LeaseDuration <= TimeSpan.Zero
            || LeaseDuration > maximumDelayInterval
            || InitialRetryDelay <= TimeSpan.Zero
            || InitialRetryDelay > maximumDelayInterval
            || MaximumRetryDelay < InitialRetryDelay
            || MaximumRetryDelay > maximumDelayInterval
            || !double.IsFinite(RetryJitterRatio)
            || RetryJitterRatio is < 0 or > 1
            || FinalizationTimeout <= TimeSpan.Zero
            || FinalizationTimeout > maximumDelayInterval
            || LeaseSafetyMargin < TimeSpan.Zero
            || LeaseSafetyMargin > maximumDelayInterval
            || ShutdownTimeout <= TimeSpan.Zero
            || ShutdownTimeout > maximumDelayInterval
            || publisherTimeout <= TimeSpan.Zero
            || publisherTimeout.Ticks >= LeaseDuration.Ticks
            || FinalizationTimeout.Ticks >= LeaseDuration.Ticks - publisherTimeout.Ticks
            || LeaseSafetyMargin.Ticks >= LeaseDuration.Ticks
                - publisherTimeout.Ticks - FinalizationTimeout.Ticks
            || publisherTimeout.Ticks >= ShutdownTimeout.Ticks
            || FinalizationTimeout.Ticks >= ShutdownTimeout.Ticks - publisherTimeout.Ticks)
        {
            throw new ArgumentException("Outbox dispatcher configuration is invalid.");
        }
    }
}

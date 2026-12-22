namespace FiscalDocuments.Infrastructure.Messaging;

public sealed class FiscalDocumentConsumerOptions
{
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromMilliseconds(int.MaxValue);

    public bool Enabled { get; set; }
    public int MaximumMessageBytes { get; set; } = 64 * 1024;
    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaximumRetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan InitialReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaximumReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);
    public double RetryJitterRatio { get; set; } = 0.2;
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal FiscalDocumentConsumerOptions ValidatedCopy()
    {
        if (MaximumMessageBytes is < 1 or > 5 * 1024 * 1024
            || InitialRetryDelay <= TimeSpan.Zero
            || InitialRetryDelay > MaximumDelay
            || MaximumRetryDelay < InitialRetryDelay
            || MaximumRetryDelay > MaximumDelay
            || InitialReconnectDelay <= TimeSpan.Zero
            || InitialReconnectDelay > MaximumDelay
            || MaximumReconnectDelay < InitialReconnectDelay
            || MaximumReconnectDelay > MaximumDelay
            || !double.IsFinite(RetryJitterRatio)
            || RetryJitterRatio is < 0 or > 1
            || ShutdownTimeout <= TimeSpan.Zero
            || ShutdownTimeout > MaximumDelay)
        {
            throw new ArgumentException("Fiscal document consumer configuration is invalid.");
        }

        return new FiscalDocumentConsumerOptions
        {
            Enabled = Enabled,
            MaximumMessageBytes = MaximumMessageBytes,
            InitialRetryDelay = InitialRetryDelay,
            MaximumRetryDelay = MaximumRetryDelay,
            InitialReconnectDelay = InitialReconnectDelay,
            MaximumReconnectDelay = MaximumReconnectDelay,
            RetryJitterRatio = RetryJitterRatio,
            ShutdownTimeout = ShutdownTimeout
        };
    }
}

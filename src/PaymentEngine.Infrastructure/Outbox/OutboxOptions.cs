namespace PaymentEngine.Infrastructure.Outbox;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    public int BatchSize { get; set; } = 20;

    public int PollIntervalSeconds { get; set; } = 2;

    public int LeaseSeconds { get; set; } = 60;

    public int MaxAttempts { get; set; } = 10;

    public int BaseRetryDelaySeconds { get; set; } = 2;

    public int MaxRetryDelaySeconds { get; set; } = 300;
}

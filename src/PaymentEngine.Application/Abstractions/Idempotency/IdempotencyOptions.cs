namespace PaymentEngine.Application.Abstractions.Idempotency;

public sealed class IdempotencyOptions
{
    public int InProgressTtlSeconds { get; set; } = 60;

    public int CompletedTtlSeconds { get; set; } = 86400;
}

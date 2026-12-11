namespace PaymentEngine.Application.Abstractions.Idempotency;

public enum IdempotencyAcquireStatus
{
    Acquired,
    Existing,
    Corrupted
}

public sealed record IdempotencyAcquireResult(IdempotencyAcquireStatus Status, IdempotencyRecord? ExistingRecord);

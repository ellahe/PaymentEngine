namespace PaymentEngine.Application.Abstractions.Idempotency;

public enum IdempotencyReadStatus
{
    Missing,
    Found,
    Corrupted
}

public sealed record IdempotencyReadResult(IdempotencyReadStatus Status, IdempotencyRecord? Record)
{
    public static IdempotencyReadResult Missing() => new(IdempotencyReadStatus.Missing, null);

    public static IdempotencyReadResult Found(IdempotencyRecord record) => new(IdempotencyReadStatus.Found, record);

    public static IdempotencyReadResult Corrupted() => new(IdempotencyReadStatus.Corrupted, null);
}

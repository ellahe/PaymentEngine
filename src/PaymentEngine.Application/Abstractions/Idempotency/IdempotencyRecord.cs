namespace PaymentEngine.Application.Abstractions.Idempotency;

public enum IdempotencyRecordStatus
{
    InProgress,
    Completed
}

public sealed record IdempotencyRecord(
    string Key,
    IdempotencyRecordStatus Status,
    string RequestFingerprint,
    string OwnerToken,
    int? StatusCode,
    string? ContentType,
    string? ResponseBodyBase64);

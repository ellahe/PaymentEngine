namespace PaymentEngine.Application.Abstractions.Idempotency;

public interface IIdempotencyStore
{
    Task<IdempotencyAcquireResult> TryAcquireAsync(
        string key,
        string requestFingerprint,
        string ownerToken,
        TimeSpan inProgressTtl,
        CancellationToken cancellationToken = default);

    Task<IdempotencyReadResult> GetAsync(string key, CancellationToken cancellationToken = default);

    Task<bool> CompleteAsync(
        string key,
        string ownerToken,
        int statusCode,
        string? contentType,
        string? responseBodyBase64,
        TimeSpan completedTtl,
        CancellationToken cancellationToken = default);

    Task<bool> ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken = default);

    Task<bool> RenewLeaseAsync(string key, string ownerToken, TimeSpan inProgressTtl, CancellationToken cancellationToken = default);
}

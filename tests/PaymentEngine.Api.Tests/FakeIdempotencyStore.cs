using PaymentEngine.Application.Abstractions.Idempotency;

namespace PaymentEngine.Api.Tests;

internal sealed class FakeIdempotencyStore : IIdempotencyStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, IdempotencyRecord> _records = new(StringComparer.Ordinal);
    private readonly HashSet<string> _corruptedKeys = new(StringComparer.Ordinal);

    public int AcquireCallCount { get; private set; }
    public int CompleteCallCount { get; private set; }
    public int ReleaseCallCount { get; private set; }
    public int RenewCallCount { get; private set; }
    public string? LastRenewedOwnerToken { get; private set; }

    public void MarkCorrupted(string key)
    {
        lock (_sync)
        {
            _records.Remove(key);
            _corruptedKeys.Add(key);
        }
    }

    public Task<IdempotencyAcquireResult> TryAcquireAsync(
        string key,
        string requestFingerprint,
        string ownerToken,
        TimeSpan inProgressTtl,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            AcquireCallCount++;

            if (_corruptedKeys.Contains(key))
            {
                return Task.FromResult(new IdempotencyAcquireResult(IdempotencyAcquireStatus.Corrupted, null));
            }

            if (_records.TryGetValue(key, out var existing))
            {
                return Task.FromResult(new IdempotencyAcquireResult(IdempotencyAcquireStatus.Existing, existing));
            }

            var record = new IdempotencyRecord(
                key,
                IdempotencyRecordStatus.InProgress,
                requestFingerprint,
                ownerToken,
                null,
                null,
                null);

            _records[key] = record;
            return Task.FromResult(new IdempotencyAcquireResult(IdempotencyAcquireStatus.Acquired, null));
        }
    }

    public Task<IdempotencyReadResult> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_corruptedKeys.Contains(key))
            {
                return Task.FromResult(IdempotencyReadResult.Corrupted());
            }

            if (_records.TryGetValue(key, out var record))
            {
                return Task.FromResult(IdempotencyReadResult.Found(record));
            }

            return Task.FromResult(IdempotencyReadResult.Missing());
        }
    }

    public Task<bool> CompleteAsync(
        string key,
        string ownerToken,
        int statusCode,
        string? contentType,
        string? responseBodyBase64,
        TimeSpan completedTtl,
        CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            CompleteCallCount++;

            if (_corruptedKeys.Contains(key))
            {
                return Task.FromResult(false);
            }

            if (!_records.TryGetValue(key, out var existing) ||
                !string.Equals(existing.OwnerToken, ownerToken, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            _records[key] = existing with
            {
                Status = IdempotencyRecordStatus.Completed,
                StatusCode = statusCode,
                ContentType = contentType,
                ResponseBodyBase64 = responseBodyBase64
            };

            return Task.FromResult(true);
        }
    }

    public Task<bool> ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            ReleaseCallCount++;

            if (_corruptedKeys.Contains(key))
            {
                return Task.FromResult(false);
            }

            if (_records.TryGetValue(key, out var existing) &&
                string.Equals(existing.OwnerToken, ownerToken, StringComparison.Ordinal))
            {
                _records.Remove(key);
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    public Task<bool> RenewLeaseAsync(string key, string ownerToken, TimeSpan inProgressTtl, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            RenewCallCount++;
            LastRenewedOwnerToken = ownerToken;

            if (_corruptedKeys.Contains(key))
            {
                return Task.FromResult(false);
            }

            if (_records.TryGetValue(key, out var existing) &&
                existing.Status == IdempotencyRecordStatus.InProgress &&
                string.Equals(existing.OwnerToken, ownerToken, StringComparison.Ordinal))
            {
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }
}

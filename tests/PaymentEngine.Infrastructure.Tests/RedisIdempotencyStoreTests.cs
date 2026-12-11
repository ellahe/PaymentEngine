using PaymentEngine.Application.Abstractions.Idempotency;
using PaymentEngine.Infrastructure.Idempotency;
using StackExchange.Redis;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class RedisIdempotencyStoreTests : IClassFixture<RedisFixture>
{
    private readonly RedisFixture _fixture;

    public RedisIdempotencyStoreTests(RedisFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task TryAcquireAsync_WhenKeyIsNew_AcquiresAtomically()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        var result = await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromMinutes(1));

        Assert.Equal(IdempotencyAcquireStatus.Acquired, result.Status);
        Assert.Null(result.ExistingRecord);

        var existing = await store.GetAsync(key);
        Assert.Equal(IdempotencyReadStatus.Found, existing.Status);
        Assert.NotNull(existing.Record);
        Assert.Equal(IdempotencyRecordStatus.InProgress, existing.Record!.Status);
        Assert.Equal("fingerprint-a", existing.Record.RequestFingerprint);
        Assert.Equal("owner-a", existing.Record.OwnerToken);
    }

    [Fact]
    public async Task TryAcquireAsync_WhenKeyAlreadyExists_ReturnsExistingRecordWithoutOverwriting()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        var first = await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromMinutes(1));
        var second = await store.TryAcquireAsync(key, "fingerprint-b", "owner-b", TimeSpan.FromMinutes(1));

        Assert.Equal(IdempotencyAcquireStatus.Acquired, first.Status);
        Assert.Equal(IdempotencyAcquireStatus.Existing, second.Status);
        Assert.NotNull(second.ExistingRecord);
        Assert.Equal("fingerprint-a", second.ExistingRecord!.RequestFingerprint);
        Assert.Equal("owner-a", second.ExistingRecord.OwnerToken);
    }

    [Fact]
    public async Task CompleteAsync_WithMatchingOwnerToken_StoresCompletedResponse()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromMinutes(1));

        var completed = await store.CompleteAsync(
            key,
            "owner-a",
            statusCode: 204,
            contentType: null,
            responseBodyBase64: string.Empty,
            completedTtl: TimeSpan.FromMinutes(5));

        var record = await store.GetAsync(key);

        Assert.True(completed);
        Assert.Equal(IdempotencyReadStatus.Found, record.Status);
        Assert.NotNull(record.Record);
        Assert.Equal(IdempotencyRecordStatus.Completed, record.Record!.Status);
        Assert.Equal(204, record.Record.StatusCode);
    }

    [Fact]
    public async Task CompleteAsync_WithDifferentOwnerToken_DoesNotOverwriteRecord()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromMinutes(1));

        var completed = await store.CompleteAsync(
            key,
            "owner-b",
            statusCode: 204,
            contentType: null,
            responseBodyBase64: string.Empty,
            completedTtl: TimeSpan.FromMinutes(5));

        var record = await store.GetAsync(key);

        Assert.False(completed);
        Assert.Equal(IdempotencyReadStatus.Found, record.Status);
        Assert.NotNull(record.Record);
        Assert.Equal(IdempotencyRecordStatus.InProgress, record.Record!.Status);
        Assert.Equal("owner-a", record.Record.OwnerToken);
        Assert.Null(record.Record.StatusCode);
    }

    [Fact]
    public async Task ReleaseAsync_WithMatchingOwnerToken_RemovesKey()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromMinutes(1));

        var released = await store.ReleaseAsync(key, "owner-a");
        var record = await store.GetAsync(key);

        Assert.True(released);
        Assert.Equal(IdempotencyReadStatus.Missing, record.Status);
        Assert.Null(record.Record);
    }

    [Fact]
    public async Task ReleaseAsync_WithDifferentOwnerToken_DoesNotRemoveKey()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromMinutes(1));

        var released = await store.ReleaseAsync(key, "owner-b");
        var record = await store.GetAsync(key);

        Assert.False(released);
        Assert.Equal(IdempotencyReadStatus.Found, record.Status);
        Assert.NotNull(record.Record);
        Assert.Equal("owner-a", record.Record!.OwnerToken);
    }

    [Fact]
    public async Task GetAsync_WhenRecordIsMalformedJson_ReturnsCorrupted()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var db = connection.GetDatabase();
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        await db.StringSetAsync(key, "{not-json", TimeSpan.FromMinutes(1));

        var result = await store.GetAsync(key);

        Assert.Equal(IdempotencyReadStatus.Corrupted, result.Status);
        Assert.Null(result.Record);
    }

    [Fact]
    public async Task RenewLeaseAsync_WithMatchingOwnerToken_RenewsInProgressKey()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromSeconds(2));

        var renewed = await store.RenewLeaseAsync(key, "owner-a", TimeSpan.FromMinutes(2));

        Assert.True(renewed);
        var ttl = await connection.GetDatabase().KeyTimeToLiveAsync(key);
        Assert.NotNull(ttl);
        Assert.True(ttl!.Value > TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RenewLeaseAsync_WithDifferentOwnerToken_DoesNotRenew()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(_fixture.ConnectionString);
        var store = new RedisIdempotencyStore(connection);
        var key = $"idempotency:test:{Guid.NewGuid():N}";

        await store.TryAcquireAsync(key, "fingerprint-a", "owner-a", TimeSpan.FromSeconds(30));
        var ttlBefore = await connection.GetDatabase().KeyTimeToLiveAsync(key);

        var renewed = await store.RenewLeaseAsync(key, "owner-b", TimeSpan.FromMinutes(5));
        var ttlAfter = await connection.GetDatabase().KeyTimeToLiveAsync(key);

        Assert.False(renewed);
        Assert.NotNull(ttlBefore);
        Assert.NotNull(ttlAfter);
        Assert.True(ttlAfter!.Value <= ttlBefore!.Value + TimeSpan.FromSeconds(1));
    }
}

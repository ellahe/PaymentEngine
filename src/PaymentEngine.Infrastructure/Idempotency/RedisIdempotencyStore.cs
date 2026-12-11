using System.Text.Json;
using PaymentEngine.Application.Abstractions.Idempotency;
using StackExchange.Redis;

namespace PaymentEngine.Infrastructure.Idempotency;

public sealed class RedisIdempotencyStore : IIdempotencyStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    // Protected decode prevents malformed JSON from throwing inside Lua. We never return/store the raw payload.
    private static readonly LuaScript CompleteScript = LuaScript.Prepare(@"
local current = redis.call('GET', @key)
if not current then return -2 end
local ok, decoded = pcall(cjson.decode, current)
if not ok or type(decoded) ~= 'table' then return -1 end
if decoded['ownerToken'] ~= @ownerToken then return 0 end
decoded['status'] = @completedStatus
decoded['statusCode'] = tonumber(@statusCode)
decoded['contentType'] = @contentType
decoded['responseBodyBase64'] = @responseBody
redis.call('SET', @key, cjson.encode(decoded), 'PX', @ttlMs)
return 1");

    private static readonly LuaScript ReleaseScript = LuaScript.Prepare(@"
local current = redis.call('GET', @key)
if not current then return -2 end
local ok, decoded = pcall(cjson.decode, current)
if not ok or type(decoded) ~= 'table' then return -1 end
if decoded['ownerToken'] ~= @ownerToken then return 0 end
redis.call('DEL', @key)
return 1");

    private static readonly LuaScript RenewLeaseScript = LuaScript.Prepare(@"
local current = redis.call('GET', @key)
if not current then return -2 end
local ok, decoded = pcall(cjson.decode, current)
if not ok or type(decoded) ~= 'table' then return -1 end
if decoded['ownerToken'] ~= @ownerToken then return 0 end
if decoded['status'] ~= @inProgressStatus then return 0 end
redis.call('PEXPIRE', @key, @ttlMs)
return 1");

    private readonly IConnectionMultiplexer _connectionMultiplexer;

    public RedisIdempotencyStore(IConnectionMultiplexer connectionMultiplexer)
    {
        _connectionMultiplexer = connectionMultiplexer;
    }

    public async Task<IdempotencyAcquireResult> TryAcquireAsync(
        string key,
        string requestFingerprint,
        string ownerToken,
        TimeSpan inProgressTtl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var db = _connectionMultiplexer.GetDatabase();
        var record = new StoredRecord
        {
            Status = nameof(IdempotencyRecordStatus.InProgress),
            RequestFingerprint = requestFingerprint,
            OwnerToken = ownerToken
        };

        var value = JsonSerializer.Serialize(record, SerializerOptions);

        // Atomic lock acquisition: SET key value NX PX ttl
        var acquired = await db.StringSetAsync(key, value, inProgressTtl, When.NotExists);
        if (acquired)
        {
            return new IdempotencyAcquireResult(IdempotencyAcquireStatus.Acquired, null);
        }

        var existing = await GetAsync(key, cancellationToken);
        return existing.Status switch
        {
            IdempotencyReadStatus.Found => new IdempotencyAcquireResult(IdempotencyAcquireStatus.Existing, existing.Record),
            IdempotencyReadStatus.Corrupted => new IdempotencyAcquireResult(IdempotencyAcquireStatus.Corrupted, null),
            _ => new IdempotencyAcquireResult(IdempotencyAcquireStatus.Existing, null) // missing after NX race; caller retries
        };
    }

    public async Task<IdempotencyReadResult> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var db = _connectionMultiplexer.GetDatabase();
        var value = await db.StringGetAsync(key);
        if (!value.HasValue)
        {
            return IdempotencyReadResult.Missing();
        }

        StoredRecord? stored;
        try
        {
            stored = JsonSerializer.Deserialize<StoredRecord>(value.ToString(), SerializerOptions);
        }
        catch (JsonException)
        {
            return IdempotencyReadResult.Corrupted();
        }

        if (stored is null ||
            string.IsNullOrWhiteSpace(stored.Status) ||
            string.IsNullOrWhiteSpace(stored.RequestFingerprint) ||
            string.IsNullOrWhiteSpace(stored.OwnerToken))
        {
            return IdempotencyReadResult.Corrupted();
        }

        if (!Enum.TryParse<IdempotencyRecordStatus>(stored.Status, ignoreCase: false, out var status))
        {
            return IdempotencyReadResult.Corrupted();
        }

        if (status == IdempotencyRecordStatus.Completed && stored.StatusCode is null)
        {
            return IdempotencyReadResult.Corrupted();
        }

        return IdempotencyReadResult.Found(new IdempotencyRecord(
            key,
            status,
            stored.RequestFingerprint,
            stored.OwnerToken,
            stored.StatusCode,
            stored.ContentType,
            stored.ResponseBodyBase64));
    }

    public async Task<bool> CompleteAsync(
        string key,
        string ownerToken,
        int statusCode,
        string? contentType,
        string? responseBodyBase64,
        TimeSpan completedTtl,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var db = _connectionMultiplexer.GetDatabase();
        var result = (int)await db.ScriptEvaluateAsync(CompleteScript, new
        {
            key = (RedisKey)key,
            ownerToken = (RedisValue)ownerToken,
            completedStatus = (RedisValue)nameof(IdempotencyRecordStatus.Completed),
            statusCode = statusCode,
            contentType = (RedisValue)(contentType ?? string.Empty),
            responseBody = (RedisValue)(responseBodyBase64 ?? string.Empty),
            ttlMs = (long)completedTtl.TotalMilliseconds
        });

        return result == 1;
    }

    public async Task<bool> ReleaseAsync(string key, string ownerToken, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var db = _connectionMultiplexer.GetDatabase();
        var result = (int)await db.ScriptEvaluateAsync(ReleaseScript, new
        {
            key = (RedisKey)key,
            ownerToken = (RedisValue)ownerToken
        });

        return result == 1;
    }

    public async Task<bool> RenewLeaseAsync(string key, string ownerToken, TimeSpan inProgressTtl, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var db = _connectionMultiplexer.GetDatabase();
        var result = (int)await db.ScriptEvaluateAsync(RenewLeaseScript, new
        {
            key = (RedisKey)key,
            ownerToken = (RedisValue)ownerToken,
            inProgressStatus = (RedisValue)nameof(IdempotencyRecordStatus.InProgress),
            ttlMs = (long)inProgressTtl.TotalMilliseconds
        });

        return result == 1;
    }

    private sealed class StoredRecord
    {
        public string? Status { get; set; }
        public string? RequestFingerprint { get; set; }
        public string? OwnerToken { get; set; }
        public int? StatusCode { get; set; }
        public string? ContentType { get; set; }
        public string? ResponseBodyBase64 { get; set; }
    }
}

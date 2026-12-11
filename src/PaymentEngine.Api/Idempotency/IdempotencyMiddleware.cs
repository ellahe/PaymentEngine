using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using PaymentEngine.Api.Contracts.Transfers;
using PaymentEngine.Application.Abstractions.Idempotency;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PaymentEngine.Api.Idempotency;

public sealed class IdempotencyMiddleware
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";
    private const string TransferPath = "/api/transfers";
    private const int MaxIdempotencyKeyLength = 128;

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RequestDelegate _next;
    private readonly IIdempotencyStore _idempotencyStore;
    private readonly IOptions<IdempotencyOptions> _options;
    private readonly ILogger<IdempotencyMiddleware> _logger;

    public IdempotencyMiddleware(
        RequestDelegate next,
        IIdempotencyStore idempotencyStore,
        IOptions<IdempotencyOptions> options,
        ILogger<IdempotencyMiddleware> logger)
    {
        _next = next;
        _idempotencyStore = idempotencyStore;
        _options = options;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsTransferRequest(context.Request))
        {
            await _next(context);
            return;
        }

        if (!TryGetIdempotencyKey(context.Request, out var idempotencyKey, out var errorDetail))
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest, "Invalid idempotency key", errorDetail!);
            return;
        }

        var requestFingerprint = await TryCreateRequestFingerprintAsync(context, context.RequestAborted);
        if (requestFingerprint is null)
        {
            // Invalid/missing body is not an idempotent transfer request; let normal pipeline handle it.
            await _next(context);
            return;
        }

        var storageKey = BuildStorageKey(context.Request, idempotencyKey!);
        var ownerToken = Guid.NewGuid().ToString("N");
        var inProgressTtl = TimeSpan.FromSeconds(_options.Value.InProgressTtlSeconds);
        var completedTtl = TimeSpan.FromSeconds(_options.Value.CompletedTtlSeconds);

        IdempotencyAcquireResult acquireResult;
        try
        {
            acquireResult = await AcquireOrReadExistingAsync(storageKey, requestFingerprint, ownerToken, inProgressTtl, context.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Idempotency store was unavailable. Refusing to execute transfer request.");
            await WriteProblemAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Idempotency unavailable",
                "The idempotency service is unavailable. The transfer was not executed.");
            return;
        }

        if (acquireResult.Status == IdempotencyAcquireStatus.Corrupted)
        {
            _logger.LogError("Idempotency record is corrupted or unsupported. Refusing to execute transfer request. {StorageKey}", storageKey);
            await WriteProblemAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Idempotency unavailable",
                "The stored idempotency record is invalid. The transfer was not executed.");
            return;
        }

        if (acquireResult.Status == IdempotencyAcquireStatus.Existing)
        {
            await HandleExistingRecordAsync(context, storageKey, requestFingerprint);
            return;
        }

        var originalBody = context.Response.Body;
        await using var responseBuffer = new MemoryStream();
        context.Response.Body = responseBuffer;

        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var heartbeatTask = StartLeaseHeartbeatAsync(storageKey, ownerToken, inProgressTtl, heartbeatCts.Token);

        var capturedStatusCode = StatusCodes.Status500InternalServerError;
        var capturedContentType = (string?)null;
        byte[] capturedBody = Array.Empty<byte>();
        Exception? exception = null;

        try
        {
            await _next(context);

            await responseBuffer.FlushAsync(context.RequestAborted);
            capturedStatusCode = context.Response.StatusCode;
            capturedContentType = context.Response.ContentType;
            capturedBody = responseBuffer.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            exception = ex;
            await responseBuffer.FlushAsync(CancellationToken.None);
            capturedStatusCode = context.Response.StatusCode >= 400
                ? context.Response.StatusCode
                : StatusCodes.Status500InternalServerError;
            capturedContentType = context.Response.ContentType;
            capturedBody = responseBuffer.ToArray();
        }
        finally
        {
            try
            {
                await StopLeaseHeartbeatAsync(heartbeatCts, heartbeatTask);

                if (capturedStatusCode < StatusCodes.Status500InternalServerError)
                {
                    try
                    {
                        var completed = await _idempotencyStore.CompleteAsync(
                            storageKey,
                            ownerToken,
                            capturedStatusCode,
                            capturedContentType,
                            Convert.ToBase64String(capturedBody),
                            completedTtl,
                            CancellationToken.None);

                        if (!completed)
                        {
                            _logger.LogWarning(
                                "Idempotency completion was skipped because the key no longer belongs to this request owner or the record is invalid.");
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Commit may have already happened. Do not delete the key; allow TTL expiry to avoid unsafe duplicate execution.
                        _logger.LogError(
                            ex,
                            "Failed to store completed idempotency record. Leaving key in-progress until TTL expires to avoid unsafe duplicate execution.");
                    }
                }
                else
                {
                    // Safety decision: on 5xx we cannot reliably know whether the SQL transaction committed.
                    // Never release/reuse the key here, because that could allow a second execution after a committed transfer.
                    // The record stays in-progress until TTL expiry (conservative, not exactly-once replay-safe).
                    _logger.LogWarning(
                        "Transfer request ended with status code {StatusCode}. Leaving idempotency key in-progress until TTL expires.",
                        capturedStatusCode);
                }
            }
            finally
            {
                context.Response.Body = originalBody;
                context.Response.ContentLength = capturedBody.Length;
                if (capturedBody.Length > 0)
                {
                    await context.Response.Body.WriteAsync(capturedBody, CancellationToken.None);
                }
            }
        }

        if (exception is not null)
        {
            throw exception;
        }
    }

    private async Task<IdempotencyAcquireResult> AcquireOrReadExistingAsync(
        string storageKey,
        string requestFingerprint,
        string ownerToken,
        TimeSpan inProgressTtl,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await _idempotencyStore.TryAcquireAsync(
                storageKey,
                requestFingerprint,
                ownerToken,
                inProgressTtl,
                cancellationToken);

            if (result.Status == IdempotencyAcquireStatus.Acquired ||
                result.Status == IdempotencyAcquireStatus.Corrupted ||
                (result.Status == IdempotencyAcquireStatus.Existing && result.ExistingRecord is not null))
            {
                return result;
            }

            // NX failed but record was not readable (race/expiry). Retry briefly.
            await Task.Delay(25, cancellationToken);
        }

        return await _idempotencyStore.TryAcquireAsync(
            storageKey,
            requestFingerprint,
            ownerToken,
            inProgressTtl,
            cancellationToken);
    }

    private async Task HandleExistingRecordAsync(HttpContext context, string storageKey, string requestFingerprint)
    {
        IdempotencyReadResult readResult;
        try
        {
            readResult = await ReadExistingRecordAsync(storageKey, context.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to read existing idempotency record. Refusing to execute transfer request.");
            await WriteProblemAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Idempotency unavailable",
                "The idempotency service is unavailable. The transfer was not executed.");
            return;
        }

        if (readResult.Status == IdempotencyReadStatus.Corrupted)
        {
            _logger.LogError("Idempotency record is corrupted or unsupported. Refusing to execute transfer request. {StorageKey}", storageKey);
            await WriteProblemAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Idempotency unavailable",
                "The stored idempotency record is invalid. The transfer was not executed.");
            return;
        }

        var record = readResult.Record;
        if (record is null)
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status409Conflict,
                "Idempotency conflict",
                "A request with this idempotency key is currently being processed.");
            return;
        }

        if (!string.Equals(record.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
        {
            await WriteProblemAsync(
                context,
                StatusCodes.Status409Conflict,
                "Idempotency key conflict",
                "This idempotency key was already used with a different request payload.");
            return;
        }

        if (record.Status == IdempotencyRecordStatus.Completed)
        {
            if (record.StatusCode is null)
            {
                _logger.LogError("Completed idempotency record is missing status code. Refusing replay. {StorageKey}", storageKey);
                await WriteProblemAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "Idempotency unavailable",
                    "The stored idempotency record is invalid. The transfer was not executed.");
                return;
            }

            await ReplayResponseAsync(context, record);
            return;
        }

        await WriteProblemAsync(
            context,
            StatusCodes.Status409Conflict,
            "Idempotency conflict",
            "A request with this idempotency key is currently being processed.");
    }

    private async Task<IdempotencyReadResult> ReadExistingRecordAsync(string key, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await _idempotencyStore.GetAsync(key, cancellationToken);
            if (result.Status == IdempotencyReadStatus.Found || result.Status == IdempotencyReadStatus.Corrupted)
            {
                return result;
            }

            await Task.Delay(25, cancellationToken);
        }

        return await _idempotencyStore.GetAsync(key, cancellationToken);
    }

    private Task StartLeaseHeartbeatAsync(string storageKey, string ownerToken, TimeSpan inProgressTtl, CancellationToken cancellationToken)
    {
        var renewalInterval = GetLeaseRenewalInterval(inProgressTtl);
        if (renewalInterval <= TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(renewalInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken))
                {
                    bool renewed;
                    try
                    {
                        renewed = await _idempotencyStore.RenewLeaseAsync(storageKey, ownerToken, inProgressTtl, CancellationToken.None);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Conservative: do not assume ownership remains valid if renewal fails.
                        _logger.LogError(ex, "Failed to renew idempotency lease. Ownership is no longer assumed. {StorageKey}", storageKey);
                        return;
                    }

                    if (!renewed)
                    {
                        // Conservative: ownership may be lost/expired/corrupted; stop renewing.
                        _logger.LogWarning("Idempotency lease renewal was rejected. Ownership is no longer assumed. {StorageKey}", storageKey);
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Normal stop.
            }
        }, CancellationToken.None);
    }

    private static TimeSpan GetLeaseRenewalInterval(TimeSpan inProgressTtl)
    {
        var half = TimeSpan.FromMilliseconds(inProgressTtl.TotalMilliseconds / 2);
        var interval = half < TimeSpan.FromSeconds(1) ? half : TimeSpan.FromSeconds(1);
        if (interval > half)
        {
            interval = half;
        }

        return interval;
    }

    private static async Task StopLeaseHeartbeatAsync(CancellationTokenSource heartbeatCts, Task heartbeatTask)
    {
        try
        {
            await heartbeatCts.CancelAsync();
        }
        catch
        {
            // Best effort cancellation.
        }

        try
        {
            await heartbeatTask;
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
    }

    private static bool IsTransferRequest(HttpRequest request)
    {
        var path = request.Path.Value;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        // The endpoint route matches "/api/transfers" with or without a trailing slash.
        // Normalize before comparing so the idempotency requirement cannot be bypassed.
        if (path.Length > 1 && path.EndsWith('/'))
        {
            path = path.TrimEnd('/');
        }

        return HttpMethods.IsPost(request.Method)
            && string.Equals(path, TransferPath, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetIdempotencyKey(HttpRequest request, out string? key, out string? error)
    {
        if (!request.Headers.TryGetValue(IdempotencyKeyHeader, out var values))
        {
            key = null;
            error = "The Idempotency-Key header is required.";
            return false;
        }

        if (values.Count != 1)
        {
            key = null;
            error = "The Idempotency-Key header must contain exactly one value.";
            return false;
        }

        var raw = values[0];
        if (string.IsNullOrWhiteSpace(raw))
        {
            key = null;
            error = "The Idempotency-Key header must not be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxIdempotencyKeyLength)
        {
            key = null;
            error = "The Idempotency-Key header must not exceed 128 characters.";
            return false;
        }

        foreach (var c in trimmed)
        {
            if (char.IsControl(c))
            {
                key = null;
                error = "The Idempotency-Key header must not contain control characters.";
                return false;
            }
        }

        key = trimmed;
        error = null;
        return true;
    }

    private static string BuildStorageKey(HttpRequest request, string idempotencyKey)
    {
        return $"idempotency:{request.Method.ToUpperInvariant()}:{TransferPath.ToLowerInvariant()}:{idempotencyKey}";
    }

    private static async Task<string?> TryCreateRequestFingerprintAsync(HttpContext context, CancellationToken cancellationToken)
    {
        context.Request.EnableBuffering();

        TransferMoneyRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<TransferMoneyRequest>(
                context.Request.Body,
                CanonicalJsonOptions,
                cancellationToken);
        }
        catch (JsonException)
        {
            context.Request.Body.Position = 0;
            return null;
        }

        if (request is null)
        {
            context.Request.Body.Position = 0;
            return null;
        }

        context.Request.Body.Position = 0;

        // Canonicalize all fields that affect the transfer's business effect.
        // GUIDs use canonical "D" form; amount is normalized to remove JSON decimal-scale differences (200 vs 200.0).
        var canonicalPayload = JsonSerializer.Serialize(new
        {
            sourceAccountId = request.SourceAccountId.ToString("D"),
            destinationAccountId = request.DestinationAccountId.ToString("D"),
            amount = NormalizeAmount(request.Amount)
        }, CanonicalJsonOptions);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPayload));
        return Convert.ToHexString(hash);
    }

    private static string NormalizeAmount(decimal amount)
    {
        return amount.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    private static async Task ReplayResponseAsync(HttpContext context, IdempotencyRecord record)
    {
        context.Response.StatusCode = record.StatusCode!.Value;
        if (!string.IsNullOrWhiteSpace(record.ContentType))
        {
            context.Response.ContentType = record.ContentType;
        }

        if (string.IsNullOrEmpty(record.ResponseBodyBase64))
        {
            return;
        }

        var body = Convert.FromBase64String(record.ResponseBodyBase64);
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    private static async Task WriteProblemAsync(HttpContext context, int statusCode, string title, string detail)
    {
        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail,
            Type = $"https://httpstatuses.com/{statusCode}",
            Instance = context.Request.Path
        };

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(problemDetails, cancellationToken: context.RequestAborted);
    }
}

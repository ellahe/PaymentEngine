using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Infrastructure.Persistence;
using PaymentEngine.Infrastructure.Persistence.Outbox;

namespace PaymentEngine.Infrastructure.Outbox;

// Background worker responsible for publishing pending Outbox messages.
public sealed class OutboxPublisherWorker : BackgroundService
{
    // Create a dedicated scope for each batch to manage scoped service lifetimes.
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IIntegrationEventPublisher _publisher;
    private readonly OutboxOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OutboxPublisherWorker> _logger;

    public OutboxPublisherWorker(
        IServiceScopeFactory scopeFactory,
        IIntegrationEventPublisher publisher,
        IOptions<OutboxOptions> options,
        TimeProvider timeProvider,
        ILogger<OutboxPublisherWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _publisher = publisher;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Outbox processing batch failed.");
            }

            try
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(_options.PollIntervalSeconds),
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task ProcessBatchAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        // Use a fresh DbContext for each batch to avoid long-lived tracking state.
        var dbContext = scope.ServiceProvider
            .GetRequiredService<PaymentEngineDbContext>();

        var now = _timeProvider.GetUtcNow();
        var lockId = Guid.NewGuid();
        var leaseUntil = now.AddSeconds(_options.LeaseSeconds);

        List<OutboxMessage> messages;

        await using (var transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            // Claim available messages and persist the lease so workers can coordinate ownership.
            await dbContext.Database.ExecuteSqlAsync($"""
            UPDATE dbo.OutboxMessages
            SET LockId = {lockId},
                LockedUntilUtc = {leaseUntil}
            WHERE Id IN
            (
                SELECT TOP ({_options.BatchSize}) Id
                FROM dbo.OutboxMessages WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE ProcessedOnUtc IS NULL
                  AND DeadLetteredOnUtc IS NULL
                  AND NextAttemptUtc <= {now}
                  AND (LockedUntilUtc IS NULL OR LockedUntilUtc < {now})
                ORDER BY OccurredOnUtc, Id
            );
            """, cancellationToken);
            // Process messages in a deterministic order.
            messages = await dbContext.OutboxMessages
                .AsNoTracking()
                .Where(message => message.LockId == lockId)
                .OrderBy(message => message.OccurredOnUtc)
                .ThenBy(message => message.Id)
                .ToListAsync(cancellationToken);
            // Persist the claimed messages and release database locks before publishing.
            await transaction.CommitAsync(cancellationToken);
        }

        if (messages.Count == 0)
        {
            return;
        }

        // Use a separate DbContext because heartbeat operations run concurrently with batch processing.

        // Keep every claimed message alive while the batch is processed sequentially.
        await using var leaseScope = _scopeFactory.CreateAsyncScope();
        var leaseDbContext = leaseScope.ServiceProvider
            .GetRequiredService<PaymentEngineDbContext>();

        await using var batchHeartbeat = StartBatchLeaseHeartbeat(
            leaseDbContext,
            lockId,
            messages.Select(message => message.Id),
            cancellationToken);

        foreach (var message in messages)
        {
            if (batchHeartbeat.OwnershipLost)
            {
                _logger.LogWarning(
                    "Batch lease for lock {LockId} was lost before Outbox message {MessageId} could be published. Skipping the remaining messages.",
                    lockId,
                    message.Id);

                break;
            }

            var publishNow = _timeProvider.GetUtcNow();
            var stillOwned = await dbContext.OutboxMessages
                .AsNoTracking()
                .AnyAsync(
                    candidate =>
                        candidate.Id == message.Id
                        && candidate.LockId == lockId
                        && candidate.ProcessedOnUtc == null
                        && candidate.LockedUntilUtc > publishNow,
                    cancellationToken);

            if (!stillOwned)
            {
                batchHeartbeat.MarkOwnershipLost();
                _logger.LogWarning(
                    "Outbox message {MessageId} lease was lost before publishing. Skipping the remaining messages.",
                    message.Id);

                break;
            }

            Exception? publishException = null;
            // Publish the claimed Outbox message to the message broker.
            try
            {
                await _publisher.PublishAsync(
                    message.Id,
                    message.EventType,
                    message.Payload,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Propagate cancellation instead of treating it as a publish failure.
                throw;
            }
            catch (Exception exception)
            {
                publishException = exception;
            }

            if (publishException is not null)
            {
                try
                {
                    // Schedule a retry and continue processing the remaining messages.
                    var retryScheduled = await ScheduleRetryAsync(
                        dbContext,
                        message.Id,
                        lockId,
                        message.AttemptCount,
                        publishException,
                        cancellationToken);

                    if (retryScheduled)
                    {
                        batchHeartbeat.MarkFinalized(message.Id);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    _logger.LogError(
                        exception,
                        "Failed to schedule a retry for Outbox message {MessageId}. The existing lease was left unchanged.",
                        message.Id);
                }

                continue;
            }

            try
            {
                var processedOnUtc = _timeProvider.GetUtcNow();
                // Mark the message as processed only if this worker still owns the lease.
                var updatedRows = await dbContext.Database.ExecuteSqlAsync($"""
                UPDATE dbo.OutboxMessages
                SET ProcessedOnUtc = {processedOnUtc},
                    LockId = NULL,
                    LockedUntilUtc = NULL,
                    LastError = NULL
                WHERE Id = {message.Id}
                  AND LockId = {lockId}
                  AND ProcessedOnUtc IS NULL
                  AND LockedUntilUtc > {processedOnUtc};
                """, cancellationToken);
                // Log when the message was published but this worker lost lease ownership.
                if (updatedRows > 0)
                {
                    batchHeartbeat.MarkFinalized(message.Id);
                }
                else
                {
                    _logger.LogWarning(
                        "Outbox message {MessageId} was published, but its lease was lost before completion.",
                        message.Id);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // Log database update failures without immediately republishing the message.
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Message {MessageId} was published, but marking it as processed failed. It may be published again after lease expiration.",
                    message.Id);
            }
        }
    }

    private LeaseHeartbeat StartBatchLeaseHeartbeat(
        PaymentEngineDbContext dbContext,
        Guid lockId,
        IEnumerable<Guid> messageIds,
        CancellationToken cancellationToken)
    {
        var heartbeat = new LeaseHeartbeat(cancellationToken, messageIds);
        heartbeat.Start(RunBatchLeaseHeartbeatAsync(dbContext, lockId, heartbeat, heartbeat.Token));
        return heartbeat;
    }

    private async Task RunBatchLeaseHeartbeatAsync(
        PaymentEngineDbContext dbContext,
        Guid lockId,
        LeaseHeartbeat heartbeat,
        CancellationToken cancellationToken)
    {
        var renewalInterval = TimeSpan.FromSeconds(_options.LeaseSeconds / 2d);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(renewalInterval, _timeProvider, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Batch lease heartbeat for lock {LockId} failed while waiting to renew.",
                    lockId);

                heartbeat.MarkOwnershipLost();
                return;
            }

            try
            {
                var outstandingMessageIds = heartbeat.GetOutstandingMessageIds();
                if (outstandingMessageIds.Length == 0)
                {
                    return;
                }

                var now = _timeProvider.GetUtcNow();
                var newLeaseUntil = now.AddSeconds(_options.LeaseSeconds);

                // Renew only rows still owned by this worker and not yet processed.
                await dbContext.Database.ExecuteSqlAsync($"""
                    UPDATE dbo.OutboxMessages
                    SET LockedUntilUtc = {newLeaseUntil}
                    WHERE LockId = {lockId}
                      AND ProcessedOnUtc IS NULL
                      AND LockedUntilUtc > {now};
                    """, cancellationToken);

                var currentOutstandingMessageIds = heartbeat.GetOutstandingMessageIds();
                if (currentOutstandingMessageIds.Length == 0)
                {
                    return;
                }

                var states = await dbContext.OutboxMessages
                    .AsNoTracking()
                    .Where(message => currentOutstandingMessageIds.Contains(message.Id))
                    .Select(message => new
                    {
                        message.Id,
                        message.LockId,
                        message.ProcessedOnUtc,
                        message.LockedUntilUtc
                    })
                    .ToListAsync(cancellationToken);

                var finalizedIds = new List<Guid>();
                var ownershipLost = false;

                foreach (var messageId in currentOutstandingMessageIds)
                {
                    var state = states.FirstOrDefault(candidate => candidate.Id == messageId);
                    if (state is null)
                    {
                        heartbeat.MarkOwnershipLost();
                        return;
                    }

                    // Completed or retry-scheduled messages are no longer outstanding.
                    if (state.ProcessedOnUtc is not null
                        || (state.LockId is null && state.LockedUntilUtc is null))
                    {
                        finalizedIds.Add(messageId);
                        continue;
                    }

                    if (state.LockId != lockId || state.LockedUntilUtc <= now)
                    {
                        _logger.LogWarning(
                            "Batch lease renewal for lock {LockId} detected lost ownership for Outbox message {MessageId}.",
                            lockId,
                            messageId);

                        ownershipLost = true;
                    }
                }

                if (finalizedIds.Count > 0)
                {
                    heartbeat.MarkFinalized(finalizedIds);
                }

                if (ownershipLost)
                {
                    heartbeat.MarkOwnershipLost();
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Batch lease heartbeat for lock {LockId} failed while renewing leases.",
                    lockId);

                heartbeat.MarkOwnershipLost();
                return;
            }
        }
    }

    private async Task<bool> ScheduleRetryAsync(
        PaymentEngineDbContext dbContext,
        Guid messageId,
        Guid lockId,
        int currentAttemptCount,
        Exception exception,
        CancellationToken cancellationToken)
    {
        // Determine whether the message has exhausted its retry attempts.
        var nextAttemptCount = currentAttemptCount + 1;
        var now = _timeProvider.GetUtcNow();
        var deadLettered = nextAttemptCount >= _options.MaxAttempts;
        // Determine whether the message has exhausted its retry attempts.
        var exponent = Math.Min(currentAttemptCount, 20);
        var delaySeconds = Math.Min(
            _options.MaxRetryDelaySeconds,
            _options.BaseRetryDelaySeconds * Math.Pow(2, exponent));

        var nextAttemptUtc = now.AddSeconds(delaySeconds);
        var error = exception.Message.Length <= 4000
            ? exception.Message
            : exception.Message[..4000];
        // Update retry state only while this worker still owns the lease.
        var updatedRows = await dbContext.Database.ExecuteSqlAsync($"""
            UPDATE dbo.OutboxMessages
            SET AttemptCount = AttemptCount + 1,
                LastError = {error},
                NextAttemptUtc = {nextAttemptUtc},
                DeadLetteredOnUtc = {(deadLettered ? now : (DateTimeOffset?)null)},
                LockId = NULL,
                LockedUntilUtc = NULL
            WHERE Id = {messageId}
              AND LockId = {lockId}
              AND ProcessedOnUtc IS NULL
              AND LockedUntilUtc > {now};
            """, cancellationToken);
        // Stop if this worker no longer owns the message lease.
        if (updatedRows == 0)
        {
            _logger.LogWarning(
                "Retry scheduling for Outbox message {MessageId} was skipped because its lease was lost or expired.",
                messageId);
            return false;

        }

        if (deadLettered)
        {
            _logger.LogError(
                exception,
                "Outbox message {MessageId} was dead-lettered after {AttemptCount} attempts.",
                messageId,
                nextAttemptCount);
        }
        else
        {
            _logger.LogWarning(
                exception,
                "Publishing outbox message {MessageId} failed. Attempt {AttemptCount} of {MaxAttempts}.",
                messageId,
                nextAttemptCount,
                _options.MaxAttempts);
        }

        return true;
    }

    // Manage batch lease heartbeat state and lifecycle.
    private sealed class LeaseHeartbeat : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellationTokenSource;
        private readonly HashSet<Guid> _outstandingMessageIds;
        // Track messages that still require lease renewal.
        private readonly object _gate = new();

        private Task? _task;
        private bool _stopped;
        private volatile bool _ownershipLost;

        public LeaseHeartbeat(CancellationToken cancellationToken, IEnumerable<Guid> messageIds)
        {
            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _outstandingMessageIds = messageIds.ToHashSet();
        }

        public CancellationToken Token => _cancellationTokenSource.Token;

        public bool OwnershipLost => _ownershipLost;

        public void Start(Task task)
        {
            _task = task;
        }

        public void MarkOwnershipLost()
        {
            _ownershipLost = true;
        }

        public Guid[] GetOutstandingMessageIds()
        {
            lock (_gate)
            {
                return _outstandingMessageIds.ToArray();
            }
        }

        public void MarkFinalized(Guid messageId)
        {
            lock (_gate)
            {
                _outstandingMessageIds.Remove(messageId);
            }
        }

        public void MarkFinalized(IEnumerable<Guid> messageIds)
        {
            lock (_gate)
            {
                foreach (var messageId in messageIds)
                {
                    _outstandingMessageIds.Remove(messageId);
                }
            }
        }

        public async Task StopAsync()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;

            try
            {
                try
                {
                    await _cancellationTokenSource.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                }

                if (_task is not null)
                {
                    await _task;
                }
            }
            finally
            {
                _cancellationTokenSource.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
        }
    }
}

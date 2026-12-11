using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Infrastructure.Outbox;
using PaymentEngine.Infrastructure.Persistence;
using PaymentEngine.Infrastructure.Persistence.Outbox;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class OutboxPublisherWorkerTests
    : IClassFixture<SqlServerContainerFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly MethodInfo ProcessBatchAsyncMethod =
        typeof(OutboxPublisherWorker).GetMethod(
            "ProcessBatchAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("ProcessBatchAsync was not found.");

    private readonly SqlServerContainerFixture _sqlServer;

    public OutboxPublisherWorkerTests(SqlServerContainerFixture sqlServer)
    {
        _sqlServer = sqlServer;
    }

    public async Task InitializeAsync()
    {
        await using var dbContext = CreateDbContext();
        await dbContext.Database.MigrateAsync();
        await dbContext.OutboxMessages.ExecuteDeleteAsync();
    }

    public Task DisposeAsync()
    {
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ProcessBatchAsync_WithValidLease_CompletesMessage()
    {
        var message = await SeedPendingMessageAsync(Now);
        var publisher = new FakeIntegrationEventPublisher();
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();

        await RunBatchAsync(CreateWorker(serviceProvider, publisher, timeProvider));

        var persisted = await GetMessageAsync(message.Id);

        Assert.Equal(message.Id, Assert.Single(publisher.PublishedMessageIds));
        Assert.Equal(Now, persisted.ProcessedOnUtc);
        Assert.Null(persisted.LockId);
        Assert.Null(persisted.LockedUntilUtc);
        Assert.Null(persisted.LastError);
        Assert.Equal(0, persisted.AttemptCount);
    }

    [Fact]
    public async Task ProcessBatchAsync_WithExpiredLease_DoesNotCompleteMessage()
    {
        var message = await SeedPendingMessageAsync(Now);
        var expiredAt = Now.AddSeconds(-1);
        var publisher = new FakeIntegrationEventPublisher(
            beforePublish: messageId => ExpireLeaseAsync(messageId, expiredAt));
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();

        await RunBatchAsync(CreateWorker(serviceProvider, publisher, timeProvider));

        var persisted = await GetMessageAsync(message.Id);

        Assert.Equal(message.Id, Assert.Single(publisher.PublishedMessageIds));
        Assert.Null(persisted.ProcessedOnUtc);
        Assert.NotNull(persisted.LockId);
        Assert.Equal(expiredAt, persisted.LockedUntilUtc);
        Assert.Null(persisted.LastError);
        Assert.Equal(0, persisted.AttemptCount);
    }

    [Fact]
    public async Task ProcessBatchAsync_WithValidLease_SchedulesRetry()
    {
        var message = await SeedPendingMessageAsync(Now);
        var publisher = new FakeIntegrationEventPublisher(
            failure: new InvalidOperationException("publish failed"));
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();

        await RunBatchAsync(CreateWorker(serviceProvider, publisher, timeProvider));

        var persisted = await GetMessageAsync(message.Id);

        Assert.Null(persisted.ProcessedOnUtc);
        Assert.Null(persisted.DeadLetteredOnUtc);
        Assert.Null(persisted.LockId);
        Assert.Null(persisted.LockedUntilUtc);
        Assert.Equal(1, persisted.AttemptCount);
        Assert.Equal("publish failed", persisted.LastError);
        Assert.Equal(Now.AddSeconds(1), persisted.NextAttemptUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_WithExpiredLease_DoesNotScheduleRetry()
    {
        var message = await SeedPendingMessageAsync(Now);
        var expiredAt = Now.AddSeconds(-1);
        var publisher = new FakeIntegrationEventPublisher(
            beforePublish: messageId => ExpireLeaseAsync(messageId, expiredAt),
            failure: new InvalidOperationException("publish failed"));
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();

        await RunBatchAsync(CreateWorker(serviceProvider, publisher, timeProvider));

        var persisted = await GetMessageAsync(message.Id);

        Assert.Null(persisted.ProcessedOnUtc);
        Assert.Null(persisted.DeadLetteredOnUtc);
        Assert.NotNull(persisted.LockId);
        Assert.Equal(expiredAt, persisted.LockedUntilUtc);
        Assert.Equal(0, persisted.AttemptCount);
        Assert.Null(persisted.LastError);
        Assert.Equal(Now, persisted.NextAttemptUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_DuringLongPublish_RenewsLeaseAndCompletes()
    {
        var message = await SeedPendingMessageAsync(Now);
        var publisher = new BlockingIntegrationEventPublisher();
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            leaseSeconds: 10);

        var batchTask = RunBatchAsync(worker);
        await publisher.Started.WaitAsync(TimeSpan.FromSeconds(5));

        var claimed = await GetMessageAsync(message.Id);
        Assert.Equal(Now.AddSeconds(10), claimed.LockedUntilUtc);

        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var renewed = await WaitForLockedUntilAsync(message.Id, Now.AddSeconds(15));
        Assert.Equal(Now.AddSeconds(15), renewed.LockedUntilUtc);

        publisher.Release();
        await batchTask;

        var completed = await GetMessageAsync(message.Id);

        Assert.Equal(Now.AddSeconds(5), completed.ProcessedOnUtc);
        Assert.Null(completed.LockId);
        Assert.Null(completed.LockedUntilUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_WhenOneOutstandingMessageLosesLease_StopsBeforeLaterCompletion()
    {
        var first = await SeedPendingMessageAsync(Now);
        var second = await SeedPendingMessageAsync(
            Now.AddSeconds(1),
            nextAttemptUtc: Now);
        var third = await SeedPendingMessageAsync(
            Now.AddSeconds(2),
            nextAttemptUtc: Now);
        var publisher = new BlockingIntegrationEventPublisher();
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            leaseSeconds: 10);

        var batchTask = RunBatchAsync(worker);
        await publisher.Started.WaitAsync(TimeSpan.FromSeconds(5));

        var claimedSecond = await GetMessageAsync(second.Id);
        var claimedThird = await GetMessageAsync(third.Id);
        var originalLockId = claimedSecond.LockId;

        Assert.NotNull(originalLockId);
        Assert.Equal(originalLockId, claimedThird.LockId);

        // Simulate partial lease loss: second loses ownership, third remains owned.
        await ExpireLeaseAsync(second.Id, Now.AddSeconds(-1));

        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var renewedThird = await WaitForLockedUntilAsync(third.Id, Now.AddSeconds(15));
        Assert.Equal(originalLockId, renewedThird.LockId);

        publisher.Release();
        await batchTask;

        var completedFirst = await GetMessageAsync(first.Id);
        var lostSecond = await GetMessageAsync(second.Id);
        var untouchedThird = await GetMessageAsync(third.Id);

        Assert.Equal(Now.AddSeconds(5), completedFirst.ProcessedOnUtc);
        Assert.Null(completedFirst.LockId);

        Assert.Null(lostSecond.ProcessedOnUtc);
        Assert.Null(lostSecond.DeadLetteredOnUtc);
        Assert.Equal(originalLockId, lostSecond.LockId);
        Assert.Equal(Now.AddSeconds(-1), lostSecond.LockedUntilUtc);
        Assert.Equal(0, lostSecond.AttemptCount);
        Assert.Null(lostSecond.LastError);

        // Still owned but never published/completed after partial ownership loss was detected.
        Assert.Null(untouchedThird.ProcessedOnUtc);
        Assert.Null(untouchedThird.DeadLetteredOnUtc);
        Assert.Equal(originalLockId, untouchedThird.LockId);
        Assert.Equal(Now.AddSeconds(15), untouchedThird.LockedUntilUtc);
        Assert.Equal(0, untouchedThird.AttemptCount);
        Assert.Null(untouchedThird.LastError);

        Assert.Equal(first.Id, Assert.Single(publisher.PublishedMessageIds));
    }

    [Fact]
    public async Task ProcessBatchAsync_WhileEarlierMessagePublishes_KeepsWaitingMessageLeaseAndPreventsReclaim()
    {
        var earlier = await SeedPendingMessageAsync(Now);
        var later = await SeedPendingMessageAsync(
            Now.AddSeconds(1),
            nextAttemptUtc: Now);
        var publisher = new BlockingIntegrationEventPublisher();
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            leaseSeconds: 10);

        var batchTask = RunBatchAsync(worker);
        await publisher.Started.WaitAsync(TimeSpan.FromSeconds(5));

        var claimedLater = await GetMessageAsync(later.Id);
        Assert.Equal(Now.AddSeconds(10), claimedLater.LockedUntilUtc);
        Assert.NotNull(claimedLater.LockId);
        var originalLockId = claimedLater.LockId;

        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await WaitForLockedUntilAsync(later.Id, Now.AddSeconds(15));

        // Processing the earlier message now outlives the later message's original lease
        // (Now + 10 seconds), but the batch heartbeat must keep the waiting message leased.
        timeProvider.Advance(TimeSpan.FromSeconds(7));

        var now = timeProvider.GetUtcNow();
        var competingLockId = Guid.NewGuid();

        await using (var dbContext = CreateDbContext())
        {
            var competingClaims = await dbContext.Database.ExecuteSqlAsync($"""
                UPDATE dbo.OutboxMessages
                SET LockId = {competingLockId},
                    LockedUntilUtc = {now.AddSeconds(10)}
                WHERE Id = {later.Id}
                  AND ProcessedOnUtc IS NULL
                  AND DeadLetteredOnUtc IS NULL
                  AND NextAttemptUtc <= {now}
                  AND (LockedUntilUtc IS NULL OR LockedUntilUtc < {now});
                """);

            Assert.Equal(0, competingClaims);
        }

        var stillOwned = await GetMessageAsync(later.Id);
        Assert.Equal(originalLockId, stillOwned.LockId);
        Assert.True(stillOwned.LockedUntilUtc > now);

        publisher.Release();
        await batchTask;

        var completedEarlier = await GetMessageAsync(earlier.Id);
        var completedLater = await GetMessageAsync(later.Id);

        Assert.Equal(Now.AddSeconds(12), completedEarlier.ProcessedOnUtc);
        Assert.Equal(Now.AddSeconds(12), completedLater.ProcessedOnUtc);
        Assert.Null(completedLater.LockId);
        Assert.Null(completedLater.LockedUntilUtc);
    }

    [Fact]
    public async Task ProcessBatchAsync_WhenCancelled_StopsLeaseHeartbeat()
    {
        var message = await SeedPendingMessageAsync(Now);
        var publisher = new BlockingIntegrationEventPublisher();
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            leaseSeconds: 10);

        using var cancellation = new CancellationTokenSource();
        var batchTask = RunBatchAsync(worker, cancellation.Token);
        await publisher.Started.WaitAsync(TimeSpan.FromSeconds(5));

        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await WaitForLockedUntilAsync(message.Id, Now.AddSeconds(15));

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await batchTask);

        var stopped = await GetMessageAsync(message.Id);
        Assert.Null(stopped.ProcessedOnUtc);
        Assert.NotNull(stopped.LockId);
        Assert.Equal(Now.AddSeconds(15), stopped.LockedUntilUtc);
        Assert.Equal(0, stopped.AttemptCount);

        // If the heartbeat were still running, this would renew the lease to Now + 20 seconds.
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        var afterStop = await GetMessageAsync(message.Id);
        Assert.Equal(Now.AddSeconds(15), afterStop.LockedUntilUtc);
        Assert.Equal(stopped.LockId, afterStop.LockId);
    }

    [Fact]
    public async Task ProcessBatchAsync_WhenCancelled_StopsBatchLeaseHeartbeatForWaitingMessages()
    {
        var earlier = await SeedPendingMessageAsync(Now);
        var later = await SeedPendingMessageAsync(
            Now.AddSeconds(1),
            nextAttemptUtc: Now);
        var publisher = new BlockingIntegrationEventPublisher();
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            leaseSeconds: 10);

        using var cancellation = new CancellationTokenSource();
        var batchTask = RunBatchAsync(worker, cancellation.Token);
        await publisher.Started.WaitAsync(TimeSpan.FromSeconds(5));

        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var renewed = await WaitForLockedUntilAsync(later.Id, Now.AddSeconds(15));
        Assert.Equal(Now.AddSeconds(15), renewed.LockedUntilUtc);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await batchTask);

        // If the batch heartbeat were still running, this would renew the waiting lease to Now + 20 seconds.
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        var stoppedEarlier = await GetMessageAsync(earlier.Id);
        var stoppedLater = await GetMessageAsync(later.Id);

        Assert.Null(stoppedEarlier.ProcessedOnUtc);
        Assert.Null(stoppedLater.ProcessedOnUtc);
        Assert.Equal(Now.AddSeconds(15), stoppedEarlier.LockedUntilUtc);
        Assert.Equal(Now.AddSeconds(15), stoppedLater.LockedUntilUtc);
        Assert.Equal(renewed.LockId, stoppedLater.LockId);
    }

    [Fact]
    public async Task ProcessBatchAsync_WhenRetrySchedulingFails_PreservesLeaseAndContinues()
    {
        var failedMessage = await SeedPendingMessageAsync(Now);
        var subsequentMessage = await SeedPendingMessageAsync(
            Now.AddSeconds(1),
            nextAttemptUtc: Now);
        var publisher = new FakeIntegrationEventPublisher(
            failureByMessageId: messageId => messageId == failedMessage.Id
                ? new InvalidOperationException("publish failed")
                : null);
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            leaseSeconds: 10);

        await CreateFailingRetryUpdateTriggerAsync();

        try
        {
            await RunBatchAsync(worker);
        }
        finally
        {
            await DropFailingRetryUpdateTriggerAsync();
        }

        var failed = await GetMessageAsync(failedMessage.Id);

        Assert.Null(failed.ProcessedOnUtc);
        Assert.Null(failed.DeadLetteredOnUtc);
        Assert.Null(failed.LastError);
        Assert.Equal(0, failed.AttemptCount);
        Assert.NotNull(failed.LockId);
        Assert.Equal(Now.AddSeconds(10), failed.LockedUntilUtc);

        var completed = await GetMessageAsync(subsequentMessage.Id);

        Assert.Equal(Now, completed.ProcessedOnUtc);
        Assert.Null(completed.LockId);
        Assert.Null(completed.LockedUntilUtc);
        Assert.Equal(0, completed.AttemptCount);
    }

    [Fact]
    public async Task ProcessBatchAsync_WhenRetrySchedulingIsCancelled_PropagatesCancellationAndPreservesLease()
    {
        var message = await SeedPendingMessageAsync(Now);
        using var cancellation = new CancellationTokenSource();
        var publisher = new FakeIntegrationEventPublisher(
            beforePublish: _ =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            },
            failure: new InvalidOperationException("publish failed"));
        var timeProvider = new ManualTimeProvider(Now);
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            leaseSeconds: 10);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunBatchAsync(worker, cancellation.Token));

        var persisted = await GetMessageAsync(message.Id);

        Assert.Null(persisted.ProcessedOnUtc);
        Assert.Null(persisted.DeadLetteredOnUtc);
        Assert.Null(persisted.LastError);
        Assert.Equal(0, persisted.AttemptCount);
        Assert.NotNull(persisted.LockId);
        Assert.Equal(Now.AddSeconds(10), persisted.LockedUntilUtc);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task ProcessBatchAsync_WhenRetrySchedulingFindsLostLease_DoesNotLogRetryOrDeadLetter(
        int attemptCount)
    {
        var message = await SeedPendingMessageAsync(Now, attemptCount: attemptCount);
        var expiredAt = Now.AddSeconds(-1);
        var publisher = new FakeIntegrationEventPublisher(
            beforePublish: messageId => ExpireLeaseAsync(messageId, expiredAt),
            failure: new InvalidOperationException("publish failed"));
        var timeProvider = new ManualTimeProvider(Now);
        var logger = new RecordingLogger<OutboxPublisherWorker>();
        await using var serviceProvider = CreateServiceProvider();
        var worker = CreateWorker(
            serviceProvider,
            publisher,
            timeProvider,
            logger: logger);

        await RunBatchAsync(worker);

        var persisted = await GetMessageAsync(message.Id);

        Assert.Null(persisted.ProcessedOnUtc);
        Assert.Null(persisted.DeadLetteredOnUtc);
        Assert.Null(persisted.LastError);
        Assert.Equal(attemptCount, persisted.AttemptCount);
        Assert.NotNull(persisted.LockId);
        Assert.Equal(expiredAt, persisted.LockedUntilUtc);

        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning
                && entry.Message.Contains(message.Id.ToString())
                && entry.Message.Contains("lease was lost or expired"));
        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains("Publishing outbox message"));
        Assert.DoesNotContain(
            logger.Entries,
            entry => entry.Message.Contains("was dead-lettered"));
    }

    private async Task<OutboxMessage> SeedPendingMessageAsync(
        DateTimeOffset occurredOnUtc,
        DateTimeOffset? nextAttemptUtc = null,
        int attemptCount = 0)
    {
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = $"test.worker.{Guid.NewGuid():N}",
            Payload = "{}",
            OccurredOnUtc = occurredOnUtc,
            NextAttemptUtc = nextAttemptUtc ?? occurredOnUtc,
            AttemptCount = attemptCount
        };

        await using var dbContext = CreateDbContext();
        dbContext.OutboxMessages.Add(message);
        await dbContext.SaveChangesAsync();

        return message;
    }

    private async Task<OutboxMessage> SeedClaimedMessageAsync(
        Guid lockId,
        DateTimeOffset lockedUntilUtc)
    {
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = $"test.worker.{Guid.NewGuid():N}",
            Payload = "{}",
            OccurredOnUtc = Now,
            NextAttemptUtc = Now,
            AttemptCount = 0,
            LockId = lockId,
            LockedUntilUtc = lockedUntilUtc
        };

        await using var dbContext = CreateDbContext();
        dbContext.OutboxMessages.Add(message);
        await dbContext.SaveChangesAsync();

        return message;
    }

    private async Task ExpireLeaseAsync(Guid messageId, DateTimeOffset expiredAt)
    {
        await using var dbContext = CreateDbContext();
        await dbContext.Database.ExecuteSqlAsync($"""
            UPDATE dbo.OutboxMessages
            SET LockedUntilUtc = {expiredAt}
            WHERE Id = {messageId};
            """);
    }

    private async Task CreateFailingRetryUpdateTriggerAsync()
    {
        await using var dbContext = CreateDbContext();
        await dbContext.Database.ExecuteSqlRawAsync("""
            CREATE OR ALTER TRIGGER dbo.TR_OutboxMessages_FailRetryUpdate
            ON dbo.OutboxMessages
            AFTER UPDATE
            AS
            BEGIN
                SET NOCOUNT ON;

                IF UPDATE(AttemptCount)
                BEGIN
                    THROW 50000, 'Simulated retry scheduling failure.', 1;
                END
            END
            """);
    }

    private async Task DropFailingRetryUpdateTriggerAsync()
    {
        await using var dbContext = CreateDbContext();
        await dbContext.Database.ExecuteSqlRawAsync(
            "DROP TRIGGER IF EXISTS dbo.TR_OutboxMessages_FailRetryUpdate;");
    }

    private async Task<OutboxMessage> WaitForLockedUntilAsync(
        Guid messageId,
        DateTimeOffset expectedLockedUntilUtc)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            var message = await GetMessageAsync(messageId);
            if (message.LockedUntilUtc == expectedLockedUntilUtc)
            {
                return message;
            }

            await Task.Delay(20);
        }

        return await GetMessageAsync(messageId);
    }

    private async Task<OutboxMessage> GetMessageAsync(Guid messageId)
    {
        await using var dbContext = CreateDbContext();
        return await dbContext.OutboxMessages
            .AsNoTracking()
            .SingleAsync(message => message.Id == messageId);
    }

    private PaymentEngineDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<PaymentEngineDbContext>()
            .UseSqlServer(_sqlServer.ConnectionString)
            .Options;

        return new PaymentEngineDbContext(options);
    }

    private ServiceProvider CreateServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddDbContext<PaymentEngineDbContext>(options =>
            options.UseSqlServer(_sqlServer.ConnectionString));

        return services.BuildServiceProvider();
    }

    private static OutboxPublisherWorker CreateWorker(
        IServiceProvider serviceProvider,
        IIntegrationEventPublisher publisher,
        TimeProvider timeProvider,
        int leaseSeconds = 60,
        ILogger<OutboxPublisherWorker>? logger = null)
    {
        return new OutboxPublisherWorker(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            publisher,
            Options.Create(new OutboxOptions
            {
                BatchSize = 20,
                PollIntervalSeconds = 2,
                LeaseSeconds = leaseSeconds,
                MaxAttempts = 5,
                BaseRetryDelaySeconds = 1,
                MaxRetryDelaySeconds = 5
            }),
            timeProvider,
            logger ?? NullLogger<OutboxPublisherWorker>.Instance);
    }

    private static async Task RunBatchAsync(
        OutboxPublisherWorker worker,
        CancellationToken cancellationToken = default)
    {
        var task = (Task?)ProcessBatchAsyncMethod.Invoke(worker, new object[] { cancellationToken });
        Assert.NotNull(task);
        await task!;
    }



    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = new();
        private DateTimeOffset _utcNow;

        public ManualTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);

            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> due;

            lock (_gate)
            {
                _utcNow += delta;
                due = _timers.Where(timer => timer.IsDue(_utcNow)).ToList();
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly object _gate = new();
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _dueAt;
            private bool _disposed;

            public ManualTimer(
                ManualTimeProvider owner,
                TimerCallback callback,
                object? state)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
            }

            public bool IsDue(DateTimeOffset now)
            {
                lock (_gate)
                {
                    return !_disposed && _dueAt is { } due && now >= due;
                }
            }

            public void Fire()
            {
                lock (_gate)
                {
                    if (_disposed || _dueAt is null)
                    {
                        return;
                    }

                    _dueAt = null;
                }

                _callback(_state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var now = _owner.GetUtcNow();

                lock (_gate)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _dueAt = dueTime == Timeout.InfiniteTimeSpan
                        ? null
                        : now + dueTime;

                    return true;
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _disposed = true;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class FakeIntegrationEventPublisher : IIntegrationEventPublisher
    {
        private readonly Func<Guid, Task>? _beforePublish;
        private readonly Exception? _failure;
        private readonly Func<Guid, Exception?>? _failureByMessageId;

        public FakeIntegrationEventPublisher(
            Func<Guid, Task>? beforePublish = null,
            Exception? failure = null,
            Func<Guid, Exception?>? failureByMessageId = null)
        {
            _beforePublish = beforePublish;
            _failure = failure;
            _failureByMessageId = failureByMessageId;
        }

        public List<Guid> PublishedMessageIds { get; } = new();

        public async Task PublishAsync(
            Guid messageId,
            string eventType,
            string payload,
            CancellationToken cancellationToken = default)
        {
            if (_beforePublish is not null)
            {
                await _beforePublish(messageId);
            }

            PublishedMessageIds.Add(messageId);

            var failure = _failureByMessageId?.Invoke(messageId) ?? _failure;

            if (failure is not null)
            {
                throw failure;
            }
        }
    }

    private sealed class BlockingIntegrationEventPublisher : IIntegrationEventPublisher
    {
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public List<Guid> PublishedMessageIds { get; } = new();

        public void Release()
        {
            _release.TrySetResult(true);
        }

        public async Task PublishAsync(
            Guid messageId,
            string eventType,
            string payload,
            CancellationToken cancellationToken = default)
        {
            PublishedMessageIds.Add(messageId);
            _started.TrySetResult(true);
            await _release.Task.WaitAsync(cancellationToken);
        }
    }

}

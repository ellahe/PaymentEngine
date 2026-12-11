using PaymentEngine.Application.Abstractions;

namespace PaymentEngine.Application.Tests.Fakes;

internal class FakeUnitOfWork : IUnitOfWork
{
    public int SaveChangesCallCount { get; private set; }
    public int BeginTransactionCallCount { get; private set; }
    public int CommitTransactionCallCount { get; private set; }
    public int RollbackTransactionCallCount { get; private set; }
    public CancellationToken LastCancellationToken { get; private set; }
    public Exception? BeginException { get; set; }
    public Exception? SaveException { get; set; }
    public Exception? CommitException { get; set; }
    public Exception? RollbackException { get; set; }

    public virtual Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        SaveChangesCallCount++;
        LastCancellationToken = cancellationToken;

        if (SaveException is not null)
        {
            throw SaveException;
        }

        return Task.CompletedTask;
    }

    public virtual Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        BeginTransactionCallCount++;
        LastCancellationToken = cancellationToken;

        if (BeginException is not null)
        {
            throw BeginException;
        }

        return Task.CompletedTask;
    }

    public virtual Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        CommitTransactionCallCount++;
        LastCancellationToken = cancellationToken;

        if (CommitException is not null)
        {
            throw CommitException;
        }

        return Task.CompletedTask;
    }

    public virtual Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
    {
        RollbackTransactionCallCount++;
        LastCancellationToken = cancellationToken;

        if (RollbackException is not null)
        {
            throw RollbackException;
        }

        return Task.CompletedTask;
    }
}

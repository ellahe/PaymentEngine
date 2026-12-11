using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Infrastructure.Persistence.Outbox;

namespace PaymentEngine.Infrastructure.Persistence;

public sealed class PaymentEngineDbContext : DbContext, IUnitOfWork
{
    private IDbContextTransaction? _currentTransaction;

    public PaymentEngineDbContext(DbContextOptions<PaymentEngineDbContext> options)
        : base(options)
    {
    }

    public DbSet<PaymentAccount> PaymentAccounts => Set<PaymentAccount>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    async Task IUnitOfWork.SaveChangesAsync(CancellationToken cancellationToken)
    {
        await base.SaveChangesAsync(cancellationToken);
    }

    async Task IUnitOfWork.BeginTransactionAsync(CancellationToken cancellationToken)
    {
        if (_currentTransaction is not null)
        {
            throw new InvalidOperationException("A transaction is already active.");
        }

        _currentTransaction = await Database.BeginTransactionAsync(cancellationToken);
    }

    async Task IUnitOfWork.CommitTransactionAsync(CancellationToken cancellationToken)
    {
        if (_currentTransaction is null)
        {
            throw new InvalidOperationException("No active transaction to commit.");
        }

        var transaction = _currentTransaction;

        await transaction.CommitAsync(cancellationToken);

        _currentTransaction = null;
        await transaction.DisposeAsync();
    }

    async Task IUnitOfWork.RollbackTransactionAsync(CancellationToken cancellationToken)
    {
        if (_currentTransaction is null)
        {
            throw new InvalidOperationException("No active transaction to roll back.");
        }

        try
        {
            await _currentTransaction.RollbackAsync(cancellationToken);
        }
        finally
        {
            await _currentTransaction.DisposeAsync();
            _currentTransaction = null;
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PaymentEngineDbContext).Assembly);
    }
}

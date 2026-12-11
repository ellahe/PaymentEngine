using Microsoft.EntityFrameworkCore;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Infrastructure.Persistence;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class UnitOfWorkTransactionTests : IClassFixture<SqlServerFixture>
{
    private readonly SqlServerFixture _fixture;

    public UnitOfWorkTransactionTests(SqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task BeginCommitAndRollback_ManageTransactionLifecycleSafely()
    {
        var committedId = PaymentAccountId.New();
        var rolledBackId = PaymentAccountId.New();

        await using (var commitContext = _fixture.CreateDbContext())
        {
            IUnitOfWork unitOfWork = commitContext;

            await unitOfWork.BeginTransactionAsync();

            var account = PaymentAccount.Create(committedId);
            account.Credit(10m);
            commitContext.PaymentAccounts.Add(account);
            await unitOfWork.SaveChangesAsync();
            await unitOfWork.CommitTransactionAsync();
        }

        await using (var rollbackContext = _fixture.CreateDbContext())
        {
            IUnitOfWork unitOfWork = rollbackContext;

            await unitOfWork.BeginTransactionAsync();

            var account = PaymentAccount.Create(rolledBackId);
            account.Credit(20m);
            rollbackContext.PaymentAccounts.Add(account);
            await unitOfWork.SaveChangesAsync();
            await unitOfWork.RollbackTransactionAsync();
        }

        await using (var verificationContext = _fixture.CreateDbContext())
        {
            var committed = await verificationContext.PaymentAccounts.SingleOrDefaultAsync(x => x.Id == committedId);
            var rolledBack = await verificationContext.PaymentAccounts.SingleOrDefaultAsync(x => x.Id == rolledBackId);

            Assert.NotNull(committed);
            Assert.Equal(10m, committed.Balance);
            Assert.Null(rolledBack);
        }
    }

    [Fact]
    public async Task TransactionGuards_PreventInvalidLifecycleOperations()
    {
        await using var context = _fixture.CreateDbContext();
        IUnitOfWork unitOfWork = context;

        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.CommitTransactionAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.RollbackTransactionAsync());

        await unitOfWork.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.BeginTransactionAsync());

        await unitOfWork.RollbackTransactionAsync();

        // After rollback, a new transaction can be started (reference was cleared).
        await unitOfWork.BeginTransactionAsync();
        await unitOfWork.CommitTransactionAsync();
    }
}

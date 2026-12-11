using MediatR;
using PaymentEngine.Application.Behaviors;
using PaymentEngine.Application.Tests.Fakes;
using PaymentEngine.Application.Transfers.Commands;

namespace PaymentEngine.Application.Tests;

public class TransactionBehaviorTests
{
    [Fact]
    public async Task Handle_TransactionalCommand_BeginsExecutesSavesAndCommitsInOrder()
    {
        var unitOfWork = new TrackingUnitOfWork();
        var behavior = new TransactionBehavior<TransferMoneyCommand, Unit>(unitOfWork);
        var command = new TransferMoneyCommand(Guid.NewGuid(), Guid.NewGuid(), 10m);
        using var cts = new CancellationTokenSource();
        var handlerCalled = false;

        var result = await behavior.Handle(command, _ =>
        {
            handlerCalled = true;
            unitOfWork.Events.Add("handler");
            return Task.FromResult(Unit.Value);
        }, cts.Token);

        Assert.Equal(Unit.Value, result);
        Assert.True(handlerCalled);
        Assert.Equal(new[] { "begin", "handler", "save", "commit" }, unitOfWork.Events);
        Assert.Equal(1, unitOfWork.BeginTransactionCallCount);
        Assert.Equal(1, unitOfWork.SaveChangesCallCount);
        Assert.Equal(1, unitOfWork.CommitTransactionCallCount);
        Assert.Equal(0, unitOfWork.RollbackTransactionCallCount);
        Assert.Equal(cts.Token, unitOfWork.LastCancellationToken);
    }

    [Fact]
    public async Task Handle_WhenHandlerFails_RollsBackAndDoesNotSave_PreservesOriginalException()
    {
        var unitOfWork = new TrackingUnitOfWork();
        var behavior = new TransactionBehavior<TransferMoneyCommand, Unit>(unitOfWork);
        var command = new TransferMoneyCommand(Guid.NewGuid(), Guid.NewGuid(), 10m);
        var original = new InvalidOperationException("handler failed");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            behavior.Handle(command, _ =>
            {
                unitOfWork.Events.Add("handler");
                throw original;
            }, CancellationToken.None));

        Assert.Same(original, exception);
        Assert.Equal(new[] { "begin", "handler", "rollback" }, unitOfWork.Events);
        Assert.Equal(0, unitOfWork.SaveChangesCallCount);
        Assert.Equal(0, unitOfWork.CommitTransactionCallCount);
        Assert.Equal(1, unitOfWork.RollbackTransactionCallCount);
    }

    [Fact]
    public async Task Handle_WhenSaveFails_RollsBack()
    {
        var unitOfWork = new TrackingUnitOfWork
        {
            SaveException = new InvalidOperationException("save failed")
        };
        var behavior = new TransactionBehavior<TransferMoneyCommand, Unit>(unitOfWork);
        var command = new TransferMoneyCommand(Guid.NewGuid(), Guid.NewGuid(), 10m);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            behavior.Handle(command, _ =>
            {
                unitOfWork.Events.Add("handler");
                return Task.FromResult(Unit.Value);
            }, CancellationToken.None));

        Assert.Equal("save failed", exception.Message);
        Assert.Equal(new[] { "begin", "handler", "save", "rollback" }, unitOfWork.Events);
        Assert.Equal(1, unitOfWork.SaveChangesCallCount);
        Assert.Equal(0, unitOfWork.CommitTransactionCallCount);
        Assert.Equal(1, unitOfWork.RollbackTransactionCallCount);
    }

    [Fact]
    public async Task Handle_NonTransactionalRequest_DoesNotUseTransactionOrSave()
    {
        var unitOfWork = new TrackingUnitOfWork();
        var behavior = new TransactionBehavior<NonTransactionalQuery, string>(unitOfWork);
        var request = new NonTransactionalQuery();
        var handlerCalled = false;

        var result = await behavior.Handle(request, _ =>
        {
            handlerCalled = true;
            unitOfWork.Events.Add("handler");
            return Task.FromResult("ok");
        }, CancellationToken.None);

        Assert.True(handlerCalled);
        Assert.Equal("ok", result);
        Assert.Equal(new[] { "handler" }, unitOfWork.Events);
        Assert.Equal(0, unitOfWork.BeginTransactionCallCount);
        Assert.Equal(0, unitOfWork.SaveChangesCallCount);
        Assert.Equal(0, unitOfWork.CommitTransactionCallCount);
        Assert.Equal(0, unitOfWork.RollbackTransactionCallCount);
    }

    [Fact]
    public async Task Handle_WhenBeginTransactionFails_DoesNotExecuteHandler()
    {
        var unitOfWork = new TrackingUnitOfWork
        {
            BeginException = new InvalidOperationException("begin failed")
        };
        var behavior = new TransactionBehavior<TransferMoneyCommand, Unit>(unitOfWork);
        var command = new TransferMoneyCommand(Guid.NewGuid(), Guid.NewGuid(), 10m);
        var handlerCalled = false;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            behavior.Handle(command, _ =>
            {
                handlerCalled = true;
                unitOfWork.Events.Add("handler");
                return Task.FromResult(Unit.Value);
            }, CancellationToken.None));

        Assert.False(handlerCalled);
        Assert.Equal("begin failed", exception.Message);
        Assert.Equal(new[] { "begin" }, unitOfWork.Events);
        Assert.Equal(0, unitOfWork.SaveChangesCallCount);
        Assert.Equal(0, unitOfWork.CommitTransactionCallCount);
        Assert.Equal(0, unitOfWork.RollbackTransactionCallCount);
    }

    [Fact]
    public async Task Handle_WhenRollbackFails_PreservesOriginalAndRollbackExceptions()
    {
        var original = new InvalidOperationException("handler failed");
        var rollback = new InvalidOperationException("rollback failed");
        var unitOfWork = new TrackingUnitOfWork
        {
            RollbackException = rollback
        };
        var behavior = new TransactionBehavior<TransferMoneyCommand, Unit>(unitOfWork);
        var command = new TransferMoneyCommand(Guid.NewGuid(), Guid.NewGuid(), 10m);

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            behavior.Handle(command, _ =>
            {
                unitOfWork.Events.Add("handler");
                throw original;
            }, CancellationToken.None));

        Assert.Same(original, exception.InnerExceptions[0]);
        Assert.Same(rollback, exception.InnerExceptions[1]);
        Assert.Equal(new[] { "begin", "handler", "rollback" }, unitOfWork.Events);
        Assert.Equal(0, unitOfWork.CommitTransactionCallCount);
    }

    private sealed record NonTransactionalQuery : IRequest<string>;

    private sealed class TrackingUnitOfWork : FakeUnitOfWork
    {
        public List<string> Events { get; } = new();

        public override Task BeginTransactionAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("begin");
            return base.BeginTransactionAsync(cancellationToken);
        }

        public override Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("save");
            return base.SaveChangesAsync(cancellationToken);
        }

        public override Task CommitTransactionAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("commit");
            return base.CommitTransactionAsync(cancellationToken);
        }

        public override Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("rollback");
            return base.RollbackTransactionAsync(cancellationToken);
        }
    }
}

using PaymentEngine.Application.Exceptions;
using PaymentEngine.Application.Tests.Fakes;
using PaymentEngine.Application.Transfers.Commands;
using PaymentEngine.Application.Transfers.Events;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Domain.Exceptions;
using PaymentEngine.Domain.Services;

namespace PaymentEngine.Application.Tests;

public class TransferMoneyCommandHandlerTests
{
    [Fact]
    public async Task Handle_WhenTransferSucceeds_UpdatesBalances()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        destination.Credit(25m);

        var repository = new FakePaymentAccountRepository();
        repository.Add(source);
        repository.Add(destination);
        var outboxWriter = new FakeOutboxWriter();
        var handler = new TransferMoneyCommandHandler(repository, new MoneyTransferService(), outboxWriter);
        var command = new TransferMoneyCommand(source.Id.Value, destination.Id.Value, 40m);
        using var cts = new CancellationTokenSource();

        await handler.Handle(command, cts.Token);

        Assert.Equal(60m, source.Balance);
        Assert.Equal(65m, destination.Balance);
        Assert.Equal(cts.Token, repository.LastCancellationToken);
        Assert.Equal(new[] { source.Id, destination.Id }, repository.RequestedIds);

        var message = Assert.Single(outboxWriter.Messages);
        Assert.Equal(TransferEventTypes.TransferCompleted, message.EventType);
        var integrationEvent = Assert.IsType<TransferCompletedIntegrationEvent>(message.IntegrationEvent);
        Assert.Equal(source.Id.Value, integrationEvent.SourceAccountId);
        Assert.Equal(destination.Id.Value, integrationEvent.DestinationAccountId);
        Assert.Equal(40m, integrationEvent.Amount);
    }

    [Fact]
    public async Task Handle_WhenSourceAccountNotFound_Throws()
    {
        var sourceId = PaymentAccountId.New();
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        var repository = new FakePaymentAccountRepository();
        repository.Add(destination);
        var outboxWriter = new FakeOutboxWriter();
        var handler = new TransferMoneyCommandHandler(repository, new MoneyTransferService(), outboxWriter);
        var command = new TransferMoneyCommand(sourceId.Value, destination.Id.Value, 10m);

        var exception = await Assert.ThrowsAsync<AccountNotFoundException>(() => handler.Handle(command, CancellationToken.None));

        Assert.Equal(sourceId, exception.AccountId);
        Assert.Equal(new[] { sourceId }, repository.RequestedIds);
        Assert.Empty(outboxWriter.Messages);
    }

    [Fact]
    public async Task Handle_WhenDestinationAccountNotFound_Throws()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        var destinationId = PaymentAccountId.New();
        var repository = new FakePaymentAccountRepository();
        repository.Add(source);
        var outboxWriter = new FakeOutboxWriter();
        var handler = new TransferMoneyCommandHandler(repository, new MoneyTransferService(), outboxWriter);
        var command = new TransferMoneyCommand(source.Id.Value, destinationId.Value, 10m);

        var exception = await Assert.ThrowsAsync<AccountNotFoundException>(() => handler.Handle(command, CancellationToken.None));

        Assert.Equal(destinationId, exception.AccountId);
        Assert.Equal(100m, source.Balance);
        Assert.Equal(new[] { source.Id, destinationId }, repository.RequestedIds);
        Assert.Empty(outboxWriter.Messages);
    }

    [Fact]
    public async Task Handle_WhenDomainRuleFails_PropagatesException()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(50m);
        destination.Credit(20m);

        var repository = new FakePaymentAccountRepository();
        repository.Add(source);
        repository.Add(destination);
        var outboxWriter = new FakeOutboxWriter();
        var handler = new TransferMoneyCommandHandler(repository, new MoneyTransferService(), outboxWriter);
        var command = new TransferMoneyCommand(source.Id.Value, destination.Id.Value, 75m);

        var exception = await Assert.ThrowsAsync<InsufficientFundsException>(() => handler.Handle(command, CancellationToken.None));

        Assert.Equal(50m, exception.Balance);
        Assert.Equal(75m, exception.Amount);
        Assert.Equal(50m, source.Balance);
        Assert.Equal(20m, destination.Balance);
        Assert.Empty(outboxWriter.Messages);
    }

    [Fact]
    public async Task Handle_WhenTransferFails_DoesNotEnqueueEvent()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(10m);

        var repository = new FakePaymentAccountRepository();
        repository.Add(source);
        repository.Add(destination);
        var outboxWriter = new FakeOutboxWriter();
        var handler = new TransferMoneyCommandHandler(repository, new MoneyTransferService(), outboxWriter);
        var command = new TransferMoneyCommand(source.Id.Value, destination.Id.Value, 20m);

        await Assert.ThrowsAsync<InsufficientFundsException>(() => handler.Handle(command, CancellationToken.None));

        Assert.Equal(10m, source.Balance);
        Assert.Equal(0m, destination.Balance);
        Assert.Empty(outboxWriter.Messages);
    }

    [Fact]
    public async Task Handle_WhenTransferSucceeds_UpdatesBothAccounts()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);

        var repository = new FakePaymentAccountRepository();
        repository.Add(source);
        repository.Add(destination);
        var outboxWriter = new FakeOutboxWriter();
        var handler = new TransferMoneyCommandHandler(repository, new MoneyTransferService(), outboxWriter);
        var command = new TransferMoneyCommand(source.Id.Value, destination.Id.Value, 40m);

        await handler.Handle(command, CancellationToken.None);

        Assert.Equal(60m, source.Balance);
        Assert.Equal(40m, destination.Balance);
    }
}

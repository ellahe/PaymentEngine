using PaymentEngine.Domain.Accounts;
using PaymentEngine.Domain.Exceptions;
using PaymentEngine.Domain.Services;

namespace PaymentEngine.Domain.Tests;

public class MoneyTransferServiceTests
{
    [Fact]
    public void Transfer_WithValidAccountsAndAmount_UpdatesBothBalances()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        destination.Credit(25m);
        var service = new MoneyTransferService();

        service.Transfer(source, destination, 40m);

        Assert.Equal(60m, source.Balance);
        Assert.Equal(65m, destination.Balance);
    }

    [Fact]
    public void Transfer_BetweenSameAccountInstance_IsRejected()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());
        account.Credit(100m);
        var service = new MoneyTransferService();

        var exception = Assert.Throws<SameAccountTransferException>(() => service.Transfer(account, account, 10m));

        Assert.Equal(account.Id, exception.AccountId);
        Assert.Equal(100m, account.Balance);
    }

    [Fact]
    public void Transfer_BetweenDifferentInstancesWithSameAccountId_IsRejected()
    {
        var accountId = PaymentAccountId.New();
        var source = PaymentAccount.Create(accountId);
        var destination = PaymentAccount.Create(accountId);
        source.Credit(100m);
        destination.Credit(50m);
        var service = new MoneyTransferService();

        var exception = Assert.Throws<SameAccountTransferException>(() => service.Transfer(source, destination, 10m));

        Assert.Equal(accountId, exception.AccountId);
        Assert.Equal(100m, source.Balance);
        Assert.Equal(50m, destination.Balance);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-25.50)]
    public void Transfer_WithNonPositiveAmount_IsRejected(decimal amount)
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        var service = new MoneyTransferService();

        var exception = Assert.Throws<NonPositiveTransactionAmountException>(() => service.Transfer(source, destination, amount));

        Assert.Equal("Transfer", exception.Operation);
        Assert.Equal(amount, exception.Amount);
        Assert.Equal(100m, source.Balance);
        Assert.Equal(0m, destination.Balance);
    }

    [Theory]
    [InlineData(10.005)]
    [InlineData(0.001)]
    public void Transfer_WithMoreThanTwoDecimalPlaces_IsRejectedAndLeavesBalancesUnchanged(decimal amount)
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        var service = new MoneyTransferService();

        var exception = Assert.Throws<InvalidTransactionAmountPrecisionException>(
            () => service.Transfer(source, destination, amount));

        Assert.Equal(amount, exception.Amount);
        Assert.Equal(100m, source.Balance);
        Assert.Equal(0m, destination.Balance);
    }

    [Fact]
    public void Transfer_WithInsufficientFunds_IsRejected()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(50m);
        var service = new MoneyTransferService();

        var exception = Assert.Throws<InsufficientFundsException>(() => service.Transfer(source, destination, 75m));

        Assert.Equal(50m, exception.Balance);
        Assert.Equal(75m, exception.Amount);
        Assert.Equal(50m, source.Balance);
        Assert.Equal(0m, destination.Balance);
    }

    [Fact]
    public void Transfer_WhenDestinationBalanceWouldOverflow_IsRejectedAndLeavesBalancesUnchanged()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        destination.Credit(decimal.MaxValue - 10m);
        var service = new MoneyTransferService();

        var exception = Assert.Throws<BalanceOverflowException>(() => service.Transfer(source, destination, 20m));

        Assert.Equal(destination.Id, exception.AccountId);
        Assert.Equal(decimal.MaxValue - 10m, exception.CurrentBalance);
        Assert.Equal(20m, exception.Amount);
        Assert.Equal(100m, source.Balance);
        Assert.Equal(decimal.MaxValue - 10m, destination.Balance);
    }

    [Fact]
    public void Transfer_WhenDestinationReachesDecimalMaxValue_Succeeds()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(10m);
        destination.Credit(decimal.MaxValue - 10m);
        var service = new MoneyTransferService();

        service.Transfer(source, destination, 10m);

        Assert.Equal(0m, source.Balance);
        Assert.Equal(decimal.MaxValue, destination.Balance);
    }

    [Fact]
    public void Transfer_WhenRejected_LeavesBothBalancesUnchanged()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        destination.Credit(20m);
        var service = new MoneyTransferService();

        Assert.Throws<NonPositiveTransactionAmountException>(() => service.Transfer(source, destination, 0m));
        Assert.Throws<InsufficientFundsException>(() => service.Transfer(source, destination, 150m));
        Assert.Throws<SameAccountTransferException>(() => service.Transfer(source, source, 10m));

        var otherDestination = PaymentAccount.Create(source.Id);
        otherDestination.Credit(20m);
        Assert.Throws<SameAccountTransferException>(() => service.Transfer(source, otherDestination, 10m));

        Assert.Equal(100m, source.Balance);
        Assert.Equal(20m, destination.Balance);
        Assert.Equal(20m, otherDestination.Balance);
    }
}

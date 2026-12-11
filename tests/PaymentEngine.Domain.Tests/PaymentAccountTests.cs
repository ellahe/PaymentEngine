using PaymentEngine.Domain.Accounts;
using PaymentEngine.Domain.Exceptions;

namespace PaymentEngine.Domain.Tests;

public class PaymentAccountTests
{
    [Fact]
    public void Create_WithValidId_CreatesAccount()
    {
        var id = PaymentAccountId.New();

        var account = PaymentAccount.Create(id);

        Assert.Equal(id, account.Id);
    }

    [Fact]
    public void Create_WithDefaultId_ThrowsInvalidPaymentAccountIdException()
    {
        var id = default(PaymentAccountId);

        Assert.Throws<InvalidPaymentAccountIdException>(() => PaymentAccount.Create(id));
    }

    [Fact]
    public void Create_WithEmptyGuidIdValue_ThrowsInvalidPaymentAccountIdException()
    {
        var id = PaymentAccountId.FromGuid(Guid.NewGuid());
        // A default/empty id can bypass constructor validation; Create must still reject it.
        var emptyId = default(PaymentAccountId);

        Assert.True(emptyId.Value == Guid.Empty);
        Assert.Throws<InvalidPaymentAccountIdException>(() => PaymentAccount.Create(emptyId));
        Assert.NotEqual(Guid.Empty, id.Value);
    }

    [Fact]
    public void Create_WithValidId_InitialBalanceIsZero()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());

        Assert.Equal(0m, account.Balance);
    }

    [Fact]
    public void Debit_WithValidAmount_ReducesBalance()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());
        account.Credit(100m);

        account.Debit(40m);

        Assert.Equal(60m, account.Balance);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-25.50)]
    public void Debit_WithZeroOrNegativeAmount_ThrowsNonPositiveTransactionAmountException(decimal amount)
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());
        account.Credit(100m);

        var exception = Assert.Throws<NonPositiveTransactionAmountException>(() => account.Debit(amount));

        Assert.Equal("Debit", exception.Operation);
        Assert.Equal(amount, exception.Amount);
        Assert.Equal(100m, account.Balance);
    }

    [Fact]
    public void Debit_WithAmountGreaterThanBalance_ThrowsInsufficientFundsException()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());
        account.Credit(50m);

        var exception = Assert.Throws<InsufficientFundsException>(() => account.Debit(75m));

        Assert.Equal(50m, exception.Balance);
        Assert.Equal(75m, exception.Amount);
        Assert.Equal(50m, account.Balance);
    }

    [Fact]
    public void Debit_WithAmountEqualToBalance_SucceedsAndLeavesZeroBalance()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());
        account.Credit(50m);

        account.Debit(50m);

        Assert.Equal(0m, account.Balance);
    }

    [Fact]
    public void Credit_WithValidAmount_IncreasesBalance()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());

        account.Credit(25.75m);

        Assert.Equal(25.75m, account.Balance);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-10.25)]
    public void Credit_WithZeroOrNegativeAmount_ThrowsNonPositiveTransactionAmountException(decimal amount)
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());

        var exception = Assert.Throws<NonPositiveTransactionAmountException>(() => account.Credit(amount));

        Assert.Equal("Credit", exception.Operation);
        Assert.Equal(amount, exception.Amount);
        Assert.Equal(0m, account.Balance);
    }

    [Fact]
    public void Operations_WhenRejected_LeaveBalanceUnchanged()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());
        account.Credit(100m);

        Assert.Throws<NonPositiveTransactionAmountException>(() => account.Credit(-5m));
        Assert.Throws<NonPositiveTransactionAmountException>(() => account.Debit(0m));
        Assert.Throws<InsufficientFundsException>(() => account.Debit(150m));

        Assert.Equal(100m, account.Balance);
    }

    [Fact]
    public void Credit_AcceptsPositiveDecimalValuesWithoutScaleRestriction()
    {
        var account = PaymentAccount.Create(PaymentAccountId.New());

        account.Credit(0.12345m);

        Assert.Equal(0.12345m, account.Balance);
    }
}

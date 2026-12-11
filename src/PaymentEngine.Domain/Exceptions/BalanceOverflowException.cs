using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Domain.Exceptions;

public sealed class BalanceOverflowException : DomainException
{
    public BalanceOverflowException(PaymentAccountId accountId, decimal currentBalance, decimal amount)
        : base($"Credit would overflow the account balance. Account ID: {accountId.Value}. Current balance: {currentBalance}. Attempted credit: {amount}.")
    {
        AccountId = accountId;
        CurrentBalance = currentBalance;
        Amount = amount;
    }

    public PaymentAccountId AccountId { get; }

    public decimal CurrentBalance { get; }

    public decimal Amount { get; }
}

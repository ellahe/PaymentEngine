namespace PaymentEngine.Domain.Exceptions;

public sealed class InsufficientFundsException : DomainException
{
    public InsufficientFundsException(decimal balance, decimal amount)
        : base($"Insufficient funds. Available balance: {balance}. Attempted debit: {amount}.")
    {
        Balance = balance;
        Amount = amount;
    }

    public decimal Balance { get; }

    public decimal Amount { get; }
}

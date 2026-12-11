namespace PaymentEngine.Domain.Exceptions;

public sealed class NonPositiveTransactionAmountException : DomainException
{
    public NonPositiveTransactionAmountException(string operation, decimal amount)
        : base($"{operation} amount must be greater than zero. Provided: {amount}.")
    {
        Operation = operation;
        Amount = amount;
    }

    public string Operation { get; }

    public decimal Amount { get; }
}

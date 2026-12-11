namespace PaymentEngine.Domain.Exceptions;

public sealed class InvalidTransactionAmountPrecisionException : DomainException
{
    public InvalidTransactionAmountPrecisionException(decimal amount)
        : base($"Transfer amount must have at most two decimal places. Provided: {amount}.")
    {
        Amount = amount;
    }

    public decimal Amount { get; }
}

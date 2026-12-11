namespace PaymentEngine.Domain.Exceptions;

public sealed class InvalidPaymentAccountIdException : DomainException
{
    public InvalidPaymentAccountIdException()
        : base("Payment account ID must not be empty.")
    {
    }
}

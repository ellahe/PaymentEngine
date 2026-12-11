using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Domain.Exceptions;

public sealed class SameAccountTransferException : DomainException
{
    public SameAccountTransferException(PaymentAccountId accountId)
        : base($"Cannot transfer money to the same account. Account ID: {accountId.Value}.")
    {
        AccountId = accountId;
    }

    public PaymentAccountId AccountId { get; }
}

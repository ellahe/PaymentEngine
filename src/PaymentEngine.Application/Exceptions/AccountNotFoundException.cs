using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Application.Exceptions;

public sealed class AccountNotFoundException : Exception
{
    public AccountNotFoundException(PaymentAccountId accountId)
        : base($"Payment account was not found. Account ID: {accountId.Value}.")
    {
        AccountId = accountId;
    }

    public PaymentAccountId AccountId { get; }
}

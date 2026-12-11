using PaymentEngine.Domain.Exceptions;

namespace PaymentEngine.Domain.Accounts;

public sealed class PaymentAccount
{
    private PaymentAccount(PaymentAccountId id)
    {
        Id = id;
        Balance = 0m;
    }

    public PaymentAccountId Id { get; }

    public decimal Balance { get; private set; }

    public static PaymentAccount Create(PaymentAccountId id)
    {
        if (id.Value == Guid.Empty)
        {
            throw new InvalidPaymentAccountIdException();
        }

        return new PaymentAccount(id);
    }

    public void Debit(decimal amount)
    {
        EnsurePositiveAmount("Debit", amount);

        if (amount > Balance)
        {
            throw new InsufficientFundsException(Balance, amount);
        }

        Balance -= amount;
    }

    public void Credit(decimal amount)
    {
        EnsurePositiveAmount("Credit", amount);

        Balance += amount;
    }

    private static void EnsurePositiveAmount(string operation, decimal amount)
    {
        if (amount <= 0m)
        {
            throw new NonPositiveTransactionAmountException(operation, amount);
        }
    }
}

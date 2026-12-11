using PaymentEngine.Domain.Accounts;
using PaymentEngine.Domain.Exceptions;

namespace PaymentEngine.Domain.Services;

public sealed class MoneyTransferService
{
    public void Transfer(PaymentAccount source, PaymentAccount destination, decimal amount)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        if (source.Id == destination.Id)
        {
            throw new SameAccountTransferException(source.Id);
        }

        if (amount <= 0m)
        {
            throw new NonPositiveTransactionAmountException("Transfer", amount);
        }

        // Balances are stored as decimal(18,2). An amount with more precision would be rounded
        // independently for the debit and the credit, which can create or destroy money.
        if (amount != decimal.Round(amount, 2, MidpointRounding.ToEven))
        {
            throw new InvalidTransactionAmountPrecisionException(amount);
        }

        if (amount > source.Balance)
        {
            throw new InsufficientFundsException(source.Balance, amount);
        }

        //// Prevent decimal overflow before crediting the destination account.
        if (amount > decimal.MaxValue - destination.Balance)
        {
            throw new BalanceOverflowException(destination.Id, destination.Balance, amount);
        }

        source.Debit(amount);
        destination.Credit(amount);
    }
}

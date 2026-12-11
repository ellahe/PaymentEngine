using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Application.Abstractions;

public interface IPaymentAccountRepository
{
    Task<PaymentAccount?> GetByIdAsync(PaymentAccountId id, CancellationToken cancellationToken = default);
}

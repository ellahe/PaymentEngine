using Microsoft.EntityFrameworkCore;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Infrastructure.Persistence.Repositories;

public sealed class PaymentAccountRepository : IPaymentAccountRepository
{
    private readonly PaymentEngineDbContext _dbContext;

    public PaymentAccountRepository(PaymentEngineDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<PaymentAccount?> GetByIdAsync(PaymentAccountId id, CancellationToken cancellationToken = default)
    {
        return await _dbContext.PaymentAccounts
            .SingleOrDefaultAsync(account => account.Id == id, cancellationToken);
    }
}

using PaymentEngine.Application.Abstractions;
using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Application.Tests.Fakes;

internal sealed class FakePaymentAccountRepository : IPaymentAccountRepository
{
    private readonly Dictionary<Guid, PaymentAccount> _accounts = new();

    public PaymentAccountId? LastRequestedId { get; private set; }
    public CancellationToken LastCancellationToken { get; private set; }
    public List<PaymentAccountId> RequestedIds { get; } = new();

    public void Add(PaymentAccount account)
    {
        _accounts[account.Id.Value] = account;
    }

    public Task<PaymentAccount?> GetByIdAsync(PaymentAccountId id, CancellationToken cancellationToken = default)
    {
        LastRequestedId = id;
        LastCancellationToken = cancellationToken;
        RequestedIds.Add(id);

        _accounts.TryGetValue(id.Value, out var account);
        return Task.FromResult(account);
    }
}

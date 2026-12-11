using Microsoft.EntityFrameworkCore;
using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class PaymentAccountConcurrencyTests : IClassFixture<SqlServerFixture>
{
    private readonly SqlServerFixture _fixture;

    public PaymentAccountConcurrencyTests(SqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task SaveChanges_WhenSameAccountIsDebitedConcurrently_ThrowsDbUpdateConcurrencyExceptionAndPreservesCommittedBalance()
    {
        var accountId = PaymentAccountId.New();

        await using (var seedContext = _fixture.CreateDbContext())
        {
            var account = PaymentAccount.Create(accountId);
            account.Credit(1000m);

            seedContext.PaymentAccounts.Add(account);
            await seedContext.SaveChangesAsync();
        }

        await using var context1 = _fixture.CreateDbContext();
        await using var context2 = _fixture.CreateDbContext();

        var accountFromContext1 = await context1.PaymentAccounts.SingleAsync(x => x.Id == accountId);
        var accountFromContext2 = await context2.PaymentAccounts.SingleAsync(x => x.Id == accountId);

        var context1RowVersion = context1.Entry(accountFromContext1).Property<byte[]>("RowVersion").OriginalValue;
        var context2RowVersion = context2.Entry(accountFromContext2).Property<byte[]>("RowVersion").OriginalValue;

        Assert.NotNull(context1RowVersion);
        Assert.Equal(context1RowVersion, context2RowVersion);

        accountFromContext1.Debit(800m);
        await context1.SaveChangesAsync();

        accountFromContext2.Debit(700m);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context2.SaveChangesAsync());

        await using var verificationContext = _fixture.CreateDbContext();
        var reloadedAccount = await verificationContext.PaymentAccounts.AsNoTracking().SingleAsync(x => x.Id == accountId);

        Assert.Equal(200m, reloadedAccount.Balance);
        Assert.True(reloadedAccount.Balance >= 0m);
    }
}

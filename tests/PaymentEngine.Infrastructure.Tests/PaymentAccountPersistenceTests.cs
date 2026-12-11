using Microsoft.EntityFrameworkCore;
using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class PaymentAccountPersistenceTests : IClassFixture<SqlServerFixture>
{
    private readonly SqlServerFixture _fixture;

    public PaymentAccountPersistenceTests(SqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task SaveAndReload_PersistsPaymentAccountAndRestoresValues()
    {
        var id = PaymentAccountId.New();
        var account = PaymentAccount.Create(id);
        account.Credit(123.45m);

        await using (var writeContext = _fixture.CreateDbContext())
        {
            writeContext.PaymentAccounts.Add(account);
            await writeContext.SaveChangesAsync();
        }

        await using var readContext = _fixture.CreateDbContext();
        readContext.ChangeTracker.Clear();

        var reloaded = await readContext.PaymentAccounts.SingleOrDefaultAsync(x => x.Id == id);

        Assert.NotNull(reloaded);
        Assert.Equal(id, reloaded.Id);
        Assert.Equal(123.45m, reloaded.Balance);
    }

    [Fact]
    public async Task EfCore_CanMaterializePaymentAccount_UsingExistingPrivateConstructor()
    {
        var id = PaymentAccountId.New();
        var original = PaymentAccount.Create(id);
        original.Credit(10m);
        original.Debit(4m);

        await using (var writeContext = _fixture.CreateDbContext())
        {
            writeContext.PaymentAccounts.Add(original);
            await writeContext.SaveChangesAsync();
        }

        await using var readContext = _fixture.CreateDbContext();
        readContext.ChangeTracker.Clear();

        var materialized = await readContext.PaymentAccounts.AsNoTracking().SingleAsync(x => x.Id == id);

        // If EF Core could not use the existing private constructor/value mapping, this query would fail at runtime.
        Assert.IsType<PaymentAccount>(materialized);
        Assert.Equal(id, materialized.Id);
        Assert.Equal(6m, materialized.Balance);
    }
}

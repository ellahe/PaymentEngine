using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Infrastructure.Persistence;

namespace PaymentEngine.Api.Tests;

public sealed class TransferEndpointIntegrationTests : IClassFixture<PaymentEngineApiFactory>
{
    private readonly PaymentEngineApiFactory _factory;

    public TransferEndpointIntegrationTests(PaymentEngineApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PostTransfers_WithValidRequest_TransfersMoneyAndReturnsNoContent()
    {
        var sourceId = PaymentAccountId.New();
        var destinationId = PaymentAccountId.New();

        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var sourceAccount = PaymentAccount.Create(sourceId);
            sourceAccount.Credit(1000m);

            var destinationAccount = PaymentAccount.Create(destinationId);
            destinationAccount.Credit(500m);

            dbContext.PaymentAccounts.Add(sourceAccount);
            dbContext.PaymentAccounts.Add(destinationAccount);
            await dbContext.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 200m
        }, idempotencyKey: Guid.NewGuid().ToString("N"));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using (var verificationScope = _factory.Services.CreateScope())
        {
            var dbContext = verificationScope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var reloadedSource = await dbContext.PaymentAccounts.FindAsync(sourceId);
            var reloadedDestination = await dbContext.PaymentAccounts.FindAsync(destinationId);

            Assert.NotNull(reloadedSource);
            Assert.NotNull(reloadedDestination);
            Assert.Equal(800m, reloadedSource.Balance);
            Assert.Equal(700m, reloadedDestination.Balance);
        }
    }

    [Fact]
    public async Task PostTransfers_WhenDestinationAccountDoesNotExist_ReturnsNotFoundAndDoesNotChangeSourceBalance()
    {
        var sourceId = PaymentAccountId.New();
        var missingDestinationId = PaymentAccountId.New();

        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var sourceAccount = PaymentAccount.Create(sourceId);
            sourceAccount.Credit(1000m);

            dbContext.PaymentAccounts.Add(sourceAccount);
            await dbContext.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = missingDestinationId.Value,
            amount = 200m
        }, idempotencyKey: Guid.NewGuid().ToString("N"));

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Account not found", problemDetails.Title);

        using (var verificationScope = _factory.Services.CreateScope())
        {
            var dbContext = verificationScope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var reloadedSource = await dbContext.PaymentAccounts.FindAsync(sourceId);

            Assert.NotNull(reloadedSource);
            Assert.Equal(1000m, reloadedSource.Balance);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public async Task PostTransfers_WithInvalidAmount_ReturnsBadRequestAndDoesNotChangeBalances(decimal amount)
    {
        var sourceId = PaymentAccountId.New();
        var destinationId = PaymentAccountId.New();

        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var sourceAccount = PaymentAccount.Create(sourceId);
            sourceAccount.Credit(1000m);

            var destinationAccount = PaymentAccount.Create(destinationId);
            destinationAccount.Credit(500m);

            dbContext.PaymentAccounts.Add(sourceAccount);
            dbContext.PaymentAccounts.Add(destinationAccount);
            await dbContext.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount
        }, idempotencyKey: Guid.NewGuid().ToString("N"));

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid transfer amount", problemDetails.Title);

        using (var verificationScope = _factory.Services.CreateScope())
        {
            var dbContext = verificationScope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var reloadedSource = await dbContext.PaymentAccounts.FindAsync(sourceId);
            var reloadedDestination = await dbContext.PaymentAccounts.FindAsync(destinationId);

            Assert.NotNull(reloadedSource);
            Assert.NotNull(reloadedDestination);
            Assert.Equal(1000m, reloadedSource.Balance);
            Assert.Equal(500m, reloadedDestination.Balance);
        }
    }

    [Fact]
    public async Task PostTransfers_WhenSourceAndDestinationAreSameAccount_ReturnsBadRequestAndDoesNotChangeBalance()
    {
        var accountId = PaymentAccountId.New();

        using (var scope = _factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var account = PaymentAccount.Create(accountId);
            account.Credit(1000m);

            dbContext.PaymentAccounts.Add(account);
            await dbContext.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = accountId.Value,
            destinationAccountId = accountId.Value,
            amount = 200m
        }, idempotencyKey: Guid.NewGuid().ToString("N"));

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid transfer", problemDetails.Title);

        using (var verificationScope = _factory.Services.CreateScope())
        {
            var dbContext = verificationScope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var reloadedAccount = await dbContext.PaymentAccounts.FindAsync(accountId);

            Assert.NotNull(reloadedAccount);
            Assert.Equal(1000m, reloadedAccount.Balance);
        }
    }
}

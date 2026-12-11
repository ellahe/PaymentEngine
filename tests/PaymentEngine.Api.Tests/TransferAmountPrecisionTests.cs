using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Infrastructure.Persistence;

namespace PaymentEngine.Api.Tests;

public sealed class TransferAmountPrecisionTests : IClassFixture<PaymentEngineApiFactory>
{
    private readonly PaymentEngineApiFactory _factory;

    public TransferAmountPrecisionTests(PaymentEngineApiFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData(10.005)]
    [InlineData(0.001)]
    public async Task PostTransfers_WithMoreThanTwoDecimalPlaces_ReturnsBadRequestAndDoesNotChangeBalances(decimal amount)
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        using var client = _factory.CreateClient();

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount
        }, Guid.NewGuid().ToString("N"));

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        var (sourceBalance, destinationBalance) = await ReadBalancesAsync(sourceId, destinationId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid transfer amount", problemDetails.Title);
        Assert.Equal(1000m, sourceBalance);
        Assert.Equal(500m, destinationBalance);
        Assert.Equal(1500m, sourceBalance + destinationBalance);
    }

    [Fact]
    public async Task PostTransfers_WithTwoDecimalPlaces_Executes()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        using var client = _factory.CreateClient();

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 10.25m
        }, Guid.NewGuid().ToString("N"));

        var (sourceBalance, destinationBalance) = await ReadBalancesAsync(sourceId, destinationId);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(989.75m, sourceBalance);
        Assert.Equal(510.25m, destinationBalance);
    }

    private async Task<(PaymentAccountId SourceId, PaymentAccountId DestinationId)> SeedAccountsAsync(
        decimal sourceBalance,
        decimal destinationBalance)
    {
        var sourceId = PaymentAccountId.New();
        var destinationId = PaymentAccountId.New();

        using var scope = _factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

        var source = PaymentAccount.Create(sourceId);
        source.Credit(sourceBalance);
        var destination = PaymentAccount.Create(destinationId);
        destination.Credit(destinationBalance);

        dbContext.PaymentAccounts.AddRange(source, destination);
        await dbContext.SaveChangesAsync();

        return (sourceId, destinationId);
    }

    private async Task<(decimal Source, decimal Destination)> ReadBalancesAsync(
        PaymentAccountId sourceId,
        PaymentAccountId destinationId)
    {
        using var scope = _factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

        var source = await dbContext.PaymentAccounts.AsNoTracking().SingleAsync(x => x.Id == sourceId);
        var destination = await dbContext.PaymentAccounts.AsNoTracking().SingleAsync(x => x.Id == destinationId);

        return (source.Balance, destination.Balance);
    }
}

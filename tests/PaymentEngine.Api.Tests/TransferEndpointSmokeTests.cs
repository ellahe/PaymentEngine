using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Xunit.Abstractions;

namespace PaymentEngine.Api.Tests;

public sealed class TransferEndpointSmokeTests : IClassFixture<PaymentEngineApiFactory>
{
    private readonly PaymentEngineApiFactory _factory;
    private readonly ITestOutputHelper _output;

    public TransferEndpointSmokeTests(PaymentEngineApiFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    [Fact]
    public async Task PostTransfers_WithValidRequestBody_ReturnsAccountNotFoundProblemDetails()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = Guid.NewGuid(),
            destinationAccountId = Guid.NewGuid(),
            amount = 10.00m
        }, idempotencyKey: Guid.NewGuid().ToString("N"));

        var body = await response.Content.ReadAsStringAsync();
        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        _output.WriteLine($"Actual HTTP status code: {(int)response.StatusCode} ({response.StatusCode})");
        _output.WriteLine($"Response body: {body}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Account not found", problemDetails.Title);
    }
}

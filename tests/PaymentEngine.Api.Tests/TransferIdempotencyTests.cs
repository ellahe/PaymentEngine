using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Application.Abstractions.Idempotency;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Infrastructure.Persistence;

namespace PaymentEngine.Api.Tests;

public sealed class TransferIdempotencyTests : IClassFixture<PaymentEngineApiFactory>
{
    private readonly PaymentEngineApiFactory _factory;

    public TransferIdempotencyTests(PaymentEngineApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task PostTransfers_WithoutIdempotencyKey_ReturnsBadRequest()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/transfers", new
        {
            sourceAccountId = Guid.NewGuid(),
            destinationAccountId = Guid.NewGuid(),
            amount = 10m
        });

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid idempotency key", problemDetails.Title);
        Assert.Equal("The Idempotency-Key header is required.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostTransfers_WithTrailingSlashAndNoIdempotencyKey_ReturnsBadRequest()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/transfers/", new
        {
            sourceAccountId = Guid.NewGuid(),
            destinationAccountId = Guid.NewGuid(),
            amount = 10m
        });

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid idempotency key", problemDetails.Title);
        Assert.Equal("The Idempotency-Key header is required.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostTransfers_WithTrailingSlashAndIdempotencyKey_ExecutesOnceAndReplaysOriginalResponse()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        var idempotencyKey = Guid.NewGuid().ToString("N");
        using var client = _factory.CreateClient();

        var request = new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 200m
        };

        var firstResponse = await PostTrailingSlashTransferAsync(client, request, idempotencyKey);
        var secondResponse = await PostTrailingSlashTransferAsync(client, request, idempotencyKey);

        Assert.Equal(HttpStatusCode.NoContent, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, secondResponse.StatusCode);
        Assert.Equal(
            await firstResponse.Content.ReadAsStringAsync(),
            await secondResponse.Content.ReadAsStringAsync());

        await AssertBalancesAsync(sourceId, 800m, destinationId, 700m);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task PostTransfers_WithEmptyOrWhitespaceIdempotencyKey_ReturnsBadRequest(string key)
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/transfers")
        {
            Content = JsonContent.Create(new
            {
                sourceAccountId = Guid.NewGuid(),
                destinationAccountId = Guid.NewGuid(),
                amount = 10m
            })
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

        var response = await client.SendAsync(request);
        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid idempotency key", problemDetails.Title);
    }

    [Fact]
    public async Task PostTransfers_WithMultipleIdempotencyKeyValues_ReturnsBadRequest()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/transfers")
        {
            Content = JsonContent.Create(new
            {
                sourceAccountId = Guid.NewGuid(),
                destinationAccountId = Guid.NewGuid(),
                amount = 10m
            })
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", new[] { "key-1", "key-2" });

        var response = await client.SendAsync(request);
        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid idempotency key", problemDetails.Title);
        Assert.Equal("The Idempotency-Key header must contain exactly one value.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostTransfers_WithOversizedIdempotencyKey_ReturnsBadRequest()
    {
        using var client = _factory.CreateClient();
        var key = new string('a', 129);

        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = Guid.NewGuid(),
            destinationAccountId = Guid.NewGuid(),
            amount = 10m
        }, key);

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid idempotency key", problemDetails.Title);
        Assert.Equal("The Idempotency-Key header must not exceed 128 characters.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostTransfers_WithControlCharacterIdempotencyKey_ReturnsBadRequest()
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/transfers")
        {
            Content = JsonContent.Create(new
            {
                sourceAccountId = Guid.NewGuid(),
                destinationAccountId = Guid.NewGuid(),
                amount = 10m
            })
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", "abc\n123");

        var response = await client.SendAsync(request);
        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Invalid idempotency key", problemDetails.Title);
        Assert.Equal("The Idempotency-Key header must not contain control characters.", problemDetails.Detail);
    }

    [Fact]
    public async Task PostTransfers_SameKeyAndSamePayload_ReplaysOriginalResponseWithoutExecutingTransferTwice()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        var idempotencyKey = Guid.NewGuid().ToString("N");
        using var client = _factory.CreateClient();

        var request = new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 200m
        };

        var firstResponse = await client.PostTransferAsync(request, idempotencyKey);
        var secondResponse = await client.PostTransferAsync(request, idempotencyKey);

        var firstBody = await firstResponse.Content.ReadAsStringAsync();
        var secondBody = await secondResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.NoContent, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, secondResponse.StatusCode);
        Assert.Equal(firstBody, secondBody);

        await AssertBalancesAsync(sourceId, 800m, destinationId, 700m);
    }

    [Fact]
    public async Task PostTransfers_SameKeyAndSamePayloadWithDifferentJsonFormatting_ReplaysWithoutExecutingTransferTwice()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        var idempotencyKey = Guid.NewGuid().ToString("N");
        using var client = _factory.CreateClient();

        var body1 = $"{{\"sourceAccountId\":\"{sourceId.Value}\",\"destinationAccountId\":\"{destinationId.Value}\",\"amount\":200}}";
        var body2 = $@"{{
  ""amount"": 200.0,
  ""destinationAccountId"": ""{destinationId.Value}"",
  ""sourceAccountId"": ""{sourceId.Value}""
}}";

        var firstResponse = await client.PostTransferRawJsonAsync(body1, idempotencyKey);
        var firstResponseBody = await firstResponse.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.NoContent == firstResponse.StatusCode, $"First response was {(int)firstResponse.StatusCode} {firstResponse.StatusCode}. Body: {firstResponseBody}");

        var secondResponse = await client.PostTransferRawJsonAsync(body2, idempotencyKey);
        var secondResponseBody = await secondResponse.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.NoContent == secondResponse.StatusCode, $"Second response was {(int)secondResponse.StatusCode} {secondResponse.StatusCode}. Body: {secondResponseBody}");

        var readResult = await _factory.IdempotencyStore.GetAsync($"idempotency:POST:/api/transfers:{idempotencyKey}");
        Assert.Equal(IdempotencyReadStatus.Found, readResult.Status);
        Assert.NotNull(readResult.Record);
        Assert.Equal(
            IdempotencyTestHelper.ComputeTransferFingerprint(body1),
            readResult.Record!.RequestFingerprint);
        Assert.Equal(
            IdempotencyTestHelper.ComputeTransferFingerprint(body2),
            readResult.Record.RequestFingerprint);

        await AssertBalancesAsync(sourceId, 800m, destinationId, 700m);
    }

    [Fact]
    public async Task PostTransfers_SameKeyAndDifferentPayload_ReturnsConflict()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        var idempotencyKey = Guid.NewGuid().ToString("N");
        using var client = _factory.CreateClient();

        var firstResponse = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 200m
        }, idempotencyKey);

        var secondResponse = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 300m
        }, idempotencyKey);

        var problemDetails = await secondResponse.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.NoContent, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Idempotency key conflict", problemDetails.Title);

        await AssertBalancesAsync(sourceId, 800m, destinationId, 700m);
    }

    [Fact]
    public void Fingerprint_ComputesDifferentValues_ForDifferentPayloads()
    {
        var source = Guid.NewGuid();
        var destination = Guid.NewGuid();
        var other = Guid.NewGuid();

        var baseFingerprint = IdempotencyTestHelper.ComputeTransferFingerprint(source, destination, 200m);

        Assert.NotEqual(baseFingerprint, IdempotencyTestHelper.ComputeTransferFingerprint(source, destination, 201m));
        Assert.NotEqual(baseFingerprint, IdempotencyTestHelper.ComputeTransferFingerprint(other, destination, 200m));
        Assert.NotEqual(baseFingerprint, IdempotencyTestHelper.ComputeTransferFingerprint(source, other, 200m));
    }

    [Fact]
    public async Task PostTransfers_SameKeyWhileInProgress_ReturnsConflict()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        var idempotencyKey = Guid.NewGuid().ToString("N");
        var storageKey = $"idempotency:POST:/api/transfers:{idempotencyKey}";

        var fingerprint = IdempotencyTestHelper.ComputeTransferFingerprint(sourceId.Value, destinationId.Value, 200m);
        await _factory.IdempotencyStore.TryAcquireAsync(
            storageKey,
            fingerprint,
            ownerToken: "test-owner",
            inProgressTtl: TimeSpan.FromMinutes(1));

        using var client = _factory.CreateClient();
        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 200m
        }, idempotencyKey);

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Idempotency conflict", problemDetails.Title);

        await AssertBalancesAsync(sourceId, 1000m, destinationId, 500m);
    }

    [Fact]
    public async Task PostTransfers_WhenServerErrorOccurs_DoesNotCacheResponseAndLeavesKeyInProgress()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPaymentAccountRepository>();
                services.AddScoped<IPaymentAccountRepository, ThrowingPaymentAccountRepository>();
            });
        });

        using var client = factory.CreateClient();
        var idempotencyKey = Guid.NewGuid().ToString("N");
        var storageKey = $"idempotency:POST:/api/transfers:{idempotencyKey}";

        var request = new
        {
            sourceAccountId = Guid.NewGuid(),
            destinationAccountId = Guid.NewGuid(),
            amount = 10m
        };

        var firstResponse = await client.PostTransferAsync(request, idempotencyKey);
        var secondResponse = await client.PostTransferAsync(request, idempotencyKey);
        var secondProblem = await secondResponse.Content.ReadFromJsonAsync<ProblemDetails>();
        var readResult = await _factory.IdempotencyStore.GetAsync(storageKey);

        Assert.Equal(HttpStatusCode.InternalServerError, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
        Assert.NotNull(secondProblem);
        Assert.Equal("Idempotency conflict", secondProblem.Title);
        Assert.Equal(IdempotencyReadStatus.Found, readResult.Status);
        Assert.NotNull(readResult.Record);
        Assert.Equal(IdempotencyRecordStatus.InProgress, readResult.Record!.Status);
        Assert.Null(readResult.Record.StatusCode);
    }

    [Fact]
    public async Task PostTransfers_WhenExceptionHandlerReturnsProblemDetails_CapturesAndReplaysBodyAndContentType()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        var idempotencyKey = Guid.NewGuid().ToString("N");
        using var client = _factory.CreateClient();

        var request = new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 5000m // insufficient funds -> exception handler -> 409 ProblemDetails
        };

        var firstResponse = await client.PostTransferAsync(request, idempotencyKey);
        var firstProblem = await firstResponse.Content.ReadFromJsonAsync<ProblemDetails>();
        var secondResponse = await client.PostTransferAsync(request, idempotencyKey);

        var firstBody = await firstResponse.Content.ReadAsStringAsync();
        var secondBody = await secondResponse.Content.ReadAsStringAsync();
        var secondProblem = await secondResponse.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.Conflict, firstResponse.StatusCode);
        Assert.Equal("Insufficient funds", firstProblem?.Title);
        Assert.Equal(HttpStatusCode.Conflict, secondResponse.StatusCode);
        Assert.Equal("application/json", firstResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("application/json", secondResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(firstBody, secondBody);
        Assert.NotNull(secondProblem);
        Assert.Equal("Insufficient funds", secondProblem!.Title);
        Assert.Equal(StatusCodes.Status409Conflict, secondProblem.Status);

        await AssertBalancesAsync(sourceId, 1000m, destinationId, 500m);
    }

    [Fact]
    public async Task PostTransfers_WhenIdempotencyRecordIsCorrupted_ReturnsServiceUnavailable_AndDoesNotExecuteTransfer()
    {
        var (sourceId, destinationId) = await SeedAccountsAsync(sourceBalance: 1000m, destinationBalance: 500m);
        var idempotencyKey = Guid.NewGuid().ToString("N");
        var storageKey = $"idempotency:POST:/api/transfers:{idempotencyKey}";
        _factory.IdempotencyStore.MarkCorrupted(storageKey);

        using var client = _factory.CreateClient();
        var response = await client.PostTransferAsync(new
        {
            sourceAccountId = sourceId.Value,
            destinationAccountId = destinationId.Value,
            amount = 200m
        }, idempotencyKey);

        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Idempotency unavailable", problemDetails.Title);
        Assert.Equal("The stored idempotency record is invalid. The transfer was not executed.", problemDetails.Detail);

        await AssertBalancesAsync(sourceId, 1000m, destinationId, 500m);
    }

    private static Task<HttpResponseMessage> PostTrailingSlashTransferAsync(
        HttpClient client,
        object request,
        string idempotencyKey)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/api/transfers/")
        {
            Content = JsonContent.Create(request)
        };

        message.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(message);
    }

    private async Task<(PaymentAccountId SourceId, PaymentAccountId DestinationId)> SeedAccountsAsync(decimal sourceBalance, decimal destinationBalance)
    {
        var sourceId = PaymentAccountId.New();
        var destinationId = PaymentAccountId.New();

        using var scope = _factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

        var sourceAccount = PaymentAccount.Create(sourceId);
        sourceAccount.Credit(sourceBalance);

        var destinationAccount = PaymentAccount.Create(destinationId);
        destinationAccount.Credit(destinationBalance);

        dbContext.PaymentAccounts.Add(sourceAccount);
        dbContext.PaymentAccounts.Add(destinationAccount);
        await dbContext.SaveChangesAsync();

        return (sourceId, destinationId);
    }

    private async Task AssertBalancesAsync(PaymentAccountId sourceId, decimal expectedSourceBalance, PaymentAccountId destinationId, decimal expectedDestinationBalance)
    {
        using var scope = _factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

        var source = await dbContext.PaymentAccounts.AsNoTracking().SingleAsync(x => x.Id == sourceId);
        var destination = await dbContext.PaymentAccounts.AsNoTracking().SingleAsync(x => x.Id == destinationId);

        Assert.Equal(expectedSourceBalance, source.Balance);
        Assert.Equal(expectedDestinationBalance, destination.Balance);
    }

    private sealed class ThrowingPaymentAccountRepository : IPaymentAccountRepository
    {
        public Task<PaymentAccount?> GetByIdAsync(PaymentAccountId id, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Simulated repository failure.");
        }
    }
}

internal static class HttpClientRawTransferExtensions
{
    public static Task<HttpResponseMessage> PostTransferRawJsonAsync(this HttpClient client, string jsonBody, string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/transfers")
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }
}

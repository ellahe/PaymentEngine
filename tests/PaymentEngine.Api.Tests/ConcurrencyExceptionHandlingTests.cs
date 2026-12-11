using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace PaymentEngine.Api.Tests;

public sealed class ConcurrencyExceptionHandlingTests : IClassFixture<PaymentEngineApiFactory>
{
    private readonly PaymentEngineApiFactory _factory;

    public ConcurrencyExceptionHandlingTests(PaymentEngineApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Request_WhenDbUpdateConcurrencyExceptionOccurs_ReturnsConflictProblemDetails()
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter, ConcurrencyExceptionStartupFilter>();
            });
        });

        using var client = factory.CreateClient();

        var response = await client.GetAsync("/__test/concurrency-conflict");
        var problemDetails = await response.Content.ReadFromJsonAsync<ProblemDetails>();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.NotNull(problemDetails);
        Assert.Equal("Concurrency conflict", problemDetails.Title);
        Assert.Equal("The account was modified by another operation. Please retry the request.", problemDetails.Detail);
        Assert.Equal(409, problemDetails.Status);
    }

    private sealed class ConcurrencyExceptionStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                next(app);

                app.UseRouting();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGet("/__test/concurrency-conflict", (HttpContext _) =>
                        throw new DbUpdateConcurrencyException("Simulated concurrency conflict."));
                });
            };
        }
    }
}

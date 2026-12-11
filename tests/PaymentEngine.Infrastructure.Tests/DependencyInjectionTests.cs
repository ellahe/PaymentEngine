using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Application.Abstractions.Outbox;
using PaymentEngine.Infrastructure.Messaging;
using PaymentEngine.Infrastructure.Outbox;
using PaymentEngine.Infrastructure.Persistence;
using PaymentEngine.Infrastructure.Persistence.Repositories;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class DependencyInjectionTests
{
    [Fact]
    public async Task AddInfrastructure_RegistersExpectedServices_WithSharedScopedDbContext()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:PaymentEngine"] = "Server=localhost;Database=PaymentEngine;Integrated Security=True;TrustServerCertificate=True;"
        };

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);

        await using var serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });

        using var scope = serviceProvider.CreateScope();

        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();
        var repository = scope.ServiceProvider.GetRequiredService<IPaymentAccountRepository>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var outboxWriter = scope.ServiceProvider.GetRequiredService<IOutboxWriter>();
        var publisher = scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>();

        Assert.NotNull(dbContext);
        Assert.NotNull(repository);
        Assert.IsType<PaymentAccountRepository>(repository);
        Assert.NotNull(unitOfWork);
        Assert.Same(dbContext, unitOfWork);
        Assert.IsType<OutboxWriter>(outboxWriter);
        Assert.IsType<RabbitMqIntegrationEventPublisher>(publisher);
    }
}

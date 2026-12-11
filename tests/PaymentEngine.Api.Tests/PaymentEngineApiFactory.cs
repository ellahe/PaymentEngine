using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PaymentEngine.Application.Abstractions.Idempotency;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Infrastructure.Outbox;
using PaymentEngine.Infrastructure.Persistence;
using StackExchange.Redis;

namespace PaymentEngine.Api.Tests;

public sealed class PaymentEngineApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _databaseName = $"PaymentEngine_Api_IntegrationTests_{Guid.NewGuid():N}";
    private readonly string _connectionString;
    private bool _disposed;

    public PaymentEngineApiFactory()
    {
        _connectionString =
            $"Server=localhost;Database={_databaseName};Integrated Security=True;TrustServerCertificate=True;";
    }

    internal FakeIdempotencyStore IdempotencyStore { get; } = new();

    internal FakeIntegrationEventPublisher EventPublisher { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        builder.ConfigureAppConfiguration((_, configBuilder) =>
        {
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PaymentEngine"] = _connectionString,
                // Redis is not required for API tests; a fake idempotency store is injected below.
                ["ConnectionStrings:Redis"] = "localhost:6379",
                ["Idempotency:InProgressTtlSeconds"] = "60",
                ["Idempotency:CompletedTtlSeconds"] = "86400",
                // Point at a closed port. The publisher is replaced below, so this only guards against
                // accidental real-broker connections if the test host composition changes.
                ["RabbitMq:Host"] = "127.0.0.1",
                ["RabbitMq:Port"] = "1"
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<PaymentEngineDbContext>>();
            services.AddDbContext<PaymentEngineDbContext>(options =>
                options.UseSqlServer(_connectionString));

            services.RemoveAll<IConnectionMultiplexer>();
            services.RemoveAll<IIdempotencyStore>();
            services.AddSingleton<IIdempotencyStore>(IdempotencyStore);

            // Outbox publishing is not under test here. Remove the background worker and replace the
            // broker publisher so tests never attempt to publish to a real RabbitMQ instance.
            var workerRegistration = services.FirstOrDefault(descriptor =>
                descriptor.ServiceType == typeof(IHostedService) &&
                descriptor.ImplementationType == typeof(OutboxPublisherWorker));

            if (workerRegistration is not null)
            {
                services.Remove(workerRegistration);
            }

            services.RemoveAll<IIntegrationEventPublisher>();
            services.AddSingleton<IIntegrationEventPublisher>(EventPublisher);
        });
    }

    public async Task InitializeAsync()
    {
        _ = Server;

        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();
        EnsureExpectedDatabase(dbContext);
        await dbContext.Database.EnsureCreatedAsync();
    }

    public new async Task DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Stop the test host first. Its scopes, DbContexts and any pooled SQL connections must be
        // finished before the database is dropped; otherwise DROP DATABASE can fail with
        // "Cannot drop database ... because it is currently in use" (SQL error 3702) and leave the
        // database stuck in SINGLE_USER.
        await base.DisposeAsync();

        // Return/close physical connections still held by the process-wide SQL connection pool.
        SqlConnection.ClearPool(new SqlConnection(_connectionString));

        // Delete through a standalone, non-pooled context instead of the (now disposed) host DI
        // container, so no trailing pool can keep the database in use during DROP DATABASE.
        var options = new DbContextOptionsBuilder<PaymentEngineDbContext>()
            .UseSqlServer(BuildCleanupConnectionString())
            .Options;

        await using var dbContext = new PaymentEngineDbContext(options);
        EnsureExpectedDatabase(dbContext);
        await dbContext.Database.EnsureDeletedAsync();
    }

    private string BuildCleanupConnectionString()
    {
        return new SqlConnectionStringBuilder(_connectionString)
        {
            Pooling = false
        }.ConnectionString;
    }

    private void EnsureExpectedDatabase(PaymentEngineDbContext dbContext)
    {
        var databaseName = dbContext.Database.GetDbConnection().Database;

        if (!string.Equals(databaseName, _databaseName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Refusing to create or delete unexpected database '{databaseName}'. Expected '{_databaseName}'.");
        }
    }
}

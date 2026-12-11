using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PaymentEngine.Application.Abstractions.Idempotency;
using PaymentEngine.Infrastructure.Idempotency;
using StackExchange.Redis;

namespace PaymentEngine.Infrastructure;

public static partial class DependencyInjection
{
    public static IServiceCollection AddIdempotency(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Idempotency");

        var inProgressTtlSeconds = 60;
        var completedTtlSeconds = 86400;

        if (int.TryParse(section["InProgressTtlSeconds"], out var configuredInProgressTtlSeconds))
        {
            inProgressTtlSeconds = configuredInProgressTtlSeconds;
        }

        if (int.TryParse(section["CompletedTtlSeconds"], out var configuredCompletedTtlSeconds))
        {
            completedTtlSeconds = configuredCompletedTtlSeconds;
        }

        services.AddOptions<IdempotencyOptions>()
            .Configure(options =>
            {
                options.InProgressTtlSeconds = inProgressTtlSeconds > 0 ? inProgressTtlSeconds : 60;
                options.CompletedTtlSeconds = completedTtlSeconds > 0 ? completedTtlSeconds : 86400;
            });

        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var connectionString = configuration.GetConnectionString("Redis");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("Connection string 'Redis' is not configured.");
            }

            var options = ConfigurationOptions.Parse(connectionString);
            options.AbortOnConnectFail = false;
            return ConnectionMultiplexer.Connect(options);
        });

        services.AddSingleton<IIdempotencyStore, RedisIdempotencyStore>();

        return services;
    }
}

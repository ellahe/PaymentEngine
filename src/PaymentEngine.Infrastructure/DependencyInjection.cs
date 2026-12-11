using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Application.Abstractions.Outbox;
using PaymentEngine.Infrastructure.Outbox;
using PaymentEngine.Infrastructure.Persistence;
using PaymentEngine.Infrastructure.Persistence.Repositories;

namespace PaymentEngine.Infrastructure;

public static partial class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("PaymentEngine");

        services.AddDbContext<PaymentEngineDbContext>(options =>
            options.UseSqlServer(connectionString));

        services.AddScoped<IPaymentAccountRepository, PaymentAccountRepository>();
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<PaymentEngineDbContext>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IOutboxWriter, OutboxWriter>();
        services.AddMessaging(configuration);

        services.AddOptions<OutboxOptions>()
            .Bind(configuration.GetSection(OutboxOptions.SectionName))
            .Validate(options => options.BatchSize > 0, "Outbox:BatchSize must be positive.")
            .Validate(options => options.PollIntervalSeconds > 0, "Outbox:PollIntervalSeconds must be positive.")
            .Validate(options => options.LeaseSeconds > 0, "Outbox:LeaseSeconds must be positive.")
            .Validate(
                options => options.LeaseSeconds > options.PollIntervalSeconds,
                "Outbox:LeaseSeconds must be greater than Outbox:PollIntervalSeconds.")
            .Validate(options => options.MaxAttempts > 0, "Outbox:MaxAttempts must be positive.")
            .Validate(options => options.BaseRetryDelaySeconds > 0, "Outbox:BaseRetryDelaySeconds must be positive.")
            .Validate(options => options.MaxRetryDelaySeconds > 0, "Outbox:MaxRetryDelaySeconds must be positive.")
            .Validate(
                options => options.MaxRetryDelaySeconds >= options.BaseRetryDelaySeconds,
                "Outbox:MaxRetryDelaySeconds must be greater than or equal to Outbox:BaseRetryDelaySeconds.")
            .ValidateOnStart();

        services.AddHostedService<OutboxPublisherWorker>();

        return services;
    }
}

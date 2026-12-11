using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Infrastructure.Messaging;

namespace PaymentEngine.Infrastructure;

public static partial class DependencyInjection
{
    public static IServiceCollection AddMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RabbitMqOptions>()
            .Bind(configuration.GetSection(RabbitMqOptions.SectionName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Host),
                "RabbitMq:Host is required.")
            .Validate(
                options => options.Port is > 0 and <= 65535,
                "RabbitMq:Port must be between 1 and 65535.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.UserName),
                "RabbitMq:UserName is required.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Password),
                "RabbitMq:Password is required.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.VirtualHost),
                "RabbitMq:VirtualHost is required.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Exchange),
                "RabbitMq:Exchange is required.")
            .Validate(
                options => options.RequestedHeartbeatSeconds is > 0 and <= 600,
                "RabbitMq:RequestedHeartbeatSeconds must be between 1 and 600.")
            .Validate(
                options => options.RequestedConnectionTimeoutSeconds is > 0 and <= 300,
                "RabbitMq:RequestedConnectionTimeoutSeconds must be between 1 and 300.")
            .ValidateOnStart();

        // The publisher connects lazily on the first publish, so resolving it never touches the broker.
        // TryAdd keeps the registration idempotent if AddMessaging is invoked more than once.
        services.TryAddSingleton<IIntegrationEventPublisher, RabbitMqIntegrationEventPublisher>();

        return services;
    }
}

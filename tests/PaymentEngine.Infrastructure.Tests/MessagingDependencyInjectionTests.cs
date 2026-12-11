using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Infrastructure.Messaging;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class MessagingDependencyInjectionTests
{
    [Fact]
    public void RabbitMqOptions_HasSafeDevelopmentDefaults()
    {
        var options = new RabbitMqOptions();

        Assert.Equal("localhost", options.Host);
        Assert.Equal(5672, options.Port);
        Assert.Equal("guest", options.UserName);
        Assert.Equal("guest", options.Password);
        Assert.Equal("/", options.VirtualHost);
        Assert.Equal("payment-engine.events", options.Exchange);
        Assert.Equal(30, options.RequestedHeartbeatSeconds);
        Assert.Equal(10, options.RequestedConnectionTimeoutSeconds);
    }

    [Fact]
    public async Task AddMessaging_WithNoConfiguration_UsesDefaultsAndRegistersPublisherWithoutConnecting()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMessaging(configuration);

        await using var serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });

        var options = serviceProvider.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
        Assert.Equal("localhost", options.Host);
        Assert.Equal(5672, options.Port);
        Assert.Equal("payment-engine.events", options.Exchange);
        Assert.Equal(30, options.RequestedHeartbeatSeconds);
        Assert.Equal(10, options.RequestedConnectionTimeoutSeconds);

        // Resolving the publisher must not open a broker connection. A closed port would fail here if it did.
        var publisher = serviceProvider.GetRequiredService<IIntegrationEventPublisher>();
        Assert.IsType<RabbitMqIntegrationEventPublisher>(publisher);
    }

    [Fact]
    public async Task AddMessaging_BindsConfigurationOverrides()
    {
        var settings = new Dictionary<string, string?>
        {
            ["RabbitMq:Host"] = "rabbit.internal",
            ["RabbitMq:Port"] = "5673",
            ["RabbitMq:UserName"] = "publisher",
            ["RabbitMq:Password"] = "secret",
            ["RabbitMq:VirtualHost"] = "/payments",
            ["RabbitMq:Exchange"] = "payments.events",
            ["RabbitMq:RequestedHeartbeatSeconds"] = "20",
            ["RabbitMq:RequestedConnectionTimeoutSeconds"] = "7"
        };

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMessaging(configuration);

        await using var serviceProvider = services.BuildServiceProvider();

        var options = serviceProvider.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
        Assert.Equal("rabbit.internal", options.Host);
        Assert.Equal(5673, options.Port);
        Assert.Equal("publisher", options.UserName);
        Assert.Equal("secret", options.Password);
        Assert.Equal("/payments", options.VirtualHost);
        Assert.Equal("payments.events", options.Exchange);
        Assert.Equal(20, options.RequestedHeartbeatSeconds);
        Assert.Equal(7, options.RequestedConnectionTimeoutSeconds);
    }

    [Fact]
    public async Task AddMessaging_RegistersPublisherAsSingleton()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RabbitMq:Port"] = "5672"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMessaging(configuration);

        await using var serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });

        using var firstScope = serviceProvider.CreateScope();
        using var secondScope = serviceProvider.CreateScope();

        var first = firstScope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>();
        var second = secondScope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>();

        Assert.Same(first, second);
    }

    [Fact]
    public void AddMessaging_WhenCalledTwice_RegistersPublisherOnlyOnce()
    {
        IConfiguration configuration = new ConfigurationBuilder().Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMessaging(configuration);
        services.AddMessaging(configuration);

        var publisherRegistrations = services
            .Where(descriptor => descriptor.ServiceType == typeof(IIntegrationEventPublisher))
            .ToList();

        Assert.Single(publisherRegistrations);
    }

    [Theory]
    [InlineData("RabbitMq:Host", "", "RabbitMq:Host is required.")]
    [InlineData("RabbitMq:Port", "0", "RabbitMq:Port must be between 1 and 65535.")]
    [InlineData("RabbitMq:Port", "70000", "RabbitMq:Port must be between 1 and 65535.")]
    [InlineData("RabbitMq:UserName", "", "RabbitMq:UserName is required.")]
    [InlineData("RabbitMq:Password", "", "RabbitMq:Password is required.")]
    [InlineData("RabbitMq:VirtualHost", "", "RabbitMq:VirtualHost is required.")]
    [InlineData("RabbitMq:Exchange", "", "RabbitMq:Exchange is required.")]
    [InlineData(
        "RabbitMq:RequestedHeartbeatSeconds",
        "0",
        "RabbitMq:RequestedHeartbeatSeconds must be between 1 and 600.")]
    [InlineData(
        "RabbitMq:RequestedConnectionTimeoutSeconds",
        "0",
        "RabbitMq:RequestedConnectionTimeoutSeconds must be between 1 and 300.")]
    public async Task AddMessaging_WhenARequiredSettingIsInvalid_FailsOptionsValidation(
        string key,
        string value,
        string expectedMessage)
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [key] = value
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMessaging(configuration);

        await using var serviceProvider = services.BuildServiceProvider();

        var exception = Assert.Throws<OptionsValidationException>(() =>
            serviceProvider.GetRequiredService<IOptions<RabbitMqOptions>>().Value);

        Assert.Contains(expectedMessage, exception.Message);
    }
}

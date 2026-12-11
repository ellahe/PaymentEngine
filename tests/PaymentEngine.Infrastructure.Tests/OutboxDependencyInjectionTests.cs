using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Infrastructure.Outbox;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class OutboxDependencyInjectionTests
{
    private const string ConnectionString =
        "Server=localhost;Database=PaymentEngine;Integrated Security=True;TrustServerCertificate=True;";

    [Fact]
    public void OutboxOptions_HasSensibleDefaults()
    {
        var options = new OutboxOptions();

        Assert.Equal(20, options.BatchSize);
        Assert.Equal(2, options.PollIntervalSeconds);
        Assert.Equal(60, options.LeaseSeconds);
        Assert.Equal(10, options.MaxAttempts);
        Assert.Equal(2, options.BaseRetryDelaySeconds);
        Assert.Equal(300, options.MaxRetryDelaySeconds);
    }

    [Fact]
    public async Task AddInfrastructure_BindsAllOutboxSettings()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Outbox:BatchSize"] = "7",
            ["Outbox:PollIntervalSeconds"] = "3",
            ["Outbox:LeaseSeconds"] = "90",
            ["Outbox:MaxAttempts"] = "5",
            ["Outbox:BaseRetryDelaySeconds"] = "1",
            ["Outbox:MaxRetryDelaySeconds"] = "60"
        });

        await using var serviceProvider = BuildProvider(configuration);

        var options = serviceProvider.GetRequiredService<IOptions<OutboxOptions>>().Value;

        Assert.Equal(7, options.BatchSize);
        Assert.Equal(3, options.PollIntervalSeconds);
        Assert.Equal(90, options.LeaseSeconds);
        Assert.Equal(5, options.MaxAttempts);
        Assert.Equal(1, options.BaseRetryDelaySeconds);
        Assert.Equal(60, options.MaxRetryDelaySeconds);
    }

    [Fact]
    public void AddInfrastructure_RegistersOutboxWorkerExactlyOnceAndPublisherAsSingleton()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(BuildConfiguration());

        var workerRegistration = Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(OutboxPublisherWorker));

        Assert.NotNull(workerRegistration);

        var publisherRegistration = Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(IIntegrationEventPublisher));

        Assert.Equal(ServiceLifetime.Singleton, publisherRegistration.Lifetime);
    }

    [Theory]
    [InlineData("Outbox:BatchSize", "0", "Outbox:BatchSize")]
    [InlineData("Outbox:PollIntervalSeconds", "0", "Outbox:PollIntervalSeconds")]
    [InlineData("Outbox:LeaseSeconds", "0", "Outbox:LeaseSeconds")]
    [InlineData("Outbox:MaxAttempts", "0", "Outbox:MaxAttempts")]
    [InlineData("Outbox:BaseRetryDelaySeconds", "0", "Outbox:BaseRetryDelaySeconds")]
    [InlineData("Outbox:MaxRetryDelaySeconds", "0", "Outbox:MaxRetryDelaySeconds")]
    public async Task AddInfrastructure_WhenAnOutboxSettingIsNotPositive_FailsOptionsValidation(
        string key,
        string value,
        string expectedMessage)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [key] = value
        });

        await using var serviceProvider = BuildProvider(configuration);

        var exception = Assert.Throws<OptionsValidationException>(() =>
            serviceProvider.GetRequiredService<IOptions<OutboxOptions>>().Value);

        Assert.Contains(expectedMessage, exception.Message);
    }

    [Fact]
    public async Task AddInfrastructure_WhenLeaseIsNotLongerThanPollInterval_FailsOptionsValidation()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Outbox:PollIntervalSeconds"] = "10",
            ["Outbox:LeaseSeconds"] = "10"
        });

        await using var serviceProvider = BuildProvider(configuration);

        var exception = Assert.Throws<OptionsValidationException>(() =>
            serviceProvider.GetRequiredService<IOptions<OutboxOptions>>().Value);

        Assert.Contains("Outbox:LeaseSeconds must be greater than Outbox:PollIntervalSeconds", exception.Message);
    }

    [Fact]
    public async Task AddInfrastructure_WhenMaxRetryDelayIsLessThanBaseDelay_FailsOptionsValidation()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Outbox:BaseRetryDelaySeconds"] = "30",
            ["Outbox:MaxRetryDelaySeconds"] = "10"
        });

        await using var serviceProvider = BuildProvider(configuration);

        var exception = Assert.Throws<OptionsValidationException>(() =>
            serviceProvider.GetRequiredService<IOptions<OutboxOptions>>().Value);

        Assert.Contains(
            "Outbox:MaxRetryDelaySeconds must be greater than or equal to Outbox:BaseRetryDelaySeconds",
            exception.Message);
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:PaymentEngine"] = ConnectionString
        };

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                settings[key] = value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
    }

    private static ServiceProvider BuildProvider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });
    }
}

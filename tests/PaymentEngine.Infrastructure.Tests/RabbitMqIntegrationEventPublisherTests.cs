using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentEngine.Infrastructure.Messaging;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class RabbitMqIntegrationEventPublisherTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task PublishAsync_WhenEventTypeIsBlank_ThrowsBeforeTouchingTheBroker(string eventType)
    {
        await using var publisher = CreatePublisher();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            publisher.PublishAsync(Guid.NewGuid(), eventType, "{}"));
    }

    [Fact]
    public async Task PublishAsync_WhenEventTypeExceedsRoutingKeyLimit_ThrowsBeforeTouchingTheBroker()
    {
        await using var publisher = CreatePublisher();

        var eventType = new string('a', 256);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            publisher.PublishAsync(Guid.NewGuid(), eventType, "{}"));
    }

    [Fact]
    public async Task PublishAsync_WhenPayloadIsNull_ThrowsBeforeTouchingTheBroker()
    {
        await using var publisher = CreatePublisher();

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            publisher.PublishAsync(Guid.NewGuid(), "transfer.completed", null!));
    }

    [Fact]
    public async Task PublishAsync_WhenBrokerIsUnavailable_ThrowsInsteadOfReportingSuccess()
    {
        // Port 1 is not a RabbitMQ broker; the publisher must fail the publish and surface the error.
        await using var publisher = CreatePublisher(port: 1);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            publisher.PublishAsync(Guid.NewGuid(), "transfer.completed", "{}"));
    }

    [Fact]
    public async Task PublishAsync_WithAlreadyCancelledToken_ThrowsOperationCanceledException()
    {
        await using var publisher = CreatePublisher();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            publisher.PublishAsync(
                Guid.NewGuid(),
                "transfer.completed",
                "{}",
                cancellation.Token));
    }

    [Fact]
    public async Task PublishAsync_AfterDisposeAsync_ThrowsObjectDisposedException()
    {
        var publisher = CreatePublisher();

        await publisher.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            publisher.PublishAsync(Guid.NewGuid(), "transfer.completed", "{}"));
    }

    [Fact]
    public async Task DisposeAsync_WhenNeverConnected_CompletesWithoutTouchingTheBroker()
    {
        var publisher = CreatePublisher(port: 1);

        await publisher.DisposeAsync();
    }

    private static RabbitMqIntegrationEventPublisher CreatePublisher(int port = 5672)
    {
        var options = Options.Create(new RabbitMqOptions
        {
            Host = "127.0.0.1",
            Port = port,
            UserName = "guest",
            Password = "guest",
            VirtualHost = "/",
            Exchange = "payment-engine.events",
            RequestedHeartbeatSeconds = 5,
            RequestedConnectionTimeoutSeconds = 1
        });

        return new RabbitMqIntegrationEventPublisher(
            options,
            NullLogger<RabbitMqIntegrationEventPublisher>.Instance);
    }
}

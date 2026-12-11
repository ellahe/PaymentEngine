using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentEngine.Infrastructure.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace PaymentEngine.Infrastructure.Tests;

[Collection("RabbitMq integration")]
public sealed class RabbitMqIntegrationEventPublisherIntegrationTests : IClassFixture<RabbitMqFixture>
{
    private const string Exchange = "payment-engine.events";
    private const string EventType = "transfer.completed";

    private readonly RabbitMqFixture _fixture;

    public RabbitMqIntegrationEventPublisherIntegrationTests(RabbitMqFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task PublishAsync_RoutesMessageAndSetsExpectedProperties()
    {
        var queue = $"payment-engine.test.{Guid.NewGuid():N}";

        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();

        await channel.ExchangeDeclareAsync(
            exchange: Exchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false);
        await channel.QueueDeclareAsync(
            queue: queue,
            durable: false,
            exclusive: true,
            autoDelete: true);
        // A topic binding proves the exchange type as well as the routing key.
        await channel.QueueBindAsync(queue, Exchange, "transfer.#");

        await using var publisher = CreatePublisher();

        var messageId = Guid.NewGuid();
        const string payload = """{"from":"source","to":"destination","amount":12.5}""";

        // PublishAsync completes only after the broker confirms the message
        // (publisher confirmation tracking is enabled on the channel).
        await publisher.PublishAsync(messageId, EventType, payload);

        var received = await channel.BasicGetAsync(queue, autoAck: true);

        Assert.NotNull(received);
        Assert.Equal(EventType, received.RoutingKey);
        Assert.Equal(messageId.ToString("D"), received.BasicProperties.MessageId);
        Assert.Equal(EventType, received.BasicProperties.Type);
        Assert.Equal("application/json", received.BasicProperties.ContentType);
        Assert.Equal("utf-8", received.BasicProperties.ContentEncoding);
        Assert.Equal(DeliveryModes.Persistent, received.BasicProperties.DeliveryMode);
        Assert.True(received.BasicProperties.Timestamp.UnixTime > 0);
        Assert.Equal(payload, Encoding.UTF8.GetString(received.Body.Span));
    }

    [Fact]
    public async Task PublishAsync_WhenMessageIsUnroutable_ThrowsBecausePublishingIsMandatory()
    {
        await using var connection = await ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();

        await channel.ExchangeDeclareAsync(
            exchange: Exchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false);

        await using var publisher = CreatePublisher();

        var unroutableEventType = $"unroutable.{Guid.NewGuid():N}";

        // No queue is bound to this routing key. With mandatory publishing enabled, the broker
        // returns the message and the tracked publisher confirmation surfaces it as a failure.
        await Assert.ThrowsAsync<PublishReturnException>(() =>
            publisher.PublishAsync(Guid.NewGuid(), unroutableEventType, "{}"));
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishAsync_AfterBrokerRestart_ReconnectsAndPublishesAgain()
    {
        var queue = $"payment-engine.test.{Guid.NewGuid():N}";

        await using (var connection = await ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            await channel.ExchangeDeclareAsync(
                exchange: Exchange,
                type: ExchangeType.Topic,
                durable: true,
                autoDelete: false);
            await channel.QueueDeclareAsync(
                queue: queue,
                durable: true,
                exclusive: false,
                autoDelete: false);
            await channel.QueueBindAsync(queue, Exchange, EventType);
        }

        await using var publisher = CreatePublisher();

        await publisher.PublishAsync(Guid.NewGuid(), EventType, "before-restart");

        await _fixture.StopAsync();
        try
        {
            // The publish must fail while the broker is down instead of pretending success.
            await Assert.ThrowsAnyAsync<Exception>(() =>
                publisher.PublishAsync(Guid.NewGuid(), EventType, "while-down"));
        }
        finally
        {
            await _fixture.StartAsync();
        }

        // The publisher must recreate its connection and channel after the broker comes back.
        await PublishUntilSucceedsAsync(publisher, "after-restart");

        await using var verificationConnection = await ConnectAsync();
        await using var verificationChannel = await verificationConnection.CreateChannelAsync();

        string? recoveredPayload = null;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (recoveredPayload is null && DateTime.UtcNow < deadline)
        {
            var received = await verificationChannel.BasicGetAsync(queue, autoAck: true);
            if (received is null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200));
                continue;
            }

            var body = Encoding.UTF8.GetString(received.Body.Span);
            if (body == "after-restart")
            {
                recoveredPayload = body;
            }
        }

        Assert.Equal("after-restart", recoveredPayload);

        await verificationChannel.QueueDeleteAsync(queue);
    }

    private async Task<IConnection> ConnectAsync()
    {
        var factory = new ConnectionFactory
        {
            HostName = _fixture.Host,
            Port = _fixture.Port,
            UserName = _fixture.User,
            Password = _fixture.Secret,
            VirtualHost = "/",
            RequestedConnectionTimeout = TimeSpan.FromSeconds(10)
        };

        return await factory.CreateConnectionAsync();
    }

    private RabbitMqIntegrationEventPublisher CreatePublisher()
    {
        var options = Options.Create(new RabbitMqOptions
        {
            Host = _fixture.Host,
            Port = _fixture.Port,
            UserName = _fixture.User,
            Password = _fixture.Secret,
            VirtualHost = "/",
            Exchange = Exchange,
            RequestedHeartbeatSeconds = 5,
            RequestedConnectionTimeoutSeconds = 5
        });

        return new RabbitMqIntegrationEventPublisher(
            options,
            NullLogger<RabbitMqIntegrationEventPublisher>.Instance);
    }

    private static async Task PublishUntilSucceedsAsync(
        RabbitMqIntegrationEventPublisher publisher,
        string payload)
    {
        Exception? lastException = null;
        var deadline = DateTime.UtcNow.AddSeconds(60);

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                await publisher.PublishAsync(Guid.NewGuid(), EventType, payload);
                return;
            }
            catch (Exception exception)
            {
                lastException = exception;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }

        throw new TimeoutException(
            "The publisher did not recover after the RabbitMQ broker restarted.",
            lastException);
    }
}

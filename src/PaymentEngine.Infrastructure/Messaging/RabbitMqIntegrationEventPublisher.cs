using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PaymentEngine.Application.Abstractions.Messaging;
using RabbitMQ.Client;

namespace PaymentEngine.Infrastructure.Messaging;

/// <summary>
/// Publishes integration events to a durable RabbitMQ topic exchange.
/// </summary>
/// <remarks>
/// A single lazily created connection/channel pair is shared by all callers. RabbitMQ.Client channels
/// do not support concurrent operations, so every publish is serialized through <see cref="_gate"/>.
/// The channel is recreated after a failure; the connection is recreated as well when it is no longer open.
/// Publisher confirmations are tracked by the client, which means a successful publish has been acknowledged
/// by the broker. Messages are mandatory and persistent; an unroutable or rejected message throws.
/// </remarks>
public sealed class RabbitMqIntegrationEventPublisher : IIntegrationEventPublisher, IAsyncDisposable
{
    private const string ContentType = "application/json";
    private const string ContentEncoding = "utf-8";
    private const int MaximumRoutingKeyByteLength = 255;

    private readonly RabbitMqOptions _options;
    private readonly ILogger<RabbitMqIntegrationEventPublisher> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IConnection? _connection;
    private IChannel? _channel;
    private bool _disposed;

    public RabbitMqIntegrationEventPublisher(
        IOptions<RabbitMqOptions> options,
        ILogger<RabbitMqIntegrationEventPublisher> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    public async Task PublishAsync(
        Guid messageId,
        string eventType,
        string payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(payload);

        if (Encoding.UTF8.GetByteCount(eventType) > MaximumRoutingKeyByteLength)
        {
            throw new ArgumentException(
                $"The routing key must be at most {MaximumRoutingKeyByteLength} bytes.",
                nameof(eventType));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var channel = await GetOrCreateChannelAsync(cancellationToken).ConfigureAwait(false);

            var properties = new BasicProperties
            {
                MessageId = messageId.ToString("D"),
                Type = eventType,
                ContentType = ContentType,
                ContentEncoding = ContentEncoding,
                DeliveryMode = DeliveryModes.Persistent,
                Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            };

            try
            {
                await channel.BasicPublishAsync(
                    exchange: _options.Exchange,
                    routingKey: eventType,
                    mandatory: true,
                    basicProperties: properties,
                    body: Encoding.UTF8.GetBytes(payload),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The publish outcome is unknown, so a channel that failed must not be reused.
                // Recreate it on the next attempt.
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug(
                        exception,
                        "Publishing message {MessageId} with routing key {RoutingKey} was cancelled. Resetting the RabbitMQ channel.",
                        messageId,
                        eventType);
                }
                else
                {
                    _logger.LogWarning(
                        exception,
                        "Publishing message {MessageId} with routing key {RoutingKey} failed. Resetting the RabbitMQ channel.",
                        messageId,
                        eventType);
                }

                await ResetAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await ResetAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IChannel> GetOrCreateChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        await ResetAsync().ConfigureAwait(false);

        try
        {
            if (_connection is null || !_connection.IsOpen)
            {
                _logger.LogInformation(
                    "Connecting to RabbitMQ at {Host}:{Port} (vhost {VirtualHost}).",
                    _options.Host,
                    _options.Port,
                    _options.VirtualHost);

                var factory = CreateConnectionFactory();
                _connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            }

            var channelOptions = new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true);

            var channel = await _connection
                .CreateChannelAsync(channelOptions, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                await channel.ExchangeDeclareAsync(
                    exchange: _options.Exchange,
                    type: ExchangeType.Topic,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    passive: false,
                    noWait: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await channel.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            _channel = channel;

            _logger.LogInformation(
                "RabbitMQ publisher channel opened for exchange {Exchange}.",
                _options.Exchange);

            return channel;
        }
        catch
        {
            await ResetAsync().ConfigureAwait(false);
            throw;
        }
    }

    private ConnectionFactory CreateConnectionFactory()
    {
        return new ConnectionFactory
        {
            HostName = _options.Host,
            Port = _options.Port,
            UserName = _options.UserName,
            Password = _options.Password,
            VirtualHost = _options.VirtualHost,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            RequestedHeartbeat = TimeSpan.FromSeconds(_options.RequestedHeartbeatSeconds),
            RequestedConnectionTimeout = TimeSpan.FromSeconds(_options.RequestedConnectionTimeoutSeconds),
            ClientProvidedName = "PaymentEngine.OutboxPublisher"
        };
    }

    private async Task ResetAsync()
    {
        var channel = _channel;
        var connection = _connection;
        _channel = null;
        _connection = null;

        if (channel is not null)
        {
            try
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "Failed to dispose the RabbitMQ channel.");
            }
        }

        if (connection is not null)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "Failed to dispose the RabbitMQ connection.");
            }
        }
    }
}

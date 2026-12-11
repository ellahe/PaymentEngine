namespace PaymentEngine.Infrastructure.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string Host { get; set; } = "localhost";

    public int Port { get; set; } = 5672;

    public string UserName { get; set; } = "guest";

    public string Password { get; set; } = "guest";

    public string VirtualHost { get; set; } = "/";

    public string Exchange { get; set; } = "payment-engine.events";

    public int RequestedHeartbeatSeconds { get; set; } = 30;

    public int RequestedConnectionTimeoutSeconds { get; set; } = 10;
}

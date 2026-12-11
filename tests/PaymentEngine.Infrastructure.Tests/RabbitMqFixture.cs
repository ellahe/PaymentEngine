using System.Net;
using System.Net.Sockets;
using Testcontainers.RabbitMq;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class RabbitMqFixture : IAsyncLifetime
{
    private const string UserName = "rabbitmq";
    private const string Password = "rabbitmq";

    private readonly int _port = ReserveFreePort();

    private readonly RabbitMqContainer _container;

    public RabbitMqFixture()
    {
        _container = new RabbitMqBuilder("rabbitmq:4-management")
            .WithUsername(UserName)
            .WithPassword(Password)
            // A fixed host port keeps the endpoint stable when the container is restarted,
            // which lets recovery tests reuse the same publisher instance.
            .WithPortBinding(_port, 5672)
            .Build();
    }

    public string Host => _container.Hostname;

    public int Port => _port;

    public string User => UserName;

    public string Secret => Password;

    public Task InitializeAsync()
    {
        return _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    public Task StopAsync()
    {
        return _container.StopAsync();
    }

    public Task StartAsync()
    {
        return _container.StartAsync();
    }

    private static int ReserveFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}

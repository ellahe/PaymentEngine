using System.Globalization;
using System.Text;
using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaymentEngine.Application;
using PaymentEngine.Application.Transfers.Commands;
using PaymentEngine.Application.Transfers.Events;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Infrastructure;
using PaymentEngine.Infrastructure.Persistence;
using PaymentEngine.Infrastructure.Persistence.Outbox;
using RabbitMQ.Client;

namespace PaymentEngine.Infrastructure.Tests;

[Collection("RabbitMq integration")]
public sealed class OutboxPublishingEndToEndTests
    : IClassFixture<SqlServerContainerFixture>, IClassFixture<RabbitMqFixture>
{
    private const string Exchange = "payment-engine.events";
    private const string EventType = TransferEventTypes.TransferCompleted;
    private const string ContentType = "application/json";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly SqlServerContainerFixture _sqlServer;
    private readonly RabbitMqFixture _rabbitMq;

    public OutboxPublishingEndToEndTests(
        SqlServerContainerFixture sqlServer,
        RabbitMqFixture rabbitMq)
    {
        _sqlServer = sqlServer;
        _rabbitMq = rabbitMq;
    }

    [Fact(Timeout = 120_000)]
    public async Task TransferCommand_PersistsOutboxMessage_PublishesItAndMarksItProcessed()
    {
        var queue = $"payment-engine.e2e.{Guid.NewGuid():N}";

        await using var connection = await ConnectToRabbitMqAsync();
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
        await channel.QueueBindAsync(queue, Exchange, EventType);

        var builder = CreateHostBuilder();

        using var host = builder.Build();
        var hostStarted = false;

        try
        {
            var sourceAccountId = PaymentAccountId.New();
            var destinationAccountId = PaymentAccountId.New();

            await MigrateAndSeedAccountsAsync(host.Services, sourceAccountId, destinationAccountId);

            // Execute the real MediatR command pipeline. The transaction behavior commits the balance
            // changes and the Outbox row together. The worker has not been started yet, so the row is
            // still pending at this point.
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();

                await sender.Send(new TransferMoneyCommand(
                    sourceAccountId.Value,
                    destinationAccountId.Value,
                    100m));
            }

            var pendingMessage = await GetPendingOutboxMessageAsync(
                host.Services,
                sourceAccountId,
                destinationAccountId);

            Assert.Equal(EventType, pendingMessage.EventType);
            Assert.Null(pendingMessage.ProcessedOnUtc);
            Assert.Null(pendingMessage.DeadLetteredOnUtc);
            Assert.Null(pendingMessage.LockId);
            Assert.Equal(0, pendingMessage.AttemptCount);
            Assert.Null(pendingMessage.LastError);

            var persistedEvent = JsonSerializer.Deserialize<TransferCompletedIntegrationEvent>(
                pendingMessage.Payload,
                SerializerOptions);

            Assert.NotNull(persistedEvent);
            Assert.Equal(sourceAccountId.Value, persistedEvent.SourceAccountId);
            Assert.Equal(destinationAccountId.Value, persistedEvent.DestinationAccountId);
            Assert.Equal(100m, persistedEvent.Amount);

            // Start the real hosted services, including OutboxPublisherWorker and the real
            // RabbitMqIntegrationEventPublisher. No fake publisher or worker removal is involved.
            await host.StartAsync();
            hostStarted = true;

            var received = await ReceiveMessageAsync(channel, queue, TimeSpan.FromSeconds(30));

            Assert.NotNull(received);
            var message = received!;

            Assert.Equal(EventType, message.RoutingKey);
            Assert.Equal(pendingMessage.Id.ToString("D"), message.BasicProperties.MessageId);
            Assert.Equal(EventType, message.BasicProperties.Type);
            Assert.Equal(ContentType, message.BasicProperties.ContentType);
            Assert.Equal("utf-8", message.BasicProperties.ContentEncoding);
            Assert.Equal(DeliveryModes.Persistent, message.BasicProperties.DeliveryMode);
            Assert.True(message.BasicProperties.Timestamp.UnixTime > 0);

            var publishedEvent = JsonSerializer.Deserialize<TransferCompletedIntegrationEvent>(
                Encoding.UTF8.GetString(message.Body.Span),
                SerializerOptions);

            Assert.NotNull(publishedEvent);
            Assert.Equal(sourceAccountId.Value, publishedEvent.SourceAccountId);
            Assert.Equal(destinationAccountId.Value, publishedEvent.DestinationAccountId);
            Assert.Equal(100m, publishedEvent.Amount);

            var processedMessage = await WaitForProcessedOutboxMessageAsync(
                host.Services,
                pendingMessage.Id,
                TimeSpan.FromSeconds(30));

            Assert.NotNull(processedMessage);
            var processed = processedMessage!;
            Assert.NotNull(processed.ProcessedOnUtc);
            Assert.Null(processed.DeadLetteredOnUtc);
            Assert.Null(processed.LockId);
            Assert.Null(processed.LastError);
            Assert.Equal(0, processed.AttemptCount);

            // In a healthy successful publish the row must only be published once.
            var duplicate = await channel.BasicGetAsync(queue, autoAck: true);
            Assert.Null(duplicate);
        }
        finally
        {
            if (hostStarted)
            {
                await host.StopAsync();
            }
        }
    }

    private HostApplicationBuilder CreateHostBuilder()
    {
        var builder = Host.CreateApplicationBuilder();

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PaymentEngine"] = _sqlServer.ConnectionString,
            ["RabbitMq:Host"] = _rabbitMq.Host,
            ["RabbitMq:Port"] = _rabbitMq.Port.ToString(CultureInfo.InvariantCulture),
            ["RabbitMq:UserName"] = _rabbitMq.User,
            ["RabbitMq:Password"] = _rabbitMq.Secret,
            ["RabbitMq:VirtualHost"] = "/",
            ["RabbitMq:Exchange"] = Exchange,
            ["RabbitMq:RequestedHeartbeatSeconds"] = "10",
            ["RabbitMq:RequestedConnectionTimeoutSeconds"] = "5",
            ["Outbox:BatchSize"] = "20",
            ["Outbox:PollIntervalSeconds"] = "1",
            ["Outbox:LeaseSeconds"] = "10",
            ["Outbox:MaxAttempts"] = "5",
            ["Outbox:BaseRetryDelaySeconds"] = "1",
            ["Outbox:MaxRetryDelaySeconds"] = "5",
            ["Logging:LogLevel:Default"] = "Warning"
        });

        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration);

        return builder;
    }

    private async Task MigrateAndSeedAccountsAsync(
        IServiceProvider services,
        PaymentAccountId sourceAccountId,
        PaymentAccountId destinationAccountId)
    {
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

        await dbContext.Database.MigrateAsync();

        // The SQL Server fixture is shared by every test in this class. Reset the tables the test
        // touches so repeated or additional tests always start from a known state.
        await dbContext.OutboxMessages.ExecuteDeleteAsync();
        await dbContext.PaymentAccounts.ExecuteDeleteAsync();

        var sourceAccount = PaymentAccount.Create(sourceAccountId);
        sourceAccount.Credit(1000m);

        var destinationAccount = PaymentAccount.Create(destinationAccountId);
        destinationAccount.Credit(500m);

        dbContext.PaymentAccounts.AddRange(sourceAccount, destinationAccount);
        await dbContext.SaveChangesAsync();
    }

    private static async Task<OutboxMessage> GetPendingOutboxMessageAsync(
        IServiceProvider services,
        PaymentAccountId sourceAccountId,
        PaymentAccountId destinationAccountId)
    {
        await using var scope = services.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

        var message = await dbContext.OutboxMessages
            .AsNoTracking()
            .SingleAsync(candidate => candidate.EventType == EventType);

        var sourceAccount = await dbContext.PaymentAccounts
            .AsNoTracking()
            .SingleAsync(account => account.Id == sourceAccountId);

        var destinationAccount = await dbContext.PaymentAccounts
            .AsNoTracking()
            .SingleAsync(account => account.Id == destinationAccountId);

        Assert.Equal(900m, sourceAccount.Balance);
        Assert.Equal(600m, destinationAccount.Balance);

        return message;
    }

    private static async Task<OutboxMessage?> WaitForProcessedOutboxMessageAsync(
        IServiceProvider services,
        Guid messageId,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            await using var scope = services.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<PaymentEngineDbContext>();

            var message = await dbContext.OutboxMessages
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate => candidate.Id == messageId);

            if (message?.ProcessedOnUtc is not null)
            {
                return message;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        return null;
    }

    private static async Task<BasicGetResult?> ReceiveMessageAsync(
        IChannel channel,
        string queue,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            var result = await channel.BasicGetAsync(queue, autoAck: true);
            if (result is not null)
            {
                return result;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        return null;
    }

    private async Task<IConnection> ConnectToRabbitMqAsync()
    {
        var factory = new ConnectionFactory
        {
            HostName = _rabbitMq.Host,
            Port = _rabbitMq.Port,
            UserName = _rabbitMq.User,
            Password = _rabbitMq.Secret,
            VirtualHost = "/",
            RequestedConnectionTimeout = TimeSpan.FromSeconds(10)
        };

        return await factory.CreateConnectionAsync();
    }
}

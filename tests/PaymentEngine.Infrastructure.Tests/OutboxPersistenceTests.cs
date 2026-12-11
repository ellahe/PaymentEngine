using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Application.Transfers.Events;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Domain.Services;
using PaymentEngine.Infrastructure.Outbox;
using PaymentEngine.Infrastructure.Persistence.Outbox;

namespace PaymentEngine.Infrastructure.Tests;

public sealed class OutboxPersistenceTests : IClassFixture<SqlServerFixture>
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly SqlServerFixture _fixture;

    public OutboxPersistenceTests(SqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Enqueue_WithActiveTransaction_CommitsAccountChangesAndOutboxMessageAtomically()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        destination.Credit(25m);
        await SeedAccountsAsync(source, destination);

        var eventType = $"test.transfer.completed.{Guid.NewGuid():N}";
        var integrationEvent = new TransferCompletedIntegrationEvent(
            source.Id.Value,
            destination.Id.Value,
            40m);

        await using (var dbContext = _fixture.CreateDbContext())
        {
            IUnitOfWork unitOfWork = dbContext;
            var sourceAccount = await dbContext.PaymentAccounts.SingleAsync(account => account.Id == source.Id);
            var destinationAccount = await dbContext.PaymentAccounts.SingleAsync(account => account.Id == destination.Id);
            var writer = new OutboxWriter(dbContext, TimeProvider.System);

            await unitOfWork.BeginTransactionAsync();

            new MoneyTransferService().Transfer(sourceAccount, destinationAccount, integrationEvent.Amount);
            writer.Enqueue(eventType, integrationEvent);

            // The writer must only track the message; it must not call SaveChanges itself.
            var entry = Assert.Single(dbContext.ChangeTracker.Entries<OutboxMessage>());
            Assert.Equal(EntityState.Added, entry.State);

            await unitOfWork.SaveChangesAsync();
            await unitOfWork.CommitTransactionAsync();
        }

        await using var verificationContext = _fixture.CreateDbContext();

        var reloadedSource = await verificationContext.PaymentAccounts
            .AsNoTracking()
            .SingleAsync(account => account.Id == source.Id);
        var reloadedDestination = await verificationContext.PaymentAccounts
            .AsNoTracking()
            .SingleAsync(account => account.Id == destination.Id);
        var outboxMessage = await verificationContext.OutboxMessages
            .AsNoTracking()
            .SingleAsync(message => message.EventType == eventType);

        Assert.Equal(60m, reloadedSource.Balance);
        Assert.Equal(65m, reloadedDestination.Balance);
        Assert.Equal(
            integrationEvent,
            JsonSerializer.Deserialize<TransferCompletedIntegrationEvent>(outboxMessage.Payload, SerializerOptions));
        Assert.Null(outboxMessage.ProcessedOnUtc);
        Assert.Null(outboxMessage.DeadLetteredOnUtc);
        Assert.Equal(0, outboxMessage.AttemptCount);
        Assert.Equal(outboxMessage.OccurredOnUtc, outboxMessage.NextAttemptUtc);
    }

    [Fact]
    public async Task Enqueue_WithRolledBackTransaction_RollsBackAccountChangesAndOutboxMessage()
    {
        var source = PaymentAccount.Create(PaymentAccountId.New());
        var destination = PaymentAccount.Create(PaymentAccountId.New());
        source.Credit(100m);
        await SeedAccountsAsync(source, destination);

        var eventType = $"test.transfer.rolledback.{Guid.NewGuid():N}";

        await using (var dbContext = _fixture.CreateDbContext())
        {
            IUnitOfWork unitOfWork = dbContext;
            var sourceAccount = await dbContext.PaymentAccounts.SingleAsync(account => account.Id == source.Id);
            var destinationAccount = await dbContext.PaymentAccounts.SingleAsync(account => account.Id == destination.Id);
            var writer = new OutboxWriter(dbContext, TimeProvider.System);

            await unitOfWork.BeginTransactionAsync();

            new MoneyTransferService().Transfer(sourceAccount, destinationAccount, 40m);
            writer.Enqueue(
                eventType,
                new TransferCompletedIntegrationEvent(source.Id.Value, destination.Id.Value, 40m));

            await unitOfWork.SaveChangesAsync();
            await unitOfWork.RollbackTransactionAsync();
        }

        await using var verificationContext = _fixture.CreateDbContext();

        var reloadedSource = await verificationContext.PaymentAccounts
            .AsNoTracking()
            .SingleAsync(account => account.Id == source.Id);
        var reloadedDestination = await verificationContext.PaymentAccounts
            .AsNoTracking()
            .SingleAsync(account => account.Id == destination.Id);

        Assert.Equal(100m, reloadedSource.Balance);
        Assert.Equal(0m, reloadedDestination.Balance);
        Assert.False(await verificationContext.OutboxMessages
            .AsNoTracking()
            .AnyAsync(message => message.EventType == eventType));
    }

    [Fact]
    public async Task Enqueue_WithoutActiveTransaction_ThrowsAndDoesNotTrackMessage()
    {
        var eventType = $"test.transfer.notransaction.{Guid.NewGuid():N}";

        await using (var dbContext = _fixture.CreateDbContext())
        {
            var writer = new OutboxWriter(dbContext, TimeProvider.System);

            var exception = Assert.Throws<InvalidOperationException>(() =>
                writer.Enqueue(
                    eventType,
                    new TransferCompletedIntegrationEvent(Guid.NewGuid(), Guid.NewGuid(), 1m)));

            Assert.Contains("active database transaction", exception.Message);
            Assert.Empty(dbContext.ChangeTracker.Entries<OutboxMessage>());
        }

        await using var verificationContext = _fixture.CreateDbContext();

        Assert.False(await verificationContext.OutboxMessages
            .AsNoTracking()
            .AnyAsync(message => message.EventType == eventType));
    }

    private async Task SeedAccountsAsync(params PaymentAccount[] accounts)
    {
        await using var dbContext = _fixture.CreateDbContext();
        dbContext.PaymentAccounts.AddRange(accounts);
        await dbContext.SaveChangesAsync();
    }
}

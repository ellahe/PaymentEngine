using System.Text.Json;
using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Application.Abstractions.Outbox;
using PaymentEngine.Infrastructure.Persistence;
using PaymentEngine.Infrastructure.Persistence.Outbox;

namespace PaymentEngine.Infrastructure.Outbox;

public sealed class OutboxWriter : IOutboxWriter
{
    // Use web-friendly JSON serialization defaults for integration events.
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly PaymentEngineDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public OutboxWriter(PaymentEngineDbContext dbContext, TimeProvider timeProvider)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public void Enqueue(string eventType, IIntegrationEvent integrationEvent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        ArgumentNullException.ThrowIfNull(integrationEvent);
        // Ensure the Outbox message is added within the business transaction.
        if (_dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Outbox messages must be enqueued inside an active database transaction.");
        }
        // Capture the event creation time in UTC.
        var occurredOnUtc = _timeProvider.GetUtcNow();
        // Defer persistence to the transaction behavior to save all changes atomically.
        _dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            EventType = eventType,
            Payload = JsonSerializer.Serialize(integrationEvent, integrationEvent.GetType(), SerializerOptions),
            OccurredOnUtc = occurredOnUtc,
            NextAttemptUtc = occurredOnUtc,
            AttemptCount = 0
        });
    }
}

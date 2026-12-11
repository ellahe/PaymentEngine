
namespace PaymentEngine.Infrastructure.Persistence.Outbox;

public sealed class OutboxMessage
{
    // Unique identifier of the Outbox message.
    public Guid Id { get; set; }

    // Identifies the integration event type.
    public string EventType { get; set; } = string.Empty;

    // Serialized integration event payload.
    public string Payload { get; set; } = string.Empty;

    // UTC timestamp when the event occurred.
    public DateTimeOffset OccurredOnUtc { get; set; }

    // Earliest UTC time when the message can be retried.
    public DateTimeOffset NextAttemptUtc { get; set; }

    // UTC timestamp when the message was successfully published.
    public DateTimeOffset? ProcessedOnUtc { get; set; }

    // UTC timestamp when the message was moved to dead-letter state.
    public DateTimeOffset? DeadLetteredOnUtc { get; set; }

    // Number of publishing attempts made so far.
    public int AttemptCount { get; set; }

    // Identifies the worker currently holding the message lease.
    public Guid? LockId { get; set; }

    // UTC expiration time of the current message lease.
    public DateTimeOffset? LockedUntilUtc { get; set; }

    // Details of the most recent publishing failure.
    public string? LastError { get; set; }

    // Identifier of the related domain aggregate, if applicable.
    public Guid? AggregateId { get; set; }

    // Identifier used to correlate related operations across services.
    public Guid? CorrelationId { get; set; }
}

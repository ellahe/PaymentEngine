using PaymentEngine.Application.Abstractions.Messaging;

namespace PaymentEngine.Application.Transfers.Events;

public static class TransferEventTypes
{
    public const string TransferCompleted = "transfer.completed";
}

public sealed record TransferCompletedIntegrationEvent(
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount) : IIntegrationEvent;

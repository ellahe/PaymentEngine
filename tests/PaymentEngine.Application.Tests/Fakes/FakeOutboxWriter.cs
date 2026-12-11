using PaymentEngine.Application.Abstractions.Messaging;
using PaymentEngine.Application.Abstractions.Outbox;

namespace PaymentEngine.Application.Tests.Fakes;

internal sealed class FakeOutboxWriter : IOutboxWriter
{
    public List<EnqueuedOutboxMessage> Messages { get; } = new();

    public void Enqueue(string eventType, IIntegrationEvent integrationEvent)
    {
        Messages.Add(new EnqueuedOutboxMessage(eventType, integrationEvent));
    }

    public sealed record EnqueuedOutboxMessage(string EventType, IIntegrationEvent IntegrationEvent);
}

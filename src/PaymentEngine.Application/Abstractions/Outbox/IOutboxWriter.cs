using PaymentEngine.Application.Abstractions.Messaging;

namespace PaymentEngine.Application.Abstractions.Outbox;

public interface IOutboxWriter
{
    void Enqueue(string eventType, IIntegrationEvent integrationEvent);
}

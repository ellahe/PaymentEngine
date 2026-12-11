using PaymentEngine.Application.Abstractions.Messaging;

namespace PaymentEngine.Api.Tests;

internal sealed class FakeIntegrationEventPublisher : IIntegrationEventPublisher
{
    public Task PublishAsync(
        Guid messageId,
        string eventType,
        string payload,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}

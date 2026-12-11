using PaymentEngine.Api.Idempotency;

namespace PaymentEngine.Api;

public static class IdempotencyServiceCollectionExtensions
{
    public static IServiceCollection AddApiIdempotency(this IServiceCollection services)
    {
        // IdempotencyMiddleware is activated by the middleware pipeline, not DI.
        return services;
    }
}

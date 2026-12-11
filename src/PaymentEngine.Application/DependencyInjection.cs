using MediatR;
using Microsoft.Extensions.DependencyInjection;
using PaymentEngine.Application.Behaviors;
using PaymentEngine.Application.Transfers.Commands;
using PaymentEngine.Domain.Services;

namespace PaymentEngine.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddMediatR(configuration =>
        {
            configuration.RegisterServicesFromAssemblyContaining<TransferMoneyCommand>();
            configuration.AddOpenBehavior(typeof(TransactionBehavior<,>));
        });

        services.AddScoped<MoneyTransferService>();

        return services;
    }
}

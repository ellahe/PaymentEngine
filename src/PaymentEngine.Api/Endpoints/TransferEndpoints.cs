using MediatR;
using PaymentEngine.Api.Contracts.Transfers;
using PaymentEngine.Application.Transfers.Commands;

namespace PaymentEngine.Api.Endpoints;

public static class TransferEndpoints
{
    public static IEndpointRouteBuilder MapTransferEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/transfers", async (
            TransferMoneyRequest request,
            ISender sender,
            CancellationToken cancellationToken) =>
        {
            var command = new TransferMoneyCommand(
                request.SourceAccountId,
                request.DestinationAccountId,
                request.Amount);

            await sender.Send(command, cancellationToken);

            return Results.NoContent();
        });

        return app;
    }
}

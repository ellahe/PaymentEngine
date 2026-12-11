using MediatR;
using PaymentEngine.Application.Abstractions;

namespace PaymentEngine.Application.Transfers.Commands;

public sealed record TransferMoneyCommand(Guid SourceAccountId, Guid DestinationAccountId, decimal Amount)
    : IRequest, ITransactionalCommand;

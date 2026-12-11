using MediatR;
using PaymentEngine.Application.Abstractions;
using PaymentEngine.Application.Abstractions.Outbox;
using PaymentEngine.Application.Exceptions;
using PaymentEngine.Application.Transfers.Events;
using PaymentEngine.Domain.Accounts;
using PaymentEngine.Domain.Services;

namespace PaymentEngine.Application.Transfers.Commands;

public sealed class TransferMoneyCommandHandler : IRequestHandler<TransferMoneyCommand>
{
    private readonly IPaymentAccountRepository _paymentAccountRepository;
    private readonly MoneyTransferService _moneyTransferService;
    private readonly IOutboxWriter _outboxWriter;

    public TransferMoneyCommandHandler(
        IPaymentAccountRepository paymentAccountRepository,
        MoneyTransferService moneyTransferService,
        IOutboxWriter outboxWriter)
    {
        _paymentAccountRepository = paymentAccountRepository;
        _moneyTransferService = moneyTransferService;
        _outboxWriter = outboxWriter;
    }

    public async Task Handle(TransferMoneyCommand request, CancellationToken cancellationToken)
    {
        var sourceAccountId = new PaymentAccountId(request.SourceAccountId);
        var destinationAccountId = new PaymentAccountId(request.DestinationAccountId);

        var sourceAccount = await _paymentAccountRepository.GetByIdAsync(sourceAccountId, cancellationToken);
        if (sourceAccount is null)
        {
            throw new AccountNotFoundException(sourceAccountId);
        }

        var destinationAccount = await _paymentAccountRepository.GetByIdAsync(destinationAccountId, cancellationToken);
        if (destinationAccount is null)
        {
            throw new AccountNotFoundException(destinationAccountId);
        }

        _moneyTransferService.Transfer(sourceAccount, destinationAccount, request.Amount);

        _outboxWriter.Enqueue(
            TransferEventTypes.TransferCompleted,
            new TransferCompletedIntegrationEvent(
                sourceAccountId.Value,
                destinationAccountId.Value,
                request.Amount));
    }
}

namespace PaymentEngine.Api.Contracts.Transfers;

public sealed record TransferMoneyRequest(Guid SourceAccountId, Guid DestinationAccountId, decimal Amount);

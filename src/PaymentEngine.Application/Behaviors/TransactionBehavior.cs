using MediatR;
using PaymentEngine.Application.Abstractions;

namespace PaymentEngine.Application.Behaviors;

public sealed class TransactionBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    private readonly IUnitOfWork _unitOfWork;

    public TransactionBehavior(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }


    public async Task<TResponse> Handle(
    TRequest request,
    RequestHandlerDelegate<TResponse> next,
    CancellationToken cancellationToken)
    {
        // Skip transaction management for non-transactional requests.
        if (request is not ITransactionalCommand)
        {
            return await next();
        }
        // Start a transaction to ensure all related database changes are atomic.
        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            var response = await next();

            await _unitOfWork.SaveChangesAsync(cancellationToken);

            await _unitOfWork.CommitTransactionAsync(cancellationToken);

            return response;
        }
        catch (Exception originalException)
        {
            await RollbackAsync(originalException, cancellationToken);
            throw;
        }
    }
    // Preserve both the original failure and any rollback failure.
    private async Task RollbackAsync(Exception originalException, CancellationToken cancellationToken)
    {
        try
        {
            await _unitOfWork.RollbackTransactionAsync(cancellationToken);
        }
        catch (Exception rollbackException)
        {
            throw new AggregateException(
                "The request failed and rolling back the transaction also failed.",
                originalException,
                rollbackException);
        }
    }
}

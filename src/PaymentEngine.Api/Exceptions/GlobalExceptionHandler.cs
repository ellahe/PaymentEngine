using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentEngine.Application.Exceptions;
using PaymentEngine.Domain.Exceptions;

namespace PaymentEngine.Api.Exceptions;

public sealed class GlobalExceptionHandler : IExceptionHandler
{
    private readonly ILogger<GlobalExceptionHandler> _logger;

    public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
    {
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (statusCode, title, detail) = exception switch
        {
            AccountNotFoundException accountNotFoundException => (
                StatusCodes.Status404NotFound,
                "Account not found",
                accountNotFoundException.Message),
            InsufficientFundsException insufficientFundsException => (
                StatusCodes.Status409Conflict,
                "Insufficient funds",
                insufficientFundsException.Message),
            DbUpdateConcurrencyException => (
                StatusCodes.Status409Conflict,
                "Concurrency conflict",
                "The account was modified by another operation. Please retry the request."),
            SameAccountTransferException sameAccountTransferException => (
                StatusCodes.Status400BadRequest,
                "Invalid transfer",
                sameAccountTransferException.Message),
            NonPositiveTransactionAmountException nonPositiveTransactionAmountException => (
                StatusCodes.Status400BadRequest,
                "Invalid transfer amount",
                nonPositiveTransactionAmountException.Message),
            InvalidTransactionAmountPrecisionException invalidTransactionAmountPrecisionException => (
                StatusCodes.Status400BadRequest,
                "Invalid transfer amount",
                invalidTransactionAmountPrecisionException.Message),
            _ => (
                StatusCodes.Status500InternalServerError,
                "Internal server error",
                "An unexpected error occurred.")
        };

        if (statusCode == StatusCodes.Status500InternalServerError)
        {
            _logger.LogError(exception, "An unhandled exception occurred while processing the request.");
        }

        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail,
            Type = $"https://httpstatuses.com/{statusCode}",
            Instance = httpContext.Request.Path
        };

        httpContext.Response.StatusCode = statusCode;
        await httpContext.Response.WriteAsJsonAsync(problemDetails, cancellationToken: cancellationToken);

        return true;
    }
}

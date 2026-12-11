using PaymentEngine.Domain.Exceptions;

namespace PaymentEngine.Domain.Accounts;

public readonly record struct PaymentAccountId
{
    public PaymentAccountId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new InvalidPaymentAccountIdException();
        }

        Value = value;
    }

    public Guid Value { get; }

    public static PaymentAccountId New() => new(Guid.NewGuid());

    public static PaymentAccountId FromGuid(Guid value) => new(value);

    public override string ToString() => Value.ToString();
}

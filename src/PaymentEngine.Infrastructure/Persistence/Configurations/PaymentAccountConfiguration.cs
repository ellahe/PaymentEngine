using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentEngine.Domain.Accounts;

namespace PaymentEngine.Infrastructure.Persistence.Configurations;

public sealed class PaymentAccountConfiguration : IEntityTypeConfiguration<PaymentAccount>
{
    public void Configure(EntityTypeBuilder<PaymentAccount> builder)
    {
        builder.ToTable("PaymentAccounts");

        builder.HasKey(account => account.Id);

        builder.Property(account => account.Id)
            .HasConversion(
                id => id.Value,
                value => new PaymentAccountId(value))
            .ValueGeneratedNever();

        builder.Property(account => account.Balance)
            .HasPrecision(18, 2)
            .IsRequired();

        builder.Property<byte[]>("RowVersion")
            .IsRowVersion();

        builder.UsePropertyAccessMode(PropertyAccessMode.Property);
    }
}

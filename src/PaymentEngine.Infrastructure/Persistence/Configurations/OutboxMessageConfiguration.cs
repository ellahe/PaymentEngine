using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PaymentEngine.Infrastructure.Persistence.Outbox;

namespace PaymentEngine.Infrastructure.Persistence.Configurations;

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");

        builder.HasKey(message => message.Id);

        builder.Property(message => message.Id)
            .ValueGeneratedNever();

        builder.Property(message => message.EventType)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(message => message.Payload)
            .IsRequired();

        builder.Property(message => message.OccurredOnUtc)
            .HasPrecision(3)
            .IsRequired();

        builder.Property(message => message.NextAttemptUtc)
            .HasPrecision(3)
            .IsRequired();

        builder.Property(message => message.ProcessedOnUtc)
            .HasPrecision(3);

        builder.Property(message => message.DeadLetteredOnUtc)
            .HasPrecision(3);

        builder.Property(message => message.AttemptCount)
            .HasDefaultValue(0)
            .IsRequired();

        builder.Property(message => message.LockId);

        builder.Property(message => message.LockedUntilUtc)
            .HasPrecision(3);

        builder.Property(message => message.LastError)
            .HasMaxLength(4000);

        builder.Property(message => message.AggregateId);

        builder.Property(message => message.CorrelationId);

        builder.HasIndex(message => new { message.NextAttemptUtc, message.OccurredOnUtc })
            .HasDatabaseName("IX_OutboxMessages_Pending")
            .HasFilter("[ProcessedOnUtc] IS NULL AND [DeadLetteredOnUtc] IS NULL")
            .IncludeProperties(message => message.LockedUntilUtc);
    }
}

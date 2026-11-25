using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MiniMes.Domain.Integration;

namespace MiniMes.Infrastructure.Persistence.Configurations;

// M8: the ERP interface tables. Statuses as text (readable in SSMS while debugging an interface at night).
public class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessage>
{
    public void Configure(EntityTypeBuilder<InboxMessage> b)
    {
        b.ToTable("InboxMessages", t => t.HasCheckConstraint("CK_InboxMessages_Attempts", "[Attempts] >= 1"));
        // The idempotency of rule I2 is this key: a second insert of the same MessageId fails.
        // A random GUID as the clustered key splits pages; at a few dozen ERP orders a day that does not matter.
        // (At machine-data volume it would: ScanLog/MachineEvent use bigint identity keys.)
        b.HasKey(x => x.MessageId);
        b.HasIndex(x => new { x.Status, x.ReceivedAt });   // the monitor: failed messages, newest first

        b.Property(x => x.MessageType).HasMaxLength(InboxMessage.MessageTypeMaxLength).IsUnicode(false);
        b.Property(x => x.Source).HasMaxLength(InboxMessage.SourceMaxLength);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.ErrorCode).HasMaxLength(InboxMessage.ErrorCodeMaxLength).IsUnicode(false);
        b.Property(x => x.ErrorText).HasMaxLength(InboxMessage.ErrorTextMaxLength);
        b.Property(x => x.ResultRef).HasMaxLength(InboxMessage.ResultRefMaxLength);
        b.Property(x => x.LastManualAction).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.LastManualBy).HasMaxLength(100);
        b.Property(x => x.LastManualReason).HasMaxLength(500);
        b.Property(x => x.RowVersion).IsRowVersion();   // two admins reprocessing the same message: one wins
        b.Ignore(x => x.IsResolved);
    }
}

public class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> b)
    {
        b.ToTable("OutboxMessages", t => t.HasCheckConstraint("CK_OutboxMessages_Attempts", "[Attempts] >= 0"));
        b.HasIndex(x => x.MessageId).IsUnique();
        // Rule I10: one goods issue and one confirmation per WO, however many times Complete runs.
        // Answers to the ERP (ErpAck) are excluded: one order may be refused more than once.
        b.HasIndex(x => new { x.MessageType, x.AggregateKey }).IsUnique()
         .HasFilter("[MessageType] <> 'ErpAck'")
         .HasDatabaseName("UX_OutboxMessages_TypePerAggregate");
        // The dispatcher's query every 2 s: due Pending rows. Filtered, so it stays tiny however big the table gets.
        b.HasIndex(x => x.NextAttemptAt).IncludeProperties(x => x.AggregateKey)
         .HasFilter("[Status] = 'Pending'")
         .HasDatabaseName("IX_OutboxMessages_Due");
        // Rule I11: "is an earlier message of the same WO still waiting?" and the monitor's search by WoNo.
        b.HasIndex(x => new { x.AggregateKey, x.Id });
        b.HasIndex(x => new { x.Status, x.CreatedAt });   // the monitor

        b.Property(x => x.MessageType).HasMaxLength(OutboxMessage.MessageTypeMaxLength).IsUnicode(false);
        b.Property(x => x.AggregateKey).HasMaxLength(OutboxMessage.AggregateKeyMaxLength);
        b.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.LastError).HasMaxLength(OutboxMessage.ErrorMaxLength);
        b.Property(x => x.AckCode).HasMaxLength(OutboxMessage.AckCodeMaxLength).IsUnicode(false);
        b.Property(x => x.AckText).HasMaxLength(OutboxMessage.AckTextMaxLength);
        b.Property(x => x.LastManualAction).HasConversion<string>().HasMaxLength(20);
        b.Property(x => x.LastManualBy).HasMaxLength(100);
        b.Property(x => x.LastManualReason).HasMaxLength(500);
        b.Property(x => x.RowVersion).IsRowVersion();   // the dispatcher and a person's Resend never overwrite each other
        b.Ignore(x => x.IsResolved);
        b.Ignore(x => x.NeedsAttention);
    }
}

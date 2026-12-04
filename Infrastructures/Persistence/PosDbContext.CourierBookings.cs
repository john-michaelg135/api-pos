using Domains.Entities;
using Microsoft.EntityFrameworkCore;

namespace Infrastructures.Persistence;

/// <summary>Lalamove bookings linked to institutional shipments (issue #31).</summary>
public partial class PosDbContext
{
    private static void ConfigureCourierBookings(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CourierBooking>(entity =>
        {
            entity.ToTable("CourierBookings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.Provider).IsRequired().HasMaxLength(30);
            entity.Property(e => e.ProviderOrderId).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Status).HasMaxLength(30);
            entity.Property(e => e.LastSyncError).HasMaxLength(40);
            entity.Property(e => e.LinkedByName).HasMaxLength(200);
            entity.Property(e => e.Version).IsConcurrencyToken();
            // One shipment per POS order.
            entity.HasIndex(e => e.OrderId).IsUnique().HasDatabaseName(CourierBookingIndexes.Order);
            // The reconciler scans open bookings.
            entity.HasIndex(e => new { e.Status, e.LastCheckedAt });

            entity.HasOne(e => e.Order)
                .WithMany()
                .HasForeignKey(e => e.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CourierBookingReference>(entity =>
        {
            entity.ToTable("CourierBookingReferences");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.ProviderOrderId).IsRequired().HasMaxLength(64);
            // A booking ID, current or replaced, belongs to one shipment in all of POS.
            entity.HasIndex(e => e.ProviderOrderId).IsUnique().HasDatabaseName(CourierBookingIndexes.Reference);

            entity.HasOne(e => e.Booking)
                .WithMany(b => b.References)
                .HasForeignKey(e => e.BookingId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CourierBookingEvent>(entity =>
        {
            entity.ToTable("CourierBookingEvents");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.EventId).HasMaxLength(100);
            entity.Property(e => e.Source).IsRequired().HasMaxLength(20);
            entity.Property(e => e.EventType).IsRequired().HasMaxLength(40);
            entity.Property(e => e.ProviderOrderId).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Status).HasMaxLength(30);
            entity.Property(e => e.Note).HasMaxLength(300);
            // A webhook delivered twice (retry, concurrent redelivery) is stored and applied once.
            entity.HasIndex(e => e.EventId).IsUnique().HasDatabaseName(CourierBookingIndexes.Event);
            entity.HasIndex(e => new { e.BookingId, e.ReceivedAt });

            entity.HasOne(e => e.Booking)
                .WithMany(b => b.Events)
                .HasForeignKey(e => e.BookingId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}

/// <summary>Constraint names the courier tracking service maps to a refusal or a duplicate.</summary>
public static class CourierBookingIndexes
{
    public const string Order = "IX_CourierBookings_OrderId";
    public const string Reference = "IX_CourierBookingReferences_ProviderOrderId";
    public const string Event = "IX_CourierBookingEvents_EventId";
}

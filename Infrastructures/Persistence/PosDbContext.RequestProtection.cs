using Domains.Entities;
using Microsoft.EntityFrameworkCore;

namespace Infrastructures.Persistence;

/// <summary>Issue #66: recorded decisions, shared rate-limit buckets and PROBE generation leases.</summary>
public partial class PosDbContext
{
    public DbSet<OperationRecord> OperationRecords { get; set; }
    public DbSet<RateLimitBucket> RateLimitBuckets { get; set; }
    public DbSet<ProbeGenerationLease> ProbeGenerationLeases { get; set; }

    private static void ConfigureRequestProtection(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OperationRecord>(entity =>
        {
            entity.ToTable("OperationRecords");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.OperationKey).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Action).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Target).IsRequired().HasMaxLength(64);
            entity.Property(e => e.InputHash).IsRequired().HasMaxLength(64);
            entity.Property(e => e.ActorId).HasMaxLength(100);
            entity.Property(e => e.ResultRef).HasMaxLength(64);
            entity.HasIndex(e => e.OperationKey).IsUnique().HasDatabaseName(RequestProtectionIndexes.OperationKey);
            entity.HasIndex(e => e.CreatedAt);
        });

        modelBuilder.Entity<RateLimitBucket>(entity =>
        {
            entity.ToTable("RateLimitBuckets");
            entity.HasKey(e => e.Key);
            entity.Property(e => e.Key).HasMaxLength(300);
            entity.Property(e => e.Holder).HasMaxLength(100);
            entity.HasIndex(e => e.ResetAt);
        });

        modelBuilder.Entity<ProbeGenerationLease>(entity =>
        {
            entity.ToTable("ProbeGenerationLeases");
            entity.HasKey(e => e.LeaseId);
            entity.Property(e => e.Purpose).IsRequired().HasMaxLength(32);
            entity.Property(e => e.Holder).HasMaxLength(100);
            entity.HasIndex(e => e.ExpiresAt);
        });
    }
}

public static class RequestProtectionIndexes
{
    public const string OperationKey = "IX_OperationRecords_OperationKey";
}

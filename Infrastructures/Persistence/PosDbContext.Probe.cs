using Domains.Entities;
using Microsoft.EntityFrameworkCore;

namespace Infrastructures.Persistence;

/// <summary>Probe: stored morning runs, per-person dismissals and answers, and alert explanations (issue #39).</summary>
public partial class PosDbContext
{
    public DbSet<ProbeInsightRun> ProbeInsightRuns { get; set; }
    public DbSet<ProbeInsightDismissal> ProbeInsightDismissals { get; set; }
    public DbSet<ProbeInsightFeedback> ProbeInsightFeedback { get; set; }
    public DbSet<ProbeUnusualDismissal> ProbeUnusualDismissals { get; set; }
    public DbSet<ProbeUnusualExplanation> ProbeUnusualExplanations { get; set; }
    public DbSet<ProbeAdvisorMessage> ProbeAdvisorMessages { get; set; }

    private static void ConfigureProbe(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProbeInsightRun>(entity =>
        {
            entity.ToTable("ProbeInsightRuns");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.Figures).IsRequired().HasColumnType("jsonb");
            entity.Property(e => e.Insights).IsRequired().HasColumnType("jsonb");
            entity.Property(e => e.SummaryConfidence).HasMaxLength(10);
            entity.Property(e => e.Model).HasMaxLength(120);
            // One stored result per Philippine day, period and scope; a rerun that day replaces it.
            entity.HasIndex(e => new { e.RunDay, e.PeriodDays, e.ScopeLocationId }).IsUnique();
            entity.HasIndex(e => new { e.PeriodDays, e.ScopeLocationId, e.RunDay });
        });

        modelBuilder.Entity<ProbeInsightDismissal>(entity =>
        {
            entity.ToTable("ProbeInsightDismissals");
            entity.HasKey(e => new { e.StaffId, e.InsightKey });
            entity.Property(e => e.StaffId).HasMaxLength(100);
            entity.Property(e => e.StaffName).HasMaxLength(200);
            entity.Property(e => e.InsightKey).HasMaxLength(200);
            entity.Property(e => e.Numbers).IsRequired().HasColumnType("jsonb");
        });

        modelBuilder.Entity<ProbeInsightFeedback>(entity =>
        {
            entity.ToTable("ProbeInsightFeedback");
            entity.HasKey(e => new { e.StaffId, e.RunId, e.InsightKey });
            entity.Property(e => e.StaffId).HasMaxLength(100);
            entity.Property(e => e.StaffName).HasMaxLength(200);
            entity.Property(e => e.InsightKey).HasMaxLength(200);
            entity.HasOne<ProbeInsightRun>()
                .WithMany()
                .HasForeignKey(e => e.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProbeUnusualDismissal>(entity =>
        {
            entity.ToTable("ProbeUnusualDismissals");
            entity.HasKey(e => new { e.StaffId, e.AlertKey });
            entity.Property(e => e.StaffId).HasMaxLength(100);
            entity.Property(e => e.AlertKey).HasMaxLength(200);
            entity.Property(e => e.Numbers).IsRequired().HasColumnType("jsonb");
        });

        modelBuilder.Entity<ProbeUnusualExplanation>(entity =>
        {
            entity.ToTable("ProbeUnusualExplanations");
            entity.HasKey(e => e.AlertKey);
            entity.Property(e => e.AlertKey).HasMaxLength(200);
            entity.Property(e => e.Numbers).IsRequired().HasColumnType("jsonb");
            entity.Property(e => e.Why).HasMaxLength(300);
            entity.Property(e => e.WhatToDo).HasMaxLength(300);
            entity.Property(e => e.Model).HasMaxLength(120);
        });

        // Copilot (issue #46): one row per question, for review and the daily cap.
        modelBuilder.Entity<ProbeAdvisorMessage>(entity =>
        {
            entity.ToTable("ProbeAdvisorMessages");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.StaffId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.StaffName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Question).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.Intent).HasMaxLength(20);
            entity.Property(e => e.Tools).IsRequired().HasColumnType("jsonb");
            entity.Property(e => e.Restock).IsRequired().HasColumnType("jsonb");
            entity.Property(e => e.Model).HasMaxLength(120);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(10);
            entity.Property(e => e.OperationId).IsRequired().HasMaxLength(120);
            entity.HasIndex(e => e.OperationId).IsUnique();
            entity.HasIndex(e => new { e.StaffId, e.CreatedAt }).IsDescending(false, true);
            entity.ToTable(t => t.HasCheckConstraint("CK_ProbeAdvisorMessages_Status", "\"Status\" IN ('pending', 'answered')"));
        });
    }
}

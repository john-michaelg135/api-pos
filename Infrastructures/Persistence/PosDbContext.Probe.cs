using Domains.Entities;
using Microsoft.EntityFrameworkCore;

namespace Infrastructures.Persistence;

/// <summary>Probe: stored morning runs, per-person dismissals and answers, alert explanations (issue #39) and anomaly alerts (issue #49).</summary>
public partial class PosDbContext
{
    public DbSet<ProbeInsightRun> ProbeInsightRuns { get; set; }
    public DbSet<ProbeInsightDismissal> ProbeInsightDismissals { get; set; }
    public DbSet<ProbeInsightFeedback> ProbeInsightFeedback { get; set; }
    public DbSet<ProbeUnusualDismissal> ProbeUnusualDismissals { get; set; }
    public DbSet<ProbeUnusualExplanation> ProbeUnusualExplanations { get; set; }
    public DbSet<ProbeAdvisorMessage> ProbeAdvisorMessages { get; set; }
    public DbSet<ProbeAnomalyAlert> ProbeAnomalyAlerts { get; set; }
    public DbSet<ProbeAnomalyScanState> ProbeAnomalyScanStates { get; set; }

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

        // Anomaly alerts (issue #49): raised by the POS scan, one row per dedup key, shared review status.
        modelBuilder.Entity<ProbeAnomalyAlert>(entity =>
        {
            entity.ToTable("ProbeAnomalyAlerts");
            entity.HasKey(e => e.AlertId);
            entity.Property(e => e.AlertId).HasMaxLength(20);
            entity.Property(e => e.DedupKey).IsRequired().HasMaxLength(300);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Risk).IsRequired().HasMaxLength(10);
            entity.Property(e => e.Reason).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.Segment).HasMaxLength(20);
            entity.Property(e => e.OrderNumber).HasMaxLength(100);
            entity.Property(e => e.Amount).HasPrecision(14, 2);
            entity.Property(e => e.CashierId).HasMaxLength(100);
            entity.Property(e => e.CashierName).HasMaxLength(200);
            entity.Property(e => e.LocationName).HasMaxLength(200);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(10);
            entity.Property(e => e.StatusChangedBy).HasMaxLength(100);
            entity.Property(e => e.StatusChangedByName).HasMaxLength(200);
            entity.Property(e => e.Details).IsRequired().HasColumnType("jsonb");
            entity.Property(e => e.Source).IsRequired().HasMaxLength(10);
            entity.Property(e => e.ModelArtifactId).HasMaxLength(120);
            entity.HasIndex(e => e.DedupKey).IsUnique();
            entity.HasIndex(e => new { e.LocationId, e.OccurredAt }).IsDescending(false, true);
            entity.HasIndex(e => e.OccurredAt).IsDescending();
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("CK_ProbeAnomalyAlerts_Status", "\"Status\" IN ('New', 'Reviewed', 'Dismissed')");
                t.HasCheckConstraint("CK_ProbeAnomalyAlerts_Risk", "\"Risk\" IN ('Low', 'Medium', 'High')");
            });
        });

        modelBuilder.Entity<ProbeAnomalyScanState>(entity =>
        {
            entity.ToTable("ProbeAnomalyScanStates");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasMaxLength(20);
            entity.Property(e => e.HistoryModelArtifactId).HasMaxLength(120);
            entity.Property(e => e.ModelArtifactId).HasMaxLength(120);
            entity.Property(e => e.LastError).HasMaxLength(500);
            entity.Property(e => e.ModelProblem).HasMaxLength(300);
        });
    }
}

using Microsoft.EntityFrameworkCore;
using Domains.Entities;

namespace Infrastructures.Persistence;

public partial class PosDbContext : DbContext
{
    public PosDbContext(DbContextOptions<PosDbContext> options) : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        ConfigureCourierBookings(modelBuilder);
        ConfigureProbe(modelBuilder);
        ConfigureRequestProtection(modelBuilder);

        // ── Product ──
        modelBuilder.Entity<Product>(entity =>
        {
            entity.HasKey(e => e.ProductId);
            entity.Property(e => e.ProductId).UseIdentityByDefaultColumn();
            entity.Property(e => e.ProductName).IsRequired().HasMaxLength(150);
            entity.Property(e => e.ProductCategory).IsRequired().HasMaxLength(100);
            entity.Property(e => e.ProductDescription).HasColumnType("text");
            entity.Property(e => e.ProductImage).HasMaxLength(255);
            entity.Property(e => e.ScmsProductId).HasMaxLength(100);
            entity.Property(e => e.IsActive).IsRequired().HasDefaultValue(true);

            entity.HasMany(e => e.Variations)
                .WithOne(v => v.Product)
                .HasForeignKey(v => v.ProductId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── ProductVariation ──
        modelBuilder.Entity<ProductVariation>(entity =>
        {
            entity.HasKey(e => e.VariationId);
            entity.Property(e => e.VariationId).UseIdentityByDefaultColumn();
            entity.Property(e => e.VariationName).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Sku).HasMaxLength(100);
            entity.Property(e => e.IsActive).IsRequired().HasDefaultValue(true);

            // Reconciliation: SKU should be unique when present (filtered unique index).
            entity.HasIndex(e => e.Sku).IsUnique().HasFilter("\"Sku\" IS NOT NULL");

            entity.HasMany(e => e.ProductPrices)
                .WithOne(p => p.ProductVariation)
                .HasForeignKey(p => p.VariationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.PriceHistories)
                .WithOne(h => h.ProductVariation)
                .HasForeignKey(h => h.VariationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.OrderItems)
                .WithOne(oi => oi.ProductVariation)
                .HasForeignKey(oi => oi.VariationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // ── ProductPrice (current active prices) ──
        modelBuilder.Entity<ProductPrice>(entity =>
        {
            entity.HasKey(e => e.PriceId);
            entity.Property(e => e.PriceId).UseIdentityByDefaultColumn();
            entity.Property(e => e.Price).IsRequired().HasColumnType("numeric(10,2)");
            entity.Property(e => e.IsActive).IsRequired().HasDefaultValue(true);
            entity.Property(e => e.EffectiveFrom).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            // SetBy references users in auth_db — stored as plain int, no FK constraint
        });

        // ── PriceHistory (archived prices) ──
        modelBuilder.Entity<PriceHistory>(entity =>
        {
            entity.HasKey(e => e.HistoryId);
            entity.Property(e => e.HistoryId).UseIdentityByDefaultColumn();
            entity.Property(e => e.Price).IsRequired().HasColumnType("numeric(10,2)");
            entity.Property(e => e.EffectiveFrom).IsRequired();
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            // SetBy references users in auth_db — stored as plain int, no FK constraint
        });

        // ── Location ──
        modelBuilder.Entity<Location>(entity =>
        {
            entity.HasKey(e => e.LocationId);
            entity.Property(e => e.LocationId).UseIdentityByDefaultColumn();
            entity.Property(e => e.LocationName).IsRequired().HasMaxLength(100);
            entity.Property(e => e.LocationType).IsRequired().HasMaxLength(20);
            entity.Property(e => e.IsActive).IsRequired().HasDefaultValue(true);
            entity.Property(e => e.AllowMultipleEmployees).IsRequired().HasDefaultValue(false);
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasMany(e => e.Orders)
                .WithOne(o => o.Location)
                .HasForeignKey(o => o.LocationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // ── PosUserLocation (br-auth user → location assignment) ──
        modelBuilder.Entity<PosUserLocation>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.AuthUserId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.IsPrimary).IsRequired().HasDefaultValue(false);
            entity.Property(e => e.AssignedBy).HasMaxLength(100);
            entity.Property(e => e.AssignedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");

            // A user can be assigned to a location at most once.
            entity.HasIndex(e => new { e.AuthUserId, e.LocationId }).IsUnique();
            entity.HasIndex(e => e.AuthUserId);

            entity.HasOne(e => e.Location)
                .WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Order ──
        modelBuilder.Entity<Order>(entity =>
        {
            entity.HasKey(e => e.OrderId);
            entity.Property(e => e.OrderId).UseIdentityByDefaultColumn();
            entity.Property(e => e.OrderNumber).IsRequired().HasMaxLength(30);
            entity.Property(e => e.OrderType).IsRequired().HasMaxLength(20);
            entity.Property(e => e.OrderSource).IsRequired().HasMaxLength(30);
            entity.Property(e => e.DeliveryAddress).HasColumnType("text");
            
            // Institutional Normalized Address Fields
            entity.Property(e => e.InstitutionalStreet).HasMaxLength(255);
            entity.Property(e => e.InstitutionalCity).HasMaxLength(100);
            entity.Property(e => e.InstitutionalProvince).HasMaxLength(100);
            entity.Property(e => e.InstitutionalZipCode).HasMaxLength(20);

            entity.Property(e => e.ContactPerson).HasMaxLength(150);
            entity.Property(e => e.IsPreorder).IsRequired().HasDefaultValue(false);
            entity.Property(e => e.CustomVariationNotes).HasColumnType("text");

            // Dedicated Senior/PWD Fields Configuration
            entity.Property(e => e.SeniorPwdId).HasMaxLength(30);
            entity.Property(e => e.SeniorPwdName).HasMaxLength(150);
            entity.Property(e => e.SeniorPwdStreet).HasMaxLength(255);
            entity.Property(e => e.SeniorPwdBarangay).HasMaxLength(100);
            entity.Property(e => e.SeniorPwdCity).HasMaxLength(100);
            entity.Property(e => e.SeniorPwdProvince).HasMaxLength(100);
            entity.Property(e => e.SeniorPwdZipCode).HasMaxLength(20);
            entity.Property(e => e.SeniorPwdVerificationUrl).HasMaxLength(2048); // SeniorPwdIds.MaxVerificationUrlLength
            entity.Property(e => e.SeniorPwdType).HasMaxLength(10);
            entity.Property(e => e.SeniorPwdIdKey).HasMaxLength(30);
            entity.Property(e => e.SeniorPwdDiscountKind).HasMaxLength(10);
            entity.Property(e => e.SeniorPwdLimitPer).HasMaxLength(10);
            entity.Property(e => e.SeniorPwdDiscountAmount).HasColumnType("numeric(12,2)");
            entity.Property(e => e.SeniorPwdAllowanceUsed).HasColumnType("numeric(12,2)");
            entity.Property(e => e.SeniorPwdReductionReason).HasMaxLength(20);
            entity.Property(e => e.ClientRequestId).HasMaxLength(64);
            entity.HasIndex(e => e.ClientRequestId).IsUnique().HasFilter("\"ClientRequestId\" IS NOT NULL");
            // Allowance lookups: this ID's discounts in the current period.
            entity.HasIndex(e => new { e.SeniorPwdIdKey, e.CreatedAt }).HasFilter("\"SeniorPwdIdKey\" IS NOT NULL");
            entity.Property(e => e.PaymentMethod).IsRequired().HasMaxLength(20);
            entity.Property(e => e.PaymentStatus).IsRequired().HasMaxLength(20);
            entity.Property(e => e.OrderStatus).IsRequired().HasMaxLength(30);
            entity.Property(e => e.TotalAmount).IsRequired().HasColumnType("numeric(12,2)");
            entity.Property(e => e.AmountTendered).HasColumnType("numeric(12,2)");
            entity.Property(e => e.ChangeAmount).HasColumnType("numeric(12,2)");
            entity.Property(e => e.KeptChange).HasColumnType("numeric(12,2)");
            entity.Property(e => e.RejectionRemarks).HasColumnType("text");
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            // SubmittedBy, ApprovedBy reference users in auth_db — stored as plain int, no FK constraint

            entity.HasIndex(e => e.OrderNumber).IsUnique();
            // Date-range lookups for the owner dashboard and sales reports.
            entity.HasIndex(e => e.CreatedAt);
            entity.HasIndex(e => e.ApprovedAt);

            entity.HasMany(e => e.OrderItems)
                .WithOne(oi => oi.Order)
                .HasForeignKey(oi => oi.OrderId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.Payments)
                .WithOne(p => p.Order)
                .HasForeignKey(p => p.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── Payment ──
        modelBuilder.Entity<Payment>(entity =>
        {
            entity.HasKey(e => e.PaymentId);
            entity.Property(e => e.PaymentId).UseIdentityByDefaultColumn();
            entity.Property(e => e.AmountPaid).IsRequired().HasColumnType("numeric(12,2)");
            entity.Property(e => e.PaymentChannel).IsRequired().HasMaxLength(50);
            entity.Property(e => e.GatewayReferenceNumber).HasMaxLength(100);
            entity.Property(e => e.PaymentStatus).IsRequired().HasMaxLength(30);
            entity.Property(e => e.PaidAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.HasIndex(e => e.PaidAt);
        });

        // ── OrderItem ──
        modelBuilder.Entity<OrderItem>(entity =>
        {
            entity.HasKey(e => e.ItemId);
            entity.Property(e => e.ItemId).UseIdentityByDefaultColumn();
            entity.Property(e => e.Quantity).IsRequired();
            entity.Property(e => e.UnitPrice).IsRequired().HasColumnType("numeric(10,2)");
            entity.Property(e => e.Subtotal).IsRequired().HasColumnType("numeric(12,2)");
            entity.Property(e => e.SeniorPwdDiscount).HasColumnType("numeric(10,2)");
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        // ── Senior/PWD discount rule (issue #17): one row, same contract and checks as CRMS ──
        modelBuilder.Entity<SeniorPwdDiscountSetting>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.DiscountKind).IsRequired().HasMaxLength(10);
            entity.Property(e => e.LimitPer).IsRequired().HasMaxLength(10);
            entity.Property(e => e.ChangedById).HasMaxLength(100);
            entity.Property(e => e.ChangedByName).HasMaxLength(150);
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("CK_SeniorPwdDiscountSettings_Singleton", "\"Id\" = 1");
                t.HasCheckConstraint("CK_SeniorPwdDiscountSettings_Kind", "\"DiscountKind\" IN ('percent', 'pesos')");
                t.HasCheckConstraint("CK_SeniorPwdDiscountSettings_Per", "\"LimitPer\" IN ('day', 'week', 'month')");
                t.HasCheckConstraint("CK_SeniorPwdDiscountSettings_Amount",
                    "\"DiscountHundredths\" > 0 AND \"DiscountHundredths\" <= 100000000 AND (\"DiscountKind\" <> 'percent' OR \"DiscountHundredths\" <= 10000)");
                t.HasCheckConstraint("CK_SeniorPwdDiscountSettings_Limit",
                    "\"LimitInCentavos\" > 0 AND \"LimitInCentavos\" <= 100000000 AND (\"DiscountKind\" <> 'pesos' OR \"DiscountHundredths\" <= \"LimitInCentavos\")");
            });
            // CRMS's default: 5% off one item, up to ₱125 per week.
            entity.HasData(new SeniorPwdDiscountSetting { Id = 1, DiscountKind = "percent", DiscountHundredths = 500, LimitInCentavos = 12500, LimitPer = "week" });
        });

        // ── Manage → Settings (web-pos#164): one settings row, the report-days history, Managers' grants ──
        modelBuilder.Entity<PosSetting>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.ReportDays).IsRequired().HasDefaultValue(ReportWeekdays.All);
            entity.Property(e => e.ChangedById).HasMaxLength(100);
            entity.Property(e => e.ChangedByName).HasMaxLength(150);
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("CK_PosSettings_Singleton", "\"Id\" = 1");
                t.HasCheckConstraint("CK_PosSettings_InstitutionalMin", "\"InstitutionalMinWeightKg\" IS NULL OR (\"InstitutionalMinWeightKg\" >= 1 AND \"InstitutionalMinWeightKg\" <= 10000)");
                t.HasCheckConstraint("CK_PosSettings_LowStock", "\"LowStockThreshold\" IS NULL OR (\"LowStockThreshold\" >= 0 AND \"LowStockThreshold\" <= 100000)");
                t.HasCheckConstraint("CK_PosSettings_ReportDays", "\"ReportDays\" >= 0 AND \"ReportDays\" <= 127");
            });
            // Nothing saved yet: the environment's minimum and threshold, and every day, as before.
            entity.HasData(new PosSetting { Id = 1, ReportDays = ReportWeekdays.All });
        });

        modelBuilder.Entity<ReportScheduleChange>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.ActorId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.ActorName).IsRequired().HasMaxLength(150);
            entity.Property(e => e.ActorRole).HasMaxLength(50);
            entity.HasIndex(e => e.ChangedAt);
        });

        modelBuilder.Entity<ManageAccessGrant>(entity =>
        {
            entity.HasKey(e => e.PortalUserId);
            entity.Property(e => e.PortalUserId).HasMaxLength(100);
            entity.Property(e => e.StaffName).IsRequired().HasMaxLength(150);
            entity.Property(e => e.Subtabs).IsRequired().HasMaxLength(100);
            entity.Property(e => e.GrantedById).IsRequired().HasMaxLength(100);
            entity.Property(e => e.GrantedByName).IsRequired().HasMaxLength(150);
        });

        // ── Stock (current quantity per variation per location) ──
        modelBuilder.Entity<Stock>(entity =>
        {
            entity.HasKey(e => e.StockId);
            entity.Property(e => e.StockId).UseIdentityByDefaultColumn();
            entity.Property(e => e.Quantity).IsRequired().HasDefaultValue(0);
            entity.Property(e => e.MinThreshold).IsRequired().HasDefaultValue(0);
            entity.Property(e => e.UpdatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.LowStockAlertOpen).IsRequired().HasDefaultValue(false);
            entity.Property(e => e.LowStockEpisode).IsRequired().HasDefaultValue(0);

            // Unique: one record per variation per location
            entity.HasIndex(e => new { e.VariationId, e.LocationId }).IsUnique();

            entity.HasOne(e => e.Variation)
                .WithMany()
                .HasForeignKey(e => e.VariationId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Location)
                .WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<StockMovement>(entity =>
        {
            entity.HasKey(e => e.StockMovementId);
            entity.Property(e => e.StockMovementId).UseIdentityByDefaultColumn();
            entity.Property(e => e.MovementType).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Reference).HasMaxLength(100);
            entity.Property(e => e.Notes).HasColumnType("text");
            entity.Property(e => e.OccurredAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.HasIndex(e => new { e.LocationId, e.VariationId, e.OccurredAt });
            entity.HasOne(e => e.Variation).WithMany().HasForeignKey(e => e.VariationId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Location).WithMany().HasForeignKey(e => e.LocationId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.Order).WithMany().HasForeignKey(e => e.OrderId).OnDelete(DeleteBehavior.SetNull);
        });

        // ── RefundRequest (Sprint 3 — US-POS-016/017) ──
        modelBuilder.Entity<RefundRequest>(entity =>
        {
            entity.Property(e => e.RefundMethod).HasMaxLength(20);
            entity.HasKey(e => e.RefundRequestId);
            entity.Property(e => e.RefundRequestId).UseIdentityByDefaultColumn();
            entity.Property(e => e.Reason).IsRequired().HasColumnType("text");
            entity.Property(e => e.Status).IsRequired().HasMaxLength(30).HasDefaultValue("Pending");
            entity.Property(e => e.QuantityToReturn).IsRequired();
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            // RequestedBy, ApprovedBy reference users in auth_db — stored as plain int, no FK constraint
            entity.HasIndex(e => new { e.Status, e.ApprovedAt });
            entity.Property(e => e.RefundAmount).HasPrecision(18, 2).HasDefaultValue(0m);
            entity.HasIndex(e => e.CreatedAt);
            entity.HasIndex(e => e.DecidedAt);

            entity.HasOne(e => e.Variation)
                .WithMany()
                .HasForeignKey(e => e.VariationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // ── StockAdjustment (Sprint 3 — US-POS-019/020) ──
        modelBuilder.Entity<StockAdjustment>(entity =>
        {
            entity.HasKey(e => e.AdjustmentId);
            entity.Property(e => e.AdjustmentId).UseIdentityByDefaultColumn();
            entity.Property(e => e.AdjustmentType).IsRequired().HasMaxLength(30);
            entity.Property(e => e.Quantity).IsRequired();
            entity.Property(e => e.Reason).IsRequired().HasColumnType("text");
            entity.Property(e => e.Status).IsRequired().HasMaxLength(30).HasDefaultValue("PendingApproval");
            entity.Property(e => e.LossReason).HasMaxLength(30);
            entity.Property(e => e.UnitPrice).HasColumnType("numeric(10,2)");
            entity.Property(e => e.SignerName).HasMaxLength(100);
            entity.Property(e => e.SignerRole).HasMaxLength(30);
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            // SubmittedBy, ApprovedBy reference users in auth_db — stored as plain int, no FK constraint

            entity.HasOne(e => e.Variation)
                .WithMany()
                .HasForeignKey(e => e.VariationId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Location)
                .WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // ── StockLossSignature: the signer's drawing for one system loss ──
        modelBuilder.Entity<StockLossSignature>(entity =>
        {
            entity.HasKey(e => e.AdjustmentId);
            entity.Property(e => e.AdjustmentId).ValueGeneratedNever();
            entity.Property(e => e.ContentType).IsRequired().HasMaxLength(30);
            entity.Property(e => e.ImageData).IsRequired();
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.Adjustment)
                .WithOne(a => a.Signature)
                .HasForeignKey<StockLossSignature>(e => e.AdjustmentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── SalesReportSubmission: a signed Sales Report emailed to the owner (issue #30) ──
        modelBuilder.Entity<SalesReportSubmission>(entity =>
        {
            entity.HasKey(e => e.SubmissionId);
            entity.Property(e => e.SubmissionId).ValueGeneratedNever();
            // The database decides concurrent requests: one row, so one email, per confirmation.
            entity.HasIndex(e => e.ConfirmationKey).IsUnique().HasDatabaseName(SalesReportSubmissionIndexes.ConfirmationKey);
            entity.HasIndex(e => e.Reference).IsUnique();
            entity.HasIndex(e => e.CreatedAt);
            entity.Property(e => e.Reference).IsRequired().HasMaxLength(32);
            entity.Property(e => e.SignerPortalUserId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.SignerName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.SignerRole).IsRequired().HasMaxLength(50);
            entity.Property(e => e.ScopeLabel).IsRequired().HasMaxLength(300);
            entity.Property(e => e.ReportType).IsRequired().HasMaxLength(40).HasDefaultValue("sales-summary");
            entity.Property(e => e.Fingerprint).IsRequired().HasMaxLength(64);
            entity.Property(e => e.GrossSales).HasColumnType("numeric(14,2)");
            entity.Property(e => e.NetSales).HasColumnType("numeric(14,2)");
            entity.Property(e => e.Recipient).IsRequired().HasMaxLength(254);
            entity.Property(e => e.Subject).IsRequired().HasMaxLength(300);
            entity.Property(e => e.FileName).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20);
            entity.Property(e => e.GmailMessageId).HasMaxLength(100);
            entity.Property(e => e.ErrorCode).HasMaxLength(40);
            entity.Property(e => e.Error).HasMaxLength(500);
            entity.Property(e => e.Version).IsConcurrencyToken();
            // Issue #64: one scheduled (10 PM) submission per Manila report date, however many workers try.
            entity.Property(e => e.Source).IsRequired().HasMaxLength(20).HasDefaultValue(SalesReportSubmissionSource.Manual);
            entity.HasIndex(e => e.ScheduledFor).IsUnique()
                .HasFilter("\"ScheduledFor\" IS NOT NULL")
                .HasDatabaseName(SalesReportSubmissionIndexes.ScheduledFor);
        });

        // ── TransactionSummarySnapshot: issued versions of a provisional summary (issue #98) ──
        modelBuilder.Entity<TransactionSummarySnapshot>(entity =>
        {
            entity.ToTable("TransactionSummarySnapshots");
            entity.HasKey(e => e.SnapshotId);
            // Two terminals opening the summary at once still make one version: the second save fails here.
            entity.HasIndex(e => new { e.OrderId, e.Version }).IsUnique()
                .HasDatabaseName(TransactionSummarySnapshotIndexes.OrderVersion);
            entity.Property(e => e.StateFingerprint).IsRequired().HasMaxLength(64);
            entity.Property(e => e.Document).IsRequired();
            entity.Property(e => e.GeneratedByPortalUserId).HasMaxLength(100);
            entity.Property(e => e.GeneratedByName).HasMaxLength(200);
            entity.HasOne(e => e.Order).WithMany().HasForeignKey(e => e.OrderId).OnDelete(DeleteBehavior.Cascade);
        });

        // ── CartItem (Sprint 3 — CRMS read endpoint) ──
        modelBuilder.Entity<CartItem>(entity =>
        {
            entity.HasKey(e => e.CartItemId);
            entity.Property(e => e.CartItemId).UseIdentityByDefaultColumn();
            entity.Property(e => e.CustomerId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Quantity).IsRequired();
            entity.Property(e => e.UpdatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");

            // One cart item per customer per variation
            entity.HasIndex(e => new { e.CustomerId, e.VariationId }).IsUnique();

            entity.HasOne(e => e.Variation)
                .WithMany()
                .HasForeignKey(e => e.VariationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // ── StockReceiving (audit log of stock deliveries) ──
        modelBuilder.Entity<StockReceiving>(entity =>
        {
            entity.HasKey(e => e.ReceivingId);
            entity.Property(e => e.ReceivingId).UseIdentityByDefaultColumn();
            entity.Property(e => e.QuantityReceived).IsRequired();
            entity.Property(e => e.Notes).HasColumnType("text");
            entity.Property(e => e.ReceivedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.TransferId).HasMaxLength(50);
            entity.HasIndex(e => e.TransferId);
            // ReceivedBy is a PosStaffUsers number, stored as plain int (no FK constraint)
            entity.Property(e => e.ReceivedByName).HasMaxLength(150);

            entity.HasOne(e => e.Variation)
                .WithMany()
                .HasForeignKey(e => e.VariationId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Location)
                .WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        // ── StockTransfer (Integration with SCMS) ──
        modelBuilder.Entity<StockTransfer>(entity =>
        {
            entity.HasKey(e => e.TransferId);
            entity.Property(e => e.TransferId).IsRequired().HasMaxLength(50);
            entity.Property(e => e.SourceLocationId).HasMaxLength(50);
            entity.Property(e => e.SourceLocationName).HasMaxLength(100);
            entity.Property(e => e.DestinationBranchId).HasMaxLength(50);
            entity.Property(e => e.DestinationBranchName).HasMaxLength(100);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(30);
            entity.Property(e => e.StatusSyncState).IsRequired().HasMaxLength(20).HasDefaultValue("Pending");
            entity.Property(e => e.ReconciliationState).IsRequired().HasMaxLength(20).HasDefaultValue("Unreconciled");
            entity.Property(e => e.StockRequestId).HasMaxLength(50);
            entity.Property(e => e.ReceivedByUserId).HasMaxLength(100);
            entity.Property(e => e.ReceivedByName).HasMaxLength(150);
            entity.Property(e => e.LoggedByUserId).HasMaxLength(100);
            entity.Property(e => e.LoggedByName).HasMaxLength(150);
            entity.Property(e => e.ReceiptNotes).HasMaxLength(500);

            entity.HasMany(e => e.Items)
                .WithOne(i => i.Transfer)
                .HasForeignKey(i => i.TransferId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ── StockRequest (branch → IMS; see STOCK-REQUEST-INTEGRATION.md) ──
        modelBuilder.Entity<StockRequest>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.RequestId).IsRequired().HasMaxLength(50);
            entity.HasIndex(e => e.RequestId).IsUnique();
            entity.Property(e => e.Sku).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Notes).IsRequired().HasMaxLength(500);
            entity.Property(e => e.Status).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Remarks).HasMaxLength(500);
            entity.Property(e => e.ImsRequestId).HasMaxLength(100);
            entity.Property(e => e.RequestedBy).IsRequired().HasMaxLength(100);
            entity.Property(e => e.RequestedByName).IsRequired().HasMaxLength(150);
            entity.Property(e => e.LastSendError).HasMaxLength(300);
            entity.Property(e => e.DecidedBy).HasMaxLength(100);
            entity.Property(e => e.DecidedByName).HasMaxLength(150);
            entity.Property(e => e.TransferId).HasMaxLength(50);
            entity.HasIndex(e => new { e.LocationId, e.Status });
            entity.HasIndex(e => e.TransferId);
            entity.HasIndex(e => new { e.VariationId, e.LocationId });
            // A double submit (same UI key) can't create a second request.
            entity.Property(e => e.ClientRequestId).HasMaxLength(64);
            entity.HasIndex(e => e.ClientRequestId)
                .IsUnique()
                .HasFilter("\"ClientRequestId\" IS NOT NULL");
            entity.Property(e => e.CancelledBy).HasMaxLength(100);
            entity.Property(e => e.CancelledByName).HasMaxLength(150);
            entity.Property(e => e.CancelReason).HasMaxLength(500);

            entity.HasOne(e => e.Variation)
                .WithMany()
                .HasForeignKey(e => e.VariationId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Location)
                .WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<StockTransferItem>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.ProductId).HasMaxLength(50);
            entity.Property(e => e.Sku).HasMaxLength(100);
            entity.Property(e => e.ProductName).HasMaxLength(150);
            entity.Property(e => e.Quantity).IsRequired();
            entity.Property(e => e.DiscrepancyReason).HasMaxLength(300);
        });

        modelBuilder.Entity<OrderStatusHistory>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.OldStatus).IsRequired().HasMaxLength(50);
            entity.Property(e => e.NewStatus).IsRequired().HasMaxLength(50);
            entity.Property(e => e.Remarks).HasColumnType("text");
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.Order)
                .WithMany(o => o.StatusHistory)
                .HasForeignKey(e => e.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OrderDeliveryConfirmation>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.ReceivedBy).IsRequired().HasMaxLength(150);
            entity.Property(e => e.DeliveredAt).IsRequired();
            entity.Property(e => e.CourierReference).HasMaxLength(500);
            entity.Property(e => e.ProofImage).HasColumnType("text");
            entity.Property(e => e.ProofFileId).HasColumnType("uuid");
            entity.Property(e => e.Notes).HasColumnType("text");
            entity.Property(e => e.ConfirmedByName).HasMaxLength(150);
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.HasIndex(e => e.OrderId).IsUnique();
            entity.HasIndex(e => e.ProofFileId).IsUnique();

            entity.HasOne(e => e.Order)
                .WithMany()
                .HasForeignKey(e => e.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OrderRefundProof>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            // Nullable since proof photos moved to file storage: a new row holds a File ID alone.
            entity.Property(e => e.ProofImage).HasColumnType("text");
            entity.Property(e => e.ProofFileId).HasColumnType("uuid");
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.HasIndex(e => e.OrderId).IsUnique();
            entity.HasIndex(e => e.ProofFileId).IsUnique();

            entity.HasOne(e => e.Order)
                .WithMany()
                .HasForeignKey(e => e.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Issue #28: one row per GCash transfer the cashier confirmed, with its reference and receipt.
        modelBuilder.Entity<GcashPaymentEvidence>(entity =>
        {
            entity.ToTable("GcashPaymentEvidence");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.Stage).IsRequired().HasMaxLength(20);
            entity.Property(e => e.Amount).IsRequired().HasColumnType("numeric(12,2)");
            entity.Property(e => e.ReferenceNumber).IsRequired().HasMaxLength(40);
            entity.Property(e => e.ReceiptFileId).IsRequired().HasColumnType("uuid");
            entity.Property(e => e.AttemptId).HasMaxLength(64);
            entity.Property(e => e.ConfirmedByStaffId).HasMaxLength(100);
            entity.Property(e => e.ConfirmedByName).HasMaxLength(200);
            entity.Property(e => e.ConfirmedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            // The database decides concurrent submissions: a reference is used once in all of POS,
            // whatever the order, branch, register or stage, and a receipt backs one transfer.
            entity.HasIndex(e => e.ReferenceNumber).IsUnique().HasDatabaseName(GcashEvidenceIndexes.Reference);
            entity.HasIndex(e => e.ReceiptFileId).IsUnique().HasDatabaseName(GcashEvidenceIndexes.Receipt);
            // A stage is settled once per order: two registers can't both collect the same balance.
            entity.HasIndex(e => new { e.OrderId, e.Stage }).IsUnique().HasDatabaseName(GcashEvidenceIndexes.OrderStage);
            entity.HasIndex(e => e.PaymentId).IsUnique();

            entity.HasOne(e => e.Order)
                .WithMany()
                .HasForeignKey(e => e.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Payment)
                .WithMany()
                .HasForeignKey(e => e.PaymentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProofFileTask>(entity =>
        {
            entity.ToTable("ProofFileTasks");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(20);
            entity.Property(e => e.FileId).IsRequired().HasColumnType("uuid");
            entity.Property(e => e.Stage).IsRequired().HasMaxLength(20);
            entity.Property(e => e.LastError).HasMaxLength(200);
            entity.Property(e => e.CreatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).IsRequired().HasDefaultValueSql("CURRENT_TIMESTAMP");
            // One task per File: a second save of the same upload reference fails this constraint.
            entity.HasIndex(e => e.FileId).IsUnique();
            entity.HasIndex(e => new { e.Stage, e.NextAttemptAt });
            entity.HasIndex(e => new { e.OrderId, e.Kind });

            entity.HasOne<Order>()
                .WithMany()
                .HasForeignKey(e => e.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PosStaffUser>(entity =>
        {
            entity.ToTable("PosStaffUsers");
            entity.HasKey(e => e.Id);
            // From 1000 so a real person never shares a number with the old placeholder 1.
            entity.Property(e => e.Id).UseIdentityByDefaultColumn().HasIdentityOptions(startValue: 1000);
            entity.Property(e => e.AuthUserId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.Username).IsRequired().HasMaxLength(150);
            entity.Property(e => e.DisplayName).HasMaxLength(200);
            entity.HasIndex(e => e.AuthUserId).IsUnique();
        });

        modelBuilder.Entity<PosUserPin>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.AuthUserId).IsRequired().HasMaxLength(100);
            // Ticket #29: only a salted hash is stored. PinHash is a concurrency token so two
            // replacements can't silently race.
            entity.Property(e => e.PinHash).IsRequired().HasMaxLength(Applications.Services.ManagerPins.HashMaxLength).IsConcurrencyToken();
            entity.HasIndex(e => e.AuthUserId).IsUnique();
        });

        // ── Staff bell alerts and their Portal copies ──
        modelBuilder.Entity<StaffAlert>(entity =>
        {
            entity.ToTable("StaffAlerts");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.OccurrenceKey).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(60);
            entity.Property(e => e.Module).IsRequired().HasMaxLength(60);
            entity.Property(e => e.Audience).IsRequired().HasMaxLength(20);
            entity.Property(e => e.TransferId).HasMaxLength(50);
            entity.Property(e => e.RecipientPortalUserId).HasMaxLength(100);
            entity.Property(e => e.RequesterPortalUserId).HasMaxLength(100);
            entity.Property(e => e.ReadByPortalUserId).HasMaxLength(100);
            entity.Property(e => e.Title).IsRequired().HasMaxLength(200);
            entity.Property(e => e.Body).IsRequired().HasMaxLength(500);
            entity.Property(e => e.LinkPath).IsRequired().HasMaxLength(300);
            entity.Property(e => e.CreatedAt).IsRequired();

            // One alert per business occurrence (history row, transfer, low-stock episode).
            entity.HasIndex(e => e.OccurrenceKey).IsUnique();
            entity.HasIndex(e => new { e.LocationId, e.Id });
            entity.HasIndex(e => e.RecipientPortalUserId);
            entity.HasIndex(e => e.SourceHistoryId);
            entity.HasIndex(e => e.AudienceResolvedAt).HasFilter("\"AudienceResolvedAt\" IS NULL");
            entity.HasIndex(e => e.NudgedAt).HasFilter("\"NudgedAt\" IS NULL");

            entity.HasMany(e => e.Copies)
                .WithOne(c => c.Alert)
                .HasForeignKey(c => c.AlertId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StaffAlertCopy>(entity =>
        {
            entity.ToTable("StaffAlertCopies");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.PortalUserId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.RemoteId).HasColumnType("uuid");
            entity.Property(e => e.State).IsRequired().HasMaxLength(20);
            entity.Property(e => e.LastError).HasMaxLength(200);
            entity.Property(e => e.CreatedAt).IsRequired();

            // One Portal copy per alert and recipient.
            entity.HasIndex(e => new { e.AlertId, e.PortalUserId }).IsUnique();
            entity.HasIndex(e => new { e.Done, e.NextAttemptAt });
        });

        // ── StartingCash (the drawer's declared opening cash, one shift per branch/day) ──
        modelBuilder.Entity<StartingCash>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).UseIdentityByDefaultColumn();
            entity.Property(e => e.AuthUserId).IsRequired().HasMaxLength(100);
            entity.Property(e => e.CashierName).IsRequired().HasMaxLength(150);
            entity.Property(e => e.BusinessDate).IsRequired().HasColumnType("date");
            entity.Property(e => e.Amount).IsRequired().HasColumnType("numeric(12,2)");
            entity.Property(e => e.CreatedAt).IsRequired();
            entity.Property(e => e.EndShiftAmount).HasColumnType("numeric(12,2)");
            entity.Property(e => e.EndShiftAuthUserId).HasMaxLength(100);
            entity.Property(e => e.EndShiftCashierName).HasMaxLength(150);
            entity.Property(e => e.SuccessfulSalesAmount).HasColumnType("numeric(12,2)");
            entity.Property(e => e.ApprovedRefundAmount).HasColumnType("numeric(12,2)");
            entity.Property(e => e.ExpectedCash).HasColumnType("numeric(12,2)");
            entity.Property(e => e.CashTenderedAmount).HasColumnType("numeric(12,2)");
            entity.Property(e => e.ChangeGivenAmount).HasColumnType("numeric(12,2)");
            entity.Property(e => e.AutoClosed).IsRequired();

            // One shared drawer per branch per business day (issue #42): whoever opens it, every
            // cashier or manager who rings up sales at that branch that day sells into the same shift.
            entity.HasIndex(e => new { e.LocationId, e.BusinessDate })
                .IsUnique()
                .HasDatabaseName(StartingCashIndexes.BranchDay);
            entity.HasIndex(e => e.BusinessDate);

            entity.HasOne(e => e.Location)
                .WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    public DbSet<Product> Products { get; set; }
    public DbSet<ProductVariation> ProductVariations { get; set; }
    public DbSet<ProductPrice> ProductPrices { get; set; }
    public DbSet<PriceHistory> PriceHistories { get; set; }
    public DbSet<Location> Locations { get; set; }
    public DbSet<PosUserLocation> PosUserLocations { get; set; }
    public DbSet<Order> Orders { get; set; }
    public DbSet<OrderItem> OrderItems { get; set; }
    public DbSet<Payment> Payments { get; set; }
    public DbSet<Stock> Stocks { get; set; }
    public DbSet<StockMovement> StockMovements { get; set; }
    public DbSet<StockReceiving> StockReceivings { get; set; }
    public DbSet<StockTransfer> StockTransfers { get; set; }
    public DbSet<StockTransferItem> StockTransferItems { get; set; }
    public DbSet<StockRequest> StockRequests { get; set; }

    // Sprint 3
    public DbSet<RefundRequest> RefundRequests { get; set; }
    public DbSet<StockAdjustment> StockAdjustments { get; set; }
    public DbSet<StockLossSignature> StockLossSignatures { get; set; }
    public DbSet<SalesReportSubmission> SalesReportSubmissions { get; set; }
    public DbSet<CartItem> CartItems { get; set; }
    public DbSet<OrderStatusHistory> OrderStatusHistories { get; set; }
    public DbSet<OrderDeliveryConfirmation> OrderDeliveryConfirmations { get; set; }
    public DbSet<OrderRefundProof> OrderRefundProofs { get; set; }
    public DbSet<ProofFileTask> ProofFileTasks { get; set; }
    public DbSet<GcashPaymentEvidence> GcashPaymentEvidence { get; set; }
    public DbSet<PosUserPin> PosUserPins { get; set; }
    public DbSet<SeniorPwdDiscountSetting> SeniorPwdDiscountSettings { get; set; }
    public DbSet<PosStaffUser> PosStaffUsers { get; set; }
    public DbSet<StartingCash> StartingCashEntries { get; set; }
    public DbSet<CourierBooking> CourierBookings { get; set; }
    public DbSet<CourierBookingReference> CourierBookingReferences { get; set; }
    public DbSet<CourierBookingEvent> CourierBookingEvents { get; set; }
    public DbSet<TransactionSummarySnapshot> TransactionSummarySnapshots { get; set; }
    public DbSet<PosSetting> PosSettings { get; set; }
    public DbSet<ReportScheduleChange> ReportScheduleChanges { get; set; }
    public DbSet<ManageAccessGrant> ManageAccessGrants { get; set; }
}

/// <summary>The constraint that keeps one row per summary version of an order.</summary>
public static class TransactionSummarySnapshotIndexes
{
    public const string OrderVersion = "IX_TransactionSummarySnapshots_OrderId_Version";
}

/// <summary>Constraint names the GCash save maps to a field-level refusal.</summary>
public static class GcashEvidenceIndexes
{
    public const string Reference = "IX_GcashPaymentEvidence_ReferenceNumber";
    public const string Receipt = "IX_GcashPaymentEvidence_ReceiptFileId";
    public const string OrderStage = "IX_GcashPaymentEvidence_OrderId_Stage";
}

/// <summary>Index names the submission service recognises in unique-violation errors.</summary>
public static class SalesReportSubmissionIndexes
{
    public const string ConfirmationKey = "IX_SalesReportSubmissions_ConfirmationKey";
    public const string ScheduledFor = "IX_SalesReportSubmissions_ScheduledFor";
}

/// <summary>The constraint that keeps one starting-cash shift per branch and business day.</summary>
public static class StartingCashIndexes
{
    public const string BranchDay = "IX_StartingCashEntries_LocationId_BusinessDate";
}

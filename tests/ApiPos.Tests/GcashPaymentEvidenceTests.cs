using Api.Contracts.OrderEntry;
using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.GcashPayments;
using Applications.Interfaces;
using Applications.ProofFiles;
using Applications.SeniorPwd;
using Applications.Services;
using Domains.Entities;
using Microsoft.EntityFrameworkCore;

namespace ApiPos.Tests;

/// <summary>
/// Issue #28: a manual GCash payment is recorded only with an unused reference number and an
/// uploaded receipt, at checkout (full or downpayment) and when the balance is settled.
/// </summary>
public class GcashPaymentEvidenceTests
{
    private const string Secret = "test-signing-secret-that-is-long-enough-123456";
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-7", "Ana Cruz", "Cashier", 8);
    private static readonly CurrentUserContext OtherCashier = PosHarness.Staff("portal-cashier-9", "Ben Sy", "Cashier", 8);

    private sealed class NoXendit : IXenditService
    {
        public Task<string> CreateInvoiceAsync(string orderNumber, decimal amount, string description, string? successRedirectUrl = null, string? failureRedirectUrl = null) =>
            throw new NotSupportedException();
        public Task<string?> GetInvoiceStatusByOrderNumberAsync(string orderNumber) => Task.FromResult<string?>(null);
    }

    private static byte[] Jpeg(int size)
    {
        var bytes = new byte[size];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
        bytes[^2] = 0xFF; bytes[^1] = 0xD9;
        return bytes;
    }

    private sealed class World : IDisposable
    {
        public PosHarness Pos { get; } = new();
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public FakeFileStorage Storage { get; }
        public ProofUploadService Uploads { get; }
        public OrderEntryService Register { get; }
        public OrderManagementService Orders { get; }

        public World()
        {
            Storage = new FakeFileStorage(Clock);
            var options = new ProofStorageOptions { GatewayUrl = "https://gateway.test", CallerKey = "caller-key", SigningSecret = Secret };
            Uploads = new ProofUploadService(Pos.Db, Storage, options, Pos.Accessor, NullLogger.For<ProofUploadService>(), Clock);
            var finalizer = new ProofFileFinalizer(Pos.Db, Storage, NullLogger.For<ProofFileFinalizer>(), Clock);
            var staff = new FakeStaffIdentity(Pos.Accessor);
            var gcash = new GcashEvidenceService(Pos.Db, Uploads, staff, Pos.Accessor, NullLogger.For<GcashEvidenceService>(), finalizer);
            Register = new OrderEntryService(Pos.Db, new NoopInventory(), Pos.Accessor, new NoXendit(), Pos.Audit, staff,
                new SeniorPwdDiscountService(Pos.Db, Pos.Accessor, Pos.Audit), gcash);
            Orders = new OrderManagementService(Pos.Db, new NoopInventory(), Pos.Accessor, Pos.Audit, staff,
                Uploads, finalizer, Storage, gcash: gcash);

            Pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
            Pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
            Pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-300|Jar|300g" });
            Pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 12, ProductId = 1, VariationName = "UH-1K|Pouch|1kg" });
            Pos.Db.ProductPrices.Add(new ProductPrice { VariationId = 11, Price = 500m, IsActive = true, EffectiveFrom = DateTime.UtcNow.AddDays(-1), CreatedAt = DateTime.UtcNow });
            Pos.Db.ProductPrices.Add(new ProductPrice { VariationId = 12, Price = 10m, IsActive = true, EffectiveFrom = DateTime.UtcNow.AddDays(-1), CreatedAt = DateTime.UtcNow });
            foreach (var who in new[] { Cashier, OtherCashier })
                Pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = who.PortalUserId!, LocationId = 8, IsPrimary = true });
            Pos.Db.SaveChanges();
            Pos.SignIn(Cashier);
        }

        /// <summary>The receipt picker's three steps. Order 0 = checkout, before the sale exists.</summary>
        public async Task<(string Reference, Guid FileId)> UploadReceiptAsync(string attemptId, int orderId = 0)
        {
            const int size = 120_000;
            var started = await Uploads.StartAsync(orderId, ProofKinds.GcashReceipt,
                new ProofUploadRequestDto { Filename = "gcash-receipt.jpg", ContentType = "image/jpeg", Size = size }, default, attemptId);
            var id = Guid.Parse(new Uri(started.UploadUrl).Segments[^1]);
            Storage.Put(id, Jpeg(size));
            var ready = await Uploads.ConfirmAsync(orderId, ProofKinds.GcashReceipt, started.PendingReference, default, attemptId);
            return (ready.ProofReference, id);
        }

        /// <summary>A ₱1,000 walk-in GCash sale.</summary>
        public async Task<OrderResponseDto> GcashSaleAsync(string attemptId, string reference, string? receipt = null)
        {
            receipt ??= (await UploadReceiptAsync(attemptId)).Reference;
            return await Register.CreateOrderAsync(new CreateOrderDto
            {
                OrderType = "Store", LocationId = 8, PaymentMethod = "GCash", ClientRequestId = attemptId,
                GcashReference = reference, GcashReceiptReference = receipt,
                Items = [new CartItemDto { VariationId = 11, Quantity = 2 }],
            });
        }

        /// <summary>A ₱1,000 institutional order on a 50% GCash downpayment.</summary>
        public async Task<(OrderResponseDto Order, string Receipt)> DownpaymentAsync(string attemptId, string reference)
        {
            var receipt = (await UploadReceiptAsync(attemptId)).Reference;
            return (await Register.CreateInstitutionalOrderAsync(new CreateInstitutionalOrderDto
            {
                LocationId = 8, DeliveryAddress = "1 Ayala Ave, Makati", ContactPerson = "Cora Lim", CustomVariationNotes = "Office party",
                PaymentMethod = "GCash", IsPartialPayment = true, ClientRequestId = attemptId,
                GcashReference = reference, GcashReceiptReference = receipt,
                Items = [new CartItemDto { VariationId = 12, Quantity = 100 }],
            }), receipt);
        }

        public decimal Paid(int orderId) =>
            Pos.Db.Payments.AsNoTracking().Where(p => p.OrderId == orderId && p.PaymentStatus == "Success").Sum(p => p.AmountPaid);

        public void Dispose() => Pos.Dispose();
    }

    // ── Reference rule ──

    [Theory]
    [InlineData(" 0012 345 678901 ", "0012345678901")]
    [InlineData("\t0001234567890\n", "0001234567890")]
    [InlineData("abc-12345", "ABC-12345")]
    public void References_have_one_canonical_text_form_that_keeps_leading_zeroes(string raw, string canonical)
    {
        Assert.Equal(canonical, GcashReference.Normalize(raw));
        Assert.Null(GcashReference.Problem(canonical));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("12345")]
    [InlineData("1234567/89")]
    public void Blank_short_or_odd_references_are_refused(string? raw) =>
        Assert.NotNull(GcashReference.Problem(GcashReference.Normalize(raw)));

    // ── Full payment at checkout ──

    [Fact]
    public async Task A_full_gcash_sale_records_one_payment_with_its_reference_and_receipt()
    {
        using var w = new World();
        var receipt = await w.UploadReceiptAsync("attempt-1");

        var sale = await w.GcashSaleAsync("attempt-1", " 0012 345 678901 ", receipt.Reference);

        var evidence = Assert.Single(w.Pos.Db.GcashPaymentEvidence.AsNoTracking());
        Assert.Equal((sale.OrderId, GcashPaymentStages.Full, 1000m, "0012345678901", receipt.FileId),
            (evidence.OrderId, evidence.Stage, evidence.Amount, evidence.ReferenceNumber, evidence.ReceiptFileId));
        Assert.Equal("Ana Cruz", evidence.ConfirmedByName);
        var payment = Assert.Single(w.Pos.Db.Payments.AsNoTracking().Where(p => p.OrderId == sale.OrderId));
        Assert.Equal((payment.PaymentId, "0012345678901"), (evidence.PaymentId, payment.GatewayReferenceNumber));

        // The receipt is linked to the order and kept.
        var file = w.Storage.Files[receipt.FileId];
        Assert.Equal(FileStorageValues.Permanent, file.Retention);
        Assert.Contains(ProofKinds.OrderLink(sale.OrderId, ProofKinds.GcashReceipt), file.Links);

        // Order details label it, and the receipt opens through POS.
        var details = (await w.Orders.GetAllOrdersAsync(new OrderFilterDto())).Single(o => o.OrderId == sale.OrderId);
        var shown = Assert.Single(details.GcashPayments);
        Assert.Equal(("Full payment", 1000m, "0012345678901", false), (shown.Label, shown.Amount, shown.Reference, shown.ReceiptPending));
        var image = await w.Orders.GetGcashReceiptImageAsync(sale.OrderId, shown.Id);
        Assert.Equal(ProofImageResult.FileSource, image!.Source);
    }

    [Fact]
    public async Task A_retry_after_a_lost_response_returns_the_recorded_sale()
    {
        using var w = new World();
        var receipt = await w.UploadReceiptAsync("attempt-1");
        var first = await w.GcashSaleAsync("attempt-1", "0012345678901", receipt.Reference);

        var again = await w.GcashSaleAsync("attempt-1", "0012345678901", receipt.Reference);

        Assert.Equal(first.OrderId, again.OrderId);
        Assert.Single(w.Pos.Db.Orders);
        Assert.Single(w.Pos.Db.GcashPaymentEvidence);
    }

    [Fact]
    public async Task A_gcash_sale_without_a_reference_or_a_receipt_is_refused_and_nothing_is_saved()
    {
        using var w = new World();
        var receipt = await w.UploadReceiptAsync("attempt-1");

        var noReference = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.GcashSaleAsync("attempt-1", "  ", receipt.Reference));
        var noReceipt = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.Register.CreateOrderAsync(new CreateOrderDto
        {
            OrderType = "Store", LocationId = 8, PaymentMethod = "GCash", ClientRequestId = "attempt-1",
            GcashReference = "0012345678901", Items = [new CartItemDto { VariationId = 11, Quantity = 2 }],
        }));
        var noAttempt = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.Register.CreateOrderAsync(new CreateOrderDto
        {
            OrderType = "Store", LocationId = 8, PaymentMethod = "GCash",
            GcashReference = "0012345678901", GcashReceiptReference = receipt.Reference,
            Items = [new CartItemDto { VariationId = 11, Quantity = 2 }],
        }));

        Assert.Equal(("reference", "receipt", "payment"), (noReference.Field, noReceipt.Field, noAttempt.Field));
        Assert.Empty(w.Pos.Db.Orders);
        Assert.Empty(w.Pos.Db.Payments);
    }

    [Fact]
    public async Task A_receipt_only_counts_for_the_attempt_and_cashier_it_was_uploaded_for()
    {
        using var w = new World();
        var otherAttempt = await w.UploadReceiptAsync("attempt-1");

        var wrongAttempt = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.GcashSaleAsync("attempt-2", "0012345678901", otherAttempt.Reference));
        w.Pos.SignIn(OtherCashier);
        var wrongCashier = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.GcashSaleAsync("attempt-1", "0012345678901", otherAttempt.Reference));

        Assert.Equal(("receipt", "receipt"), (wrongAttempt.Field, wrongCashier.Field));
        Assert.Empty(w.Pos.Db.Orders);
    }

    [Fact]
    public async Task A_used_reference_is_refused_on_any_other_order_whatever_its_spacing()
    {
        using var w = new World();
        await w.GcashSaleAsync("attempt-1", "0012345678901");

        w.Pos.SignIn(OtherCashier);
        var clash = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.GcashSaleAsync("attempt-2", "  0012 3456 78901 "));

        Assert.Equal((409, "reference"), (clash.Status, clash.Field));
        Assert.Single(w.Pos.Db.Orders);
        Assert.False(await new GcashEvidenceService(w.Pos.Db, w.Uploads, new FakeStaffIdentity(w.Pos.Accessor), w.Pos.Accessor,
            NullLogger.For<GcashEvidenceService>()).IsReferenceAvailableAsync("0012345678901"));

        // The losing cashier corrects the reference and retries the same attempt.
        var fixedSale = await w.GcashSaleAsync("attempt-2", "0012345678902");
        Assert.Equal(2, w.Pos.Db.GcashPaymentEvidence.Count());
        Assert.Equal("0012345678902", w.Pos.Db.Payments.Single(p => p.OrderId == fixedSale.OrderId).GatewayReferenceNumber);
    }

    // ── Two installments ──

    [Fact]
    public async Task A_downpayment_and_its_balance_each_need_their_own_reference_and_receipt()
    {
        using var w = new World();
        var (order, receiptA) = await w.DownpaymentAsync("checkout-1", "1000000000001");
        Assert.Equal(("Partial", 500m), (order.PaymentStatus, w.Paid(order.OrderId)));
        var downpayment = Assert.Single(w.Pos.Db.GcashPaymentEvidence.AsNoTracking());
        Assert.Equal((GcashPaymentStages.Downpayment, 500m), (downpayment.Stage, downpayment.Amount));

        // Settling with the deposit's reference, or with no evidence, leaves ₱500 due.
        var receiptB = await w.UploadReceiptAsync("settle-1", order.OrderId);
        var reused = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.Orders.CompletePaymentAsync(order.OrderId, 1,
            new CompletePaymentDto { AttemptId = "settle-1", GcashReference = "1000000000001", GcashReceiptReference = receiptB.Reference }));
        var bare = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.Orders.CompletePaymentAsync(order.OrderId, 1));
        Assert.Equal(("reference", "payment"), (reused.Field, bare.Field));

        // The deposit's receipt A can't be resubmitted for the balance.
        var oldReceipt = await Assert.ThrowsAsync<GcashEvidenceException>(() => w.Orders.CompletePaymentAsync(order.OrderId, 1,
            new CompletePaymentDto { AttemptId = "checkout-1", GcashReference = "1000000000002", GcashReceiptReference = receiptA }));
        Assert.Equal("receipt", oldReceipt.Field);
        Assert.Equal(500m, w.Paid(order.OrderId));
        Assert.Equal("Partial", w.Pos.Db.Orders.AsNoTracking().Single().PaymentStatus);

        var settled = await w.Orders.CompletePaymentAsync(order.OrderId, 1,
            new CompletePaymentDto { AttemptId = "settle-1", GcashReference = "1000000000002", GcashReceiptReference = receiptB.Reference });

        Assert.Equal(("Paid", "Paid", 1000m), (settled!.PaymentStatus, settled.OrderStatus, w.Paid(order.OrderId)));
        Assert.Equal(["Downpayment", "Final payment"], settled.GcashPayments.Select(p => p.Label));
        Assert.Equal([500m, 500m], settled.GcashPayments.Select(p => p.Amount));
        foreach (var payment in settled.GcashPayments)
            Assert.NotNull(await w.Orders.GetGcashReceiptImageAsync(order.OrderId, payment.Id));

        // A retry of the same settlement after a lost response settles nothing twice.
        var retried = await w.Orders.CompletePaymentAsync(order.OrderId, 1,
            new CompletePaymentDto { AttemptId = "settle-1", GcashReference = "1000000000002", GcashReceiptReference = receiptB.Reference });
        Assert.Equal(2, retried!.GcashPayments.Count);
        Assert.Equal(2, w.Pos.Db.Payments.Count(p => p.OrderId == order.OrderId));
    }

    [Fact]
    public async Task An_older_partly_paid_order_still_needs_new_evidence_for_its_balance()
    {
        using var w = new World();
        w.Pos.Db.Orders.Add(new Order
        {
            OrderId = 700, OrderNumber = "ORD-20261101-0001", OrderType = "Institutional", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "GCash", PaymentStatus = "Partial", OrderStatus = "Processing", TotalAmount = 800m,
            CreatedAt = DateTime.UtcNow.AddDays(-30), UpdatedAt = DateTime.UtcNow.AddDays(-30),
        });
        w.Pos.Db.Payments.Add(new Payment { OrderId = 700, AmountPaid = 400m, PaymentChannel = "GCash", PaymentStatus = "Success" });
        w.Pos.Db.SaveChanges();

        var legacy = (await w.Orders.GetAllOrdersAsync(new OrderFilterDto())).Single(o => o.OrderId == 700);
        Assert.Empty(legacy.GcashPayments);
        await Assert.ThrowsAsync<GcashEvidenceException>(() => w.Orders.CompletePaymentAsync(700, 1, new CompletePaymentDto { AttemptId = "settle-9" }));
        Assert.Equal(400m, w.Paid(700));

        var receipt = await w.UploadReceiptAsync("settle-9", 700);
        var settled = await w.Orders.CompletePaymentAsync(700, 1,
            new CompletePaymentDto { AttemptId = "settle-9", GcashReference = "0700000000001", GcashReceiptReference = receipt.Reference });

        var final = Assert.Single(settled!.GcashPayments);
        Assert.Equal(("Final payment", 400m), (final.Label, final.Amount));
    }

    [Fact]
    public async Task Balance_receipts_can_only_be_uploaded_while_a_balance_is_due()
    {
        using var w = new World();
        var sale = await w.GcashSaleAsync("attempt-1", "0012345678901");

        var refused = await Assert.ThrowsAsync<ProofUploadException>(() => w.UploadReceiptAsync("settle-1", sale.OrderId));
        Assert.Equal(409, refused.Status);
        var noAttempt = await Assert.ThrowsAsync<ProofUploadException>(() => w.UploadReceiptAsync(" "));
        Assert.Equal(400, noAttempt.Status);
    }

    // ── Other payments keep their flows ──

    [Fact]
    public async Task Cash_sales_need_no_gcash_evidence_and_gcash_never_keeps_change()
    {
        using var w = new World();

        var cash = await w.Register.CreateOrderAsync(new CreateOrderDto
        {
            OrderType = "Store", LocationId = 8, PaymentMethod = "Cash", AmountTendered = 1000m,
            Items = [new CartItemDto { VariationId = 11, Quantity = 2 }],
        });
        var receipt = await w.UploadReceiptAsync("attempt-2");
        var gcash = await w.Register.CreateOrderAsync(new CreateOrderDto
        {
            OrderType = "Store", LocationId = 8, PaymentMethod = "GCash", AmountTendered = 1200m, KeepChange = true,
            ClientRequestId = "attempt-2", GcashReference = "0012345678901", GcashReceiptReference = receipt.Reference,
            Items = [new CartItemDto { VariationId = 11, Quantity = 2 }],
        });

        Assert.Equal("Cash", cash.PaymentMethod);
        Assert.Null(gcash.KeptChange);
        Assert.Single(w.Pos.Db.GcashPaymentEvidence);
    }
}

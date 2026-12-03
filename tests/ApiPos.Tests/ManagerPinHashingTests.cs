using Api.Contracts.OrderManagement;
using Api.Middlewares;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace ApiPos.Tests;

/// <summary>Ticket #29: manager PINs are stored only as salted hashes.</summary>
public sealed class ManagerPinHashingTests
{
    [Fact]
    public void A_hash_verifies_the_exact_pin_including_leading_zeros()
    {
        var stored = new PosUserPin { PinHash = ManagerPins.Hash("012345") };

        Assert.True(ManagerPins.Verify(stored, "012345"));
        Assert.False(ManagerPins.Verify(stored, "12345"));
        Assert.False(ManagerPins.Verify(stored, "012346"));
        Assert.False(ManagerPins.Verify(stored, ""));
        Assert.False(ManagerPins.Verify(stored, null));
        Assert.DoesNotContain("012345", stored.PinHash);
    }

    [Fact]
    public void The_same_pin_gets_a_different_hash_each_time()
    {
        var first = ManagerPins.Hash("482913");
        var second = ManagerPins.Hash("482913");

        Assert.NotEqual(first, second);
        Assert.True(ManagerPins.Verify(new PosUserPin { PinHash = first }, "482913"));
        Assert.True(ManagerPins.Verify(new PosUserPin { PinHash = second }, "482913"));
        Assert.True(first.Length <= ManagerPins.HashMaxLength);
    }

    [Fact]
    public void Generated_pins_are_six_digits()
    {
        for (var i = 0; i < 200; i++)
            Assert.Matches("^[0-9]{6}$", ManagerPins.Generate());
    }

    [Fact]
    public void A_row_not_yet_backfilled_still_verifies_mid_rollout()
    {
        var legacy = new PosUserPin { LegacyPinCode = "004821" };

        Assert.True(ManagerPins.Verify(legacy, "004821"));
        Assert.False(ManagerPins.Verify(legacy, "4821"));
        Assert.False(ManagerPins.Verify(new PosUserPin(), "004821"));
        Assert.False(ManagerPins.Verify(new PosUserPin { PinHash = "not-a-hash" }, "004821"));
    }
}

public sealed class ManagerPinBackfillTests
{
    private static DbContextOptions<PosDbContext> Options(string name, params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<PosDbContext>().UseInMemoryDatabase(name).AddInterceptors(interceptors).Options;

    private static readonly (string User, string Pin)[] Managers =
    [
        ("portal-a", "012345"),
        ("portal-b", "482913"),
        ("portal-inactive", "000777"),
        ("portal-d", "900001"),
        ("portal-e", "5555"),
    ];

    private static void SeedLegacy(string name)
    {
        using var db = new PosDbContext(Options(name));
        foreach (var (user, pin) in Managers)
            db.PosUserPins.Add(new PosUserPin { AuthUserId = user, LegacyPinCode = pin, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.SaveChanges();
    }

    /// <summary>Cancels the run right after the given number of saves, like a crash mid-backfill.</summary>
    private sealed class StopAfter(int saves, CancellationTokenSource cts) : SaveChangesInterceptor
    {
        private int _done;
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (++_done == saves) cts.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task An_interrupted_backfill_resumes_and_every_original_pin_still_verifies()
    {
        var name = Guid.NewGuid().ToString();
        SeedLegacy(name);

        using var cts = new CancellationTokenSource();
        await using (var first = new PosDbContext(Options(name, new StopAfter(2, cts))))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ManagerPinBackfill.RunAsync(first, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, cts.Token));
        }

        await using (var check = new PosDbContext(Options(name)))
        {
            Assert.Equal(2, await check.PosUserPins.CountAsync(p => p.PinHash != null));
            Assert.Equal(3, await check.PosUserPins.CountAsync(p => p.LegacyPinCode != null));
        }

        Dictionary<string, string?> hashesAfterFirstRun;
        await using (var check = new PosDbContext(Options(name)))
            hashesAfterFirstRun = await check.PosUserPins.ToDictionaryAsync(p => p.AuthUserId, p => p.PinHash);

        await using (var resume = new PosDbContext(Options(name)))
        {
            var result = await ManagerPinBackfill.RunAsync(resume, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.Equal(3, result.Converted);
            Assert.True(result.Complete);
        }

        // A third run finds nothing to do and never re-hashes a hash.
        await using (var again = new PosDbContext(Options(name)))
            Assert.Equal(0, (await ManagerPinBackfill.RunAsync(again, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)).Converted);

        await using var db = new PosDbContext(Options(name));
        var rows = await db.PosUserPins.ToListAsync();
        Assert.Equal(Managers.Length, rows.Count);
        foreach (var (user, pin) in Managers)
        {
            var row = Assert.Single(rows, r => r.AuthUserId == user);
            Assert.Null(row.LegacyPinCode);
            Assert.NotNull(row.PinHash);
            Assert.True(ManagerPins.Verify(row, pin), $"{user} keeps its PIN");
            if (hashesAfterFirstRun[user] is { } earlier) Assert.Equal(earlier, row.PinHash);
        }
        // Each PIN verifies only for its owner.
        Assert.False(ManagerPins.Verify(rows.Single(r => r.AuthUserId == "portal-a"), "482913"));
    }

    /// <summary>Issues a replacement PIN for one row from another connection just before the backfill saves it.</summary>
    private sealed class ReplaceDuringSave(string name, string user, string newPin) : SaveChangesInterceptor
    {
        private bool _done;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await using var other = new PosDbContext(Options(name));
                var row = await other.PosUserPins.SingleAsync(p => p.AuthUserId == user, cancellationToken);
                row.PinHash = ManagerPins.Hash(newPin);
                row.LegacyPinCode = null;
                await other.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task A_pin_issued_while_the_backfill_runs_is_never_overwritten()
    {
        var name = Guid.NewGuid().ToString();
        SeedLegacy(name);

        await using (var db = new PosDbContext(Options(name, new ReplaceDuringSave(name, "portal-a", "246810"))))
        {
            var result = await ManagerPinBackfill.RunAsync(db, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.Equal(1, result.Skipped);
            Assert.True(result.Complete);
        }

        await using var check = new PosDbContext(Options(name));
        var replaced = await check.PosUserPins.SingleAsync(p => p.AuthUserId == "portal-a");
        Assert.True(ManagerPins.Verify(replaced, "246810"));
        Assert.False(ManagerPins.Verify(replaced, "012345"));
    }
}

/// <summary>Refund and void approvals and rejections check the signed-in manager's hashed PIN.</summary>
public sealed class ManagerPinApprovalTests
{
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-7", "Ana Cruz", "Cashier", 8);
    private static readonly CurrentUserContext Migrated = PosHarness.Staff("portal-user-42", "Mira Reyes", "Manager", 8);
    private static readonly CurrentUserContext Fresh = PosHarness.Staff("portal-user-43", "Leo Santos", "Manager", 8);

    private const string MigratedPin = "012345";
    private const string OtherPin = "135790";

    private static async Task<(PosHarness Pos, OrderManagementService Orders, string FreshPin)> SeedAsync()
    {
        var pos = new PosHarness();
        pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-300|Jar|300g" });
        pos.Db.Orders.Add(new Order
        {
            OrderId = 4821, OrderNumber = "ORD-20261119-0007", OrderType = "Walk-in", OrderSource = "POS", LocationId = 8,
            PaymentMethod = "Cash", PaymentStatus = "Paid", OrderStatus = "Completed", TotalAmount = 450m,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        pos.Db.OrderItems.Add(new OrderItem { OrderId = 4821, VariationId = 11, Quantity = 3, UnitPrice = 150m, Subtotal = 450m });
        // One manager migrated from a readable PIN starting with zero; a third manager owns OtherPin.
        pos.Db.PosUserPins.Add(new PosUserPin { AuthUserId = Migrated.PortalUserId!, LegacyPinCode = MigratedPin });
        pos.Db.PosUserPins.Add(new PosUserPin { AuthUserId = "portal-user-44", PinHash = ManagerPins.Hash(OtherPin) });
        foreach (var user in new[] { Cashier, Migrated, Fresh })
            pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = user.PortalUserId!, LocationId = 8, IsPrimary = true });
        pos.Db.SaveChanges();
        await ManagerPinBackfill.RunAsync(pos.Db, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        pos.Db.ChangeTracker.Clear();

        // The other manager is issued a brand-new PIN.
        var freshPin = ManagerPins.Generate();
        pos.Db.PosUserPins.Add(new PosUserPin { AuthUserId = Fresh.PortalUserId!, PinHash = ManagerPins.Hash(freshPin) });
        pos.Db.SaveChanges();

        var orders = new OrderManagementService(pos.Db, new NoopInventory(), pos.Accessor, pos.Audit, new FakeStaffIdentity(pos.Accessor));
        return (pos, orders, freshPin);
    }

    private static async Task RequestAsync(PosHarness pos, OrderManagementService orders, bool isVoid)
    {
        pos.SignIn(Cashier);
        if (isVoid) await orders.RequestVoidAsync(4821, "Wrong order");
        else await orders.RequestRefundAsync(4821, "Wrong flavor", null, [new RefundItemDto { VariationId = 11, Quantity = 1 }]);
    }

    private static Task Decide(OrderManagementService orders, string action, string pin) => action switch
    {
        "approve-refund" => orders.ApproveRefundAsync(4821, 99, pin),
        "reject-refund" => orders.RejectRefundAsync(4821, 99, "Not eligible", pin),
        "approve-void" => orders.ApproveVoidAsync(4821, 99, pin),
        "reject-void" => orders.RejectVoidAsync(4821, 99, "Not eligible", pin),
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    public static TheoryData<string, bool> Flows() => new()
    {
        { "approve-refund", false }, { "reject-refund", false }, { "approve-void", true }, { "reject-void", true },
        { "approve-refund", true }, { "reject-refund", true }, { "approve-void", false }, { "reject-void", false },
    };

    [Theory]
    [MemberData(nameof(Flows))]
    public async Task The_right_pin_works_for_migrated_and_newly_issued_managers(string action, bool useFreshManager)
    {
        var (pos, orders, freshPin) = await SeedAsync();
        using var _ = pos;
        var isVoid = action.EndsWith("void");
        await RequestAsync(pos, orders, isVoid);
        var before = (await pos.Db.Orders.AsNoTracking().SingleAsync()).OrderStatus;

        pos.SignIn(useFreshManager ? Fresh : Migrated);
        await Decide(orders, action, useFreshManager ? freshPin : MigratedPin);

        Assert.NotEqual(before, (await pos.Db.Orders.AsNoTracking().SingleAsync()).OrderStatus);
        // The PIN and its hash never reach the audit trail.
        var audited = System.Text.Json.JsonSerializer.Serialize(pos.Writer.Entries);
        Assert.DoesNotContain(useFreshManager ? freshPin : MigratedPin, audited);
        Assert.DoesNotContain("AQAAAA", audited);
    }

    [Theory]
    [InlineData("approve-refund")]
    [InlineData("reject-refund")]
    [InlineData("approve-void")]
    [InlineData("reject-void")]
    public async Task A_wrong_pin_or_another_managers_pin_changes_nothing(string action)
    {
        var (pos, orders, freshPin) = await SeedAsync();
        using var _ = pos;
        await RequestAsync(pos, orders, action.EndsWith("void"));
        var before = (await pos.Db.Orders.AsNoTracking().SingleAsync()).OrderStatus;
        pos.SignIn(Migrated);

        foreach (var pin in new[] { "999999", "12345", OtherPin, freshPin })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Decide(orders, action, pin));
            Assert.Equal("Invalid Manager PIN.", error.Message);
        }

        pos.Db.ChangeTracker.Clear();
        Assert.Equal(before, (await pos.Db.Orders.AsNoTracking().SingleAsync()).OrderStatus);
    }
}

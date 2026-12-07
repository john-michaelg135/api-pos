using System.Net;
using Api.Contracts.Scms;
using Api.Controllers;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.Services;
using Domains.Entities;
using Infrastructures.Externals;
using Microsoft.AspNetCore.Mvc;

namespace ApiPos.Tests;

/// <summary>A Portal staff directory with a fixed list of active POS employees.</summary>
public sealed class FakeStaffDirectory(params PortalPosUser[] users) : IPortalUserDirectory
{
    public bool Down { get; set; }

    public Task<IReadOnlyList<PortalPosUser>> ListEligiblePosUsersAsync(CancellationToken cancellationToken) =>
        Down ? throw new HttpRequestException("directory down") : Task.FromResult<IReadOnlyList<PortalPosUser>>(users);

    public Task<PortalPosUser?> FindEligiblePosUserAsync(string userId, CancellationToken cancellationToken) =>
        Down ? throw new HttpRequestException("directory down") : Task.FromResult(users.FirstOrDefault(u => u.Id == userId));
}

/// <summary>Issue #62: who received an IMS delivery, and its receipt in Stock History.</summary>
public class TransferReceiverTests
{
    private static readonly CurrentUserContext Ana = PosHarness.Staff("portal-ana", "Ana Lim", "Manager", 8);
    private static readonly CurrentUserContext Jo = PosHarness.Staff("portal-jo", "Jo Santos", "Manager", 9);
    private static readonly CurrentUserContext Owner = new()
    {
        PortalUserId = "portal-owner",
        Username = "owner",
        DisplayName = "The Owner",
        Role = "CEO",
        IsSuperUser = true,
        Apps = ["POS"],
    };

    private static readonly PortalPosUser AnaUser = new("portal-ana", "ana", "Ana", "Lim", "ana@example.test", "Manager");
    private static readonly PortalPosUser BenUser = new("portal-ben", "ben.cruz", "Ben", "Cruz", "ben@example.test", "Cashier");
    private static readonly PortalPosUser OtherBen = new("portal-ben2", "ben.cruz2", "Ben", "Cruz", "ben2@example.test", "Cashier");
    private static readonly PortalPosUser JoUser = new("portal-jo", "jo", "Jo", "Santos", "jo@example.test", "Manager");

    private sealed class FakeIms : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public List<(string Path, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(Fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private sealed class Fixture : IDisposable
    {
        public PosHarness Pos { get; } = new();
        public FakeIms Ims { get; } = new();
        public ScmsApiClient Client { get; }
        // Ben Cruz (2) is a duplicate name on the same branch; "portal-gone" is assigned but no longer active.
        public FakeStaffDirectory Directory { get; } = new(AnaUser, BenUser, OtherBen, JoUser);
        public TransferReceivingService Service { get; }

        public Fixture()
        {
            Client = new ScmsApiClient(new HttpClient(Ims) { BaseAddress = new Uri("https://ims.test") });
            Service = new TransferReceivingService(Pos.Db, Client, Pos.Accessor, NullLogger.For<TransferReceivingService>(), Pos.Audit, Directory);

            var db = Pos.Db;
            db.Locations.Add(new Location { LocationId = 8, LocationName = "Branch A", CreatedAt = DateTime.UtcNow });
            db.Locations.Add(new Location { LocationId = 9, LocationName = "Branch B", CreatedAt = DateTime.UtcNow });
            db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
            db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "Pouch 250g", Sku = "UBE-250" });
            db.ProductVariations.Add(new ProductVariation { VariationId = 12, ProductId = 1, VariationName = "Jar 500g", Sku = "UBE-500" });
            db.ProductVariations.Add(new ProductVariation { VariationId = 13, ProductId = 1, VariationName = "Tub 1kg", Sku = "UBE-1K" });
            db.Stocks.Add(new Stock { VariationId = 11, LocationId = 8, Quantity = 5, UpdatedAt = DateTime.UtcNow });
            foreach (var (id, location) in new[] { ("portal-ana", 8), ("portal-ben", 8), ("portal-ben2", 8), ("portal-gone", 8), ("portal-jo", 9) })
                db.PosUserLocations.Add(new PosUserLocation { AuthUserId = id, LocationId = location, IsPrimary = true });
            db.StockTransfers.Add(Transfer("trans_a", "8", ("UBE-250", 10), ("UBE-500", 4), ("UBE-1K", 3)));
            db.StockTransfers.Add(Transfer("trans_b", "9", ("UBE-250", 6)));
            db.SaveChanges();
            Pos.SignIn(Ana);
        }

        private static StockTransfer Transfer(string id, string branch, params (string Sku, int Quantity)[] lines) => new()
        {
            TransferId = id,
            SourceLocationId = "1",
            SourceLocationName = "Commissary",
            DestinationBranchId = branch,
            DestinationBranchName = branch == "8" ? "Branch A" : "Branch B",
            TransferDate = DateTime.UtcNow.AddDays(-1),
            Status = "Pending Receiving",
            Items = lines.Select((l, i) => new StockTransferItem { ProductId = $"prod_{i}", Sku = l.Sku, ProductName = l.Sku, Quantity = l.Quantity }).ToList(),
        };

        public int Line(string transferId, string sku) =>
            Pos.Db.StockTransferItems.Single(i => i.TransferId == transferId && i.Sku == sku).Id;

        /// <summary>Branch A: 8 of 10 pouches, 3 of 4 jars plus 1 damaged, 0 of 3 tubs.</summary>
        public ReceiveTransferRequest Counts(string? receiver) => new()
        {
            ReceivedByUserId = receiver,
            Notes = "Driver arrived late.",
            Lines =
            [
                new() { LineId = Line("trans_a", "UBE-250"), ReceivedQuantity = 8, DiscrepancyReason = "2 missing from the box" },
                new() { LineId = Line("trans_a", "UBE-500"), ReceivedQuantity = 3, DamagedQuantity = 1, DiscrepancyReason = "1 jar cracked" },
                new() { LineId = Line("trans_a", "UBE-1K"), ReceivedQuantity = 0, DiscrepancyReason = "Not loaded on the truck" },
            ],
        };

        public TransfersController Controller(CurrentUserContext user)
        {
            Pos.SignIn(user);
            return new TransfersController(Pos.Db) { ControllerContext = new ControllerContext { HttpContext = Pos.Accessor.HttpContext! } };
        }

        public void Dispose() => Pos.Dispose();
    }

    [Fact]
    public async Task The_roster_is_the_delivery_branch_with_the_signed_in_manager_as_default()
    {
        using var f = new Fixture();

        var roster = await f.Service.GetReceiversAsync("trans_a");

        Assert.Equal(8, roster.LocationId);
        Assert.Equal("portal-ana", roster.DefaultUserId);
        Assert.Equal(["portal-ana", "portal-ben", "portal-ben2"], roster.Employees.Select(e => e.UserId).Order());
        // Duplicate names stay distinguishable by username.
        Assert.Equal(["ben.cruz", "ben.cruz2"], roster.Employees.Where(e => e.Name == "Ben Cruz").Select(e => e.Username).Order());
    }

    [Fact]
    public async Task An_owner_off_the_roster_gets_no_default_and_each_delivery_loads_its_own_branch()
    {
        using var f = new Fixture();
        f.Pos.SignIn(Owner);

        var a = await f.Service.GetReceiversAsync("trans_a");
        var b = await f.Service.GetReceiversAsync("trans_b");

        Assert.Null(a.DefaultUserId);
        Assert.Null(b.DefaultUserId);
        Assert.DoesNotContain(a.Employees, e => e.UserId == "portal-jo");
        Assert.Equal(["portal-jo"], b.Employees.Select(e => e.UserId));
    }

    [Fact]
    public async Task Another_branch_manager_cannot_list_the_roster()
    {
        using var f = new Fixture();
        f.Pos.SignIn(Jo);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => f.Service.GetReceiversAsync("trans_a"));
    }

    [Fact]
    public async Task Receiving_records_the_receiver_the_logger_and_one_time_on_the_delivery_and_its_lines()
    {
        using var f = new Fixture();

        await f.Service.ReceiveAsync("trans_a", f.Counts("portal-ben"));

        var transfer = f.Pos.Db.StockTransfers.Single(t => t.TransferId == "trans_a");
        Assert.Equal("Completed", transfer.Status);
        Assert.Equal("portal-ben", transfer.ReceivedByUserId);
        Assert.Equal("Ben Cruz", transfer.ReceivedByName);
        Assert.Equal("portal-ana", transfer.LoggedByUserId);
        Assert.Equal("Ana Lim", transfer.LoggedByName);
        Assert.Equal("Driver arrived late.", transfer.ReceiptNotes);

        var staff = f.Pos.Db.PosStaffUsers.Single(s => s.AuthUserId == "portal-ben");
        var receipts = f.Pos.Db.StockReceivings.Where(r => r.TransferId == "trans_a").ToList();
        Assert.Equal(2, receipts.Count); // the zero-received tub adds no stock row
        Assert.All(receipts, r =>
        {
            Assert.Equal(staff.Id, r.ReceivedBy);
            Assert.Equal("Ben Cruz", r.ReceivedByName);
            Assert.Equal(transfer.ReceivedAt, r.ReceivedAt);
        });
        Assert.Equal(5 + 8, f.Pos.Db.Stocks.Single(s => s.VariationId == 11 && s.LocationId == 8).Quantity);

        var confirmation = f.Ims.Calls.Single();
        Assert.Contains("\"receivedBy\":\"portal-ben\"", confirmation.Body);
        Assert.Contains("\"receivedByName\":\"Ben Cruz\"", confirmation.Body);
    }

    [Fact]
    public async Task The_signed_in_manager_can_be_the_receiver()
    {
        using var f = new Fixture();

        await f.Service.ReceiveAsync("trans_a", f.Counts("portal-ana"));

        var transfer = f.Pos.Db.StockTransfers.Single(t => t.TransferId == "trans_a");
        Assert.Equal("Ana Lim", transfer.ReceivedByName);
        Assert.Equal("Ana Lim", transfer.LoggedByName);
    }

    [Theory]
    [InlineData(null)]          // nobody chosen
    [InlineData("portal-gone")] // assigned to the branch, no longer active
    [InlineData("portal-jo")]   // active, other branch
    [InlineData("portal-nobody")]
    public async Task An_ineligible_receiver_is_refused_before_anything_changes(string? receiver)
    {
        using var f = new Fixture();

        await Assert.ThrowsAsync<ReceiverNotEligibleException>(() => f.Service.ReceiveAsync("trans_a", f.Counts(receiver)));

        f.Pos.Db.ChangeTracker.Clear();
        var transfer = f.Pos.Db.StockTransfers.Single(t => t.TransferId == "trans_a");
        Assert.Equal("Pending Receiving", transfer.Status);
        Assert.Null(transfer.ReceivedByUserId);
        Assert.Empty(f.Pos.Db.StockReceivings);
        Assert.Equal(5, f.Pos.Db.Stocks.Single(s => s.VariationId == 11 && s.LocationId == 8).Quantity);
        Assert.Empty(f.Ims.Calls);
    }

    [Fact]
    public async Task The_controller_tells_the_UI_to_reload_the_roster_when_the_receiver_is_ineligible()
    {
        using var f = new Fixture();

        var result = await f.Controller(Ana).ReceiveTransfer("trans_a", f.Service, f.Counts("portal-jo"));

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("receiver_ineligible", System.Text.Json.JsonSerializer.Serialize(bad.Value));
    }

    [Fact]
    public async Task A_directory_outage_changes_nothing_and_says_to_retry()
    {
        using var f = new Fixture();
        f.Directory.Down = true;

        var result = await f.Controller(Ana).ReceiveTransfer("trans_a", f.Service, f.Counts("portal-ben"));

        Assert.Equal(503, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Empty(f.Pos.Db.StockReceivings);
    }

    [Fact]
    public async Task A_retry_resends_the_original_receiver_and_time_without_a_second_receipt()
    {
        using var f = new Fixture();
        f.Ims.Fail = true;
        await f.Service.ReceiveAsync("trans_a", f.Counts("portal-ben"));
        var transfer = f.Pos.Db.StockTransfers.Single(t => t.TransferId == "trans_a");
        Assert.Equal("Failed", transfer.StatusSyncState);
        var receivedAt = transfer.ReceivedAt!.Value;

        f.Ims.Fail = false;
        f.Pos.SignIn(Owner); // the sweep isn't the receiver
        var healed = await new ReconciliationService(f.Pos.Db, f.Client).RetryFailedStatusCallbacksAsync();

        Assert.Equal(1, healed);
        var resent = f.Ims.Calls.Last();
        Assert.Equal("/api/scms/transfers/trans_a/receive-confirmation", resent.Path);
        Assert.Contains("\"receivedBy\":\"portal-ben\"", resent.Body);
        Assert.Contains($"\"receivedAt\":\"{receivedAt:yyyy-MM-ddTHH:mm:ss.FFFFFFF}", resent.Body);
        Assert.Equal(2, f.Pos.Db.StockReceivings.Count());
        Assert.Equal(5 + 8, f.Pos.Db.Stocks.Single(s => s.VariationId == 11 && s.LocationId == 8).Quantity);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.ReceiveAsync("trans_a", f.Counts("portal-ben")));
    }

    [Fact]
    public async Task The_receipt_shows_every_line_including_a_fully_short_one()
    {
        using var f = new Fixture();
        await f.Service.ReceiveAsync("trans_a", f.Counts("portal-ben"));

        var result = await f.Controller(Ana).GetReceipt("trans_a", f.Service);

        var receipt = Assert.IsType<TransferReceiptDto>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("Branch A", receipt.LocationName);
        Assert.Equal("Ben Cruz", receipt.ReceivedByName);
        Assert.Equal("Ana Lim", receipt.LoggedByName);
        Assert.Equal("Driver arrived late.", receipt.Notes);
        Assert.Collection(receipt.Lines,
            l => { Assert.Equal((10, 8, 0), (l.ExpectedQuantity, l.ReceivedQuantity, l.DamagedQuantity)); Assert.Equal("Pouch 250g", l.VariationName); },
            l => Assert.Equal((4, 3, 1, "1 jar cracked"), (l.ExpectedQuantity, l.ReceivedQuantity, l.DamagedQuantity, l.DiscrepancyReason)),
            l => Assert.Equal((3, 0, "Not loaded on the truck"), (l.ExpectedQuantity, l.ReceivedQuantity, l.DiscrepancyReason)));
    }

    [Fact]
    public async Task Another_branch_cannot_open_the_receipt_by_reference()
    {
        using var f = new Fixture();
        await f.Service.ReceiveAsync("trans_a", f.Counts("portal-ben"));

        Assert.IsType<NotFoundObjectResult>(await f.Controller(Jo).GetReceipt("trans_a", f.Service));
        Assert.IsType<NotFoundObjectResult>(await f.Controller(Ana).GetReceipt("trans_b", f.Service)); // not received
    }

    [Fact]
    public async Task A_legacy_receipt_without_a_receiver_stays_readable()
    {
        using var f = new Fixture();
        var transfer = f.Pos.Db.StockTransfers.Single(t => t.TransferId == "trans_a");
        var receivedAt = DateTime.UtcNow.AddDays(-30);
        transfer.Status = "Completed";
        transfer.ReceivedAt = receivedAt;
        var pouch = transfer.Items.Single(i => i.Sku == "UBE-250");
        pouch.ResolvedVariationId = 11;
        f.Pos.Db.StockReceivings.Add(new StockReceiving { VariationId = 11, LocationId = 8, QuantityReceived = 10, ReceivedAt = receivedAt, TransferId = "trans_a" });
        f.Pos.Db.SaveChanges();

        var receipt = (await f.Service.GetReceiptAsync("trans_a"))!;

        Assert.Null(receipt.ReceivedByName);
        Assert.Null(receipt.LoggedByName);
        Assert.Equal(receivedAt, receipt.ReceivedAt);
        Assert.Equal(10, receipt.Lines.Single(l => l.Sku == "UBE-250").ReceivedQuantity);
    }

    [Fact]
    public async Task Stock_history_links_the_receipt_rows_to_their_delivery()
    {
        using var f = new Fixture();
        await f.Service.ReceiveAsync("trans_a", f.Counts("portal-ben"));

        var inventory = new InventoryService(f.Pos.Db, f.Pos.Accessor, f.Client, f.Pos.Audit);
        var history = await inventory.GetStockMovementsAsync(8, null, null);

        var receipts = history.Where(m => m.MovementType == "Receipt").ToList();
        Assert.Equal(2, receipts.Count);
        Assert.All(receipts, m => Assert.Equal("trans_a", m.TransferId));
    }
}

using System.Buffers.Binary;
using System.IO.Compression;
using Api.Contracts.StockAdjustment;
using Api.Controllers;
using Api.Middlewares;
using Applications.Interfaces;
using Applications.Services;
using Applications.StockLosses;
using Domains.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ApiPos.Tests;

/// <summary>Canvas-style PNGs for tests: transparent pad, black ink.</summary>
public static class TestSignatures
{
    // Declared first: static fields initialise in order, and the pads below use these.
    public static readonly (byte, byte, byte, byte) Ink = (0, 0, 0, 255);
    public static readonly (byte, byte, byte, byte) Clear = (0, 0, 0, 0);

    /// <summary>A diagonal stroke on a 200×80 transparent pad.</summary>
    public static readonly string Signed = DataUrl(Png(200, 80, (x, y) => Math.Abs(y - x * 80 / 200) <= 1 ? Ink : Clear));

    /// <summary>An untouched (or cleared) pad: every pixel transparent.</summary>
    public static readonly string Blank = DataUrl(Png(200, 80, (_, _) => Clear));

    public static string DataUrl(byte[] png) => "data:image/png;base64," + Convert.ToBase64String(png);

    /// <summary>8-bit RGBA, non-interlaced, every row written with <paramref name="filter"/> (0 None, 1 Sub, 2 Up).</summary>
    public static byte[] Png(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel, byte filter = 0)
    {
        var stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        var previous = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var row = new byte[stride];
            for (var x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixel(x, y);
                row[x * 4] = r; row[x * 4 + 1] = g; row[x * 4 + 2] = b; row[x * 4 + 3] = a;
            }
            var start = y * (stride + 1);
            raw[start] = filter;
            for (var i = 0; i < stride; i++)
            {
                var predictor = filter switch { 1 => i >= 4 ? row[i - 4] : 0, 2 => previous[i], _ => 0 };
                raw[start + 1 + i] = (byte)(row[i] - predictor);
            }
            previous = row;
        }

        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 6;

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", idat.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        png.Write(length);
        png.Write(System.Text.Encoding.ASCII.GetBytes(type));
        png.Write(data);
        // SignatureImage doesn't check the CRC, but the PDF renderer's decoder does.
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32([.. System.Text.Encoding.ASCII.GetBytes(type), .. data]));
        png.Write(crc);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}

/// <summary>Issue #18: every stock loss carries a signed name, and each loss opens in a read-only View.</summary>
public class StockLossSignatureTests
{
    private static readonly CurrentUserContext Manager = PosHarness.Staff("portal-user-42", "Ana Reyes", "Manager", 8);
    private static readonly CurrentUserContext OtherBranchManager = PosHarness.Staff("portal-user-77", "Carl Lim", "Manager", 9);
    private static readonly CurrentUserContext Cashier = PosHarness.Staff("portal-cashier-7", "Dina Cruz", "Cashier", 8);

    private static void Seed(PosHarness pos, int stock = 20)
    {
        pos.Db.Locations.Add(new Location { LocationId = 8, LocationName = "Makati Branch", CreatedAt = DateTime.UtcNow });
        pos.Db.Locations.Add(new Location { LocationId = 9, LocationName = "Pasig Branch", CreatedAt = DateTime.UtcNow });
        pos.Db.Products.Add(new Product { ProductId = 1, ProductName = "Ube Halaya", ProductCategory = "Spreads" });
        pos.Db.ProductVariations.Add(new ProductVariation { VariationId = 11, ProductId = 1, VariationName = "UH-300|Jar|300g" });
        pos.Db.ProductPrices.Add(new ProductPrice { PriceId = 1, VariationId = 11, Price = 150m, IsActive = true, EffectiveFrom = DateTime.UtcNow.AddDays(-10), CreatedAt = DateTime.UtcNow.AddDays(-10) });
        pos.Db.Stocks.Add(new Stock { VariationId = 11, LocationId = 8, Quantity = stock, UpdatedAt = DateTime.UtcNow });
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Manager.PortalUserId!, LocationId = 8, IsPrimary = true });
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = OtherBranchManager.PortalUserId!, LocationId = 9, IsPrimary = true });
        pos.Db.PosUserLocations.Add(new PosUserLocation { AuthUserId = Cashier.PortalUserId!, LocationId = 8, IsPrimary = true });
        pos.Db.SaveChanges();
    }

    private static StockAdjustmentService Service(PosHarness pos) =>
        new(pos.Db, new InventoryService(pos.Db, pos.Accessor, null!, pos.Audit), pos.Accessor, pos.Audit, new FakeStaffIdentity(pos.Accessor));

    private static StockAdjustmentController Controller(PosHarness pos) => new(Service(pos), pos.Db)
    {
        ControllerContext = new ControllerContext { HttpContext = pos.Accessor.HttpContext! },
    };

    private static RecordStockLossDto Loss(string reason, string signer = "Ben Santos", string? signature = null, int quantity = 2) => new()
    {
        VariationId = 11, LocationId = 8, Quantity = quantity, LossReason = reason,
        SignerName = signer, Signature = signature ?? TestSignatures.Signed,
    };

    // ── Recording ──

    [Theory]
    [InlineData(StockLossReasons.Damaged, StockLossSigners.PersonResponsible, "Person responsible")]
    [InlineData(StockLossReasons.Mishandled, StockLossSigners.PersonResponsible, "Person responsible")]
    [InlineData(StockLossReasons.Expired, StockLossSigners.VerifiedBy, "Verified by")]
    [InlineData(StockLossReasons.Spoiled, StockLossSigners.VerifiedBy, "Verified by")]
    public async Task Each_reason_saves_and_shows_its_signer_role(string reason, string role, string label)
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);

        var saved = await Service(pos).RecordStockLossAsync(Loss(reason));
        var detail = (await Service(pos).GetStockLossAsync(saved.LossId))!;

        Assert.Equal((role, label, "Ben Santos"), (saved.SignerRole, saved.SignerRoleLabel, saved.SignerName));
        Assert.Equal((role, label, "Ben Santos"), (detail.SignerRole, detail.SignerRoleLabel, detail.SignerName));
        Assert.True(detail.HasSignature);
        Assert.Equal($"/api-pos/inventory/adjustments/losses/{saved.LossId}/signature", detail.SignatureUrl);
    }

    [Fact]
    public async Task The_role_follows_the_reason_submitted_not_an_earlier_draft()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);

        // The draft started as Damaged and was switched to Spoiled before submitting.
        var draft = Loss(StockLossReasons.Damaged);
        draft.LossReason = StockLossReasons.Spoiled;
        var saved = await Service(pos).RecordStockLossAsync(draft);

        Assert.Equal("Verified by", (await Service(pos).GetStockLossAsync(saved.LossId))!.SignerRoleLabel);
        Assert.Equal(StockLossSigners.VerifiedBy, pos.Db.StockAdjustments.Single().SignerRole);
    }

    [Fact]
    public async Task Recorded_by_stays_the_signed_in_manager_and_the_signer_is_stored_separately()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var staff = new FakeStaffIdentity(pos.Accessor);
        var managerStaffId = await staff.CurrentStaffIdAsync();

        await new StockAdjustmentService(pos.Db, new InventoryService(pos.Db, pos.Accessor, null!, pos.Audit), pos.Accessor, pos.Audit, staff)
            .RecordStockLossAsync(Loss(StockLossReasons.Spoiled, signer: "  Ben Santos  "));

        var row = pos.Db.StockAdjustments.Single();
        Assert.Equal(managerStaffId, row.SubmittedBy);
        Assert.Equal(managerStaffId, row.ApprovedBy);
        Assert.Equal("Ben Santos", row.SignerName); // trimmed
    }

    [Fact]
    public async Task A_valid_signed_loss_takes_stock_down_once_and_keeps_the_exact_signature()
    {
        using var pos = new PosHarness();
        Seed(pos, stock: 20);
        pos.SignIn(Manager);

        var saved = await Service(pos).RecordStockLossAsync(Loss(StockLossReasons.Expired, quantity: 5));

        Assert.Equal(15, pos.Db.Stocks.Single().Quantity);
        Assert.Single(pos.Db.StockMovements);
        var stored = pos.Db.StockLossSignatures.Single();
        Assert.Equal(saved.LossId, stored.AdjustmentId);
        Assert.Equal("image/png", stored.ContentType);
        Assert.Equal(TestSignatures.Signed, TestSignatures.DataUrl(stored.ImageData));
    }

    public static TheoryData<string?, string?, string> MissingEvidence => new()
    {
        { "   ", TestSignatures.Signed, StockLossEvidenceException.SignerNameField },
        { null, TestSignatures.Signed, StockLossEvidenceException.SignerNameField },
        { "Ben Santos", null, StockLossEvidenceException.SignatureField },
        { "Ben Santos", "", StockLossEvidenceException.SignatureField },
        { "Ben Santos", TestSignatures.Blank, StockLossEvidenceException.SignatureField },     // untouched or cleared pad
        { "Ben Santos", "data:image/png;base64,not-base64!!", StockLossEvidenceException.SignatureField },
        { "Ben Santos", "data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=", StockLossEvidenceException.SignatureField },
        { "<b>Ben</b>", TestSignatures.Signed, StockLossEvidenceException.SignerNameField },
    };

    [Theory]
    [MemberData(nameof(MissingEvidence))]
    public async Task Missing_or_blank_evidence_is_refused_and_changes_nothing(string? signer, string? signature, string field)
    {
        using var pos = new PosHarness();
        Seed(pos, stock: 20);
        pos.SignIn(Manager);
        var dto = Loss(StockLossReasons.Damaged);
        dto.SignerName = signer!;
        dto.Signature = signature!;

        var error = await Assert.ThrowsAsync<StockLossEvidenceException>(() => Service(pos).RecordStockLossAsync(dto));

        Assert.Equal(field, error.Field);
        Assert.Equal(20, pos.Db.Stocks.Single().Quantity);
        Assert.Empty(pos.Db.StockAdjustments);
        Assert.Empty(pos.Db.StockLossSignatures);
        Assert.Empty(pos.Db.StockMovements);
    }

    [Fact]
    public async Task The_api_names_the_field_that_needs_attention()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var dto = Loss(StockLossReasons.Expired, signature: TestSignatures.Blank);

        var result = await Controller(pos).RecordStockLoss(dto);

        var problem = Assert.IsType<ValidationProblemDetails>(Assert.IsAssignableFrom<ObjectResult>(result).Value);
        Assert.Contains("blank", Assert.Single(problem.Errors[StockLossEvidenceException.SignatureField]));
        Assert.Equal(20, pos.Db.Stocks.Single().Quantity);
    }

    // ── The recording manager can't verify their own expired or spoiled loss ──

    [Theory]
    [InlineData(StockLossReasons.Expired, "Ana Reyes")]
    [InlineData(StockLossReasons.Spoiled, "  ana   REYES ")]
    [InlineData(StockLossReasons.Expired, "portal-user-42")] // the username
    public async Task The_recording_manager_cannot_verify_an_expired_or_spoiled_loss(string reason, string signer)
    {
        using var pos = new PosHarness();
        Seed(pos, stock: 20);
        pos.SignIn(Manager);

        var error = await Assert.ThrowsAsync<StockLossEvidenceException>(() => Service(pos).RecordStockLossAsync(Loss(reason, signer: signer)));

        Assert.Equal(StockLossEvidenceException.SignerNameField, error.Field);
        Assert.Equal(20, pos.Db.Stocks.Single().Quantity);
        Assert.Empty(pos.Db.StockAdjustments);
    }

    [Fact]
    public async Task The_recording_manager_is_matched_by_their_portal_name_too()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var directory = new FakeStaffDirectory(new PortalPosUser("portal-user-42", "ana", "Anastasia", "Reyes", "ana@example.com", "Manager"));
        var service = new StockAdjustmentService(pos.Db, new InventoryService(pos.Db, pos.Accessor, null!, pos.Audit), pos.Accessor, pos.Audit, new FakeStaffIdentity(pos.Accessor), directory);

        await Assert.ThrowsAsync<StockLossEvidenceException>(() => service.RecordStockLossAsync(Loss(StockLossReasons.Spoiled, signer: "Anastasia Reyes")));
        Assert.Empty(pos.Db.StockAdjustments);
    }

    [Theory]
    [InlineData(StockLossReasons.Damaged)]
    [InlineData(StockLossReasons.Mishandled)]
    public async Task The_recording_manager_may_still_be_the_person_responsible(string reason)
    {
        using var pos = new PosHarness();
        Seed(pos, stock: 20);
        pos.SignIn(Manager);

        await Service(pos).RecordStockLossAsync(Loss(reason, signer: "Ana Reyes"));

        Assert.Equal("Ana Reyes", pos.Db.StockAdjustments.Single().SignerName);
        Assert.Equal(18, pos.Db.Stocks.Single().Quantity);
    }

    [Theory]
    [InlineData(StockLossReasons.Expired, false)]
    [InlineData(StockLossReasons.Spoiled, false)]
    [InlineData(StockLossReasons.Mishandled, true)]
    [InlineData(null, true)]
    public async Task The_signer_list_leaves_out_the_manager_only_for_expired_and_spoiled(string? reason, bool listsManager)
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var directory = new FakeStaffDirectory(
            new PortalPosUser("portal-user-42", "ana", "Ana", "Reyes", "ana@example.com", "Manager"),
            new PortalPosUser("portal-cashier-7", "dina", "Dina", "Cruz", "dina@example.com", "Cashier"));
        var controller = new InventoryController(new InventoryService(pos.Db, pos.Accessor, null!, pos.Audit))
        {
            ControllerContext = new ControllerContext { HttpContext = pos.Accessor.HttpContext! },
        };

        var result = await controller.GetStockLossSigners(8, reason, new LocationService(pos.Db, pos.Audit), directory, CancellationToken.None);

        var names = Assert.IsType<string[]>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Contains("Dina Cruz", names);
        Assert.Equal(listsManager, names.Contains("Ana Reyes"));
    }

    [Fact]
    public async Task The_missing_name_message_uses_the_role_for_the_reason()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);

        var verified = await Assert.ThrowsAsync<StockLossEvidenceException>(() => Service(pos).RecordStockLossAsync(Loss(StockLossReasons.Spoiled, signer: " ")));
        var responsible = await Assert.ThrowsAsync<StockLossEvidenceException>(() => Service(pos).RecordStockLossAsync(Loss(StockLossReasons.Mishandled, signer: " ")));

        Assert.Contains("verified", verified.Message);
        Assert.Contains("person responsible", responsible.Message);
    }

    // ── Signature image checks ──

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public void A_stroke_counts_as_ink_whatever_row_filter_the_encoder_chose(byte filter)
    {
        var png = TestSignatures.Png(120, 40, (x, y) => y == 20 && x is > 10 and < 100 ? TestSignatures.Ink : TestSignatures.Clear, filter);

        Assert.Equal(89, SignatureImage.CountInkPixels(png));
    }

    [Fact]
    public void A_white_filled_pad_with_nothing_drawn_is_blank()
    {
        var white = TestSignatures.DataUrl(TestSignatures.Png(200, 80, (_, _) => (255, 255, 255, 255)));

        var (png, error) = SignatureImage.Parse(white);

        Assert.Null(png);
        Assert.Contains("blank", error);
    }

    [Fact]
    public void A_single_tap_is_not_a_signature()
    {
        var tap = TestSignatures.DataUrl(TestSignatures.Png(200, 80, (x, y) => x == 5 && y == 5 ? TestSignatures.Ink : TestSignatures.Clear));

        Assert.Null(SignatureImage.Parse(tap).Png);
    }

    [Fact]
    public void Oversized_and_truncated_images_are_refused()
    {
        Assert.Null(SignatureImage.Parse(TestSignatures.DataUrl(TestSignatures.Png(2001, 10, (_, _) => TestSignatures.Ink))).Png);

        var png = TestSignatures.Png(200, 80, (_, _) => TestSignatures.Ink);
        Assert.Null(SignatureImage.Parse(TestSignatures.DataUrl(png[..(png.Length / 2)])).Png);
    }

    // ── Viewing ──

    [Fact]
    public async Task Each_row_opens_its_own_signer_and_signature()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var otherSignature = TestSignatures.DataUrl(TestSignatures.Png(200, 80, (x, y) => y == 40 ? TestSignatures.Ink : TestSignatures.Clear));

        var first = await Service(pos).RecordStockLossAsync(Loss(StockLossReasons.Damaged, signer: "Ben Santos"));
        var second = await Service(pos).RecordStockLossAsync(Loss(StockLossReasons.Expired, signer: "Cora Diaz", signature: otherSignature));
        var controller = Controller(pos);

        var a = (StockLossDetailDto)Assert.IsType<OkObjectResult>(await controller.GetStockLoss(first.LossId)).Value!;
        var b = (StockLossDetailDto)Assert.IsType<OkObjectResult>(await controller.GetStockLoss(second.LossId)).Value!;
        Assert.Equal(("Ben Santos", "Person responsible"), (a.SignerName, a.SignerRoleLabel));
        Assert.Equal(("Cora Diaz", "Verified by"), (b.SignerName, b.SignerRoleLabel));

        var imageA = Assert.IsType<FileContentResult>(await controller.GetStockLossSignature(first.LossId));
        var imageB = Assert.IsType<FileContentResult>(await controller.GetStockLossSignature(second.LossId));
        Assert.Equal("image/png", imageA.ContentType);
        Assert.Equal(TestSignatures.Signed, TestSignatures.DataUrl(imageA.FileContents));
        Assert.Equal(otherSignature, TestSignatures.DataUrl(imageB.FileContents));
    }

    [Fact]
    public async Task The_detail_carries_everything_the_view_shows()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var dto = Loss(StockLossReasons.Spoiled, quantity: 3);
        dto.Notes = "Lid cracked in the chiller; contents fermented.";
        var saved = await Service(pos).RecordStockLossAsync(dto);

        var detail = (await Service(pos).GetStockLossAsync(saved.LossId))!;

        Assert.Equal(saved.LossId, detail.LossId);
        Assert.Equal(("Ube Halaya", "UH-300|Jar|300g", "Makati Branch"), (detail.ProductName, detail.VariationName, detail.LocationName));
        Assert.Equal((3, "Spoiled", dto.Notes), (detail.Quantity, detail.LossReason, detail.Notes));
        Assert.Equal((150m, 450m), (detail.UnitPrice!.Value, detail.LossValue!.Value));
        Assert.NotEqual(default, detail.RecordedAt);
    }

    [Fact]
    public async Task An_older_loss_still_opens_with_its_signer_marked_not_recorded()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.Db.StockAdjustments.Add(new StockAdjustment
        {
            AdjustmentId = 500, VariationId = 11, LocationId = 8, AdjustmentType = InventoryService.StockLossType,
            Quantity = -4, Reason = "Damaged: Dropped crate", LossReason = StockLossReasons.Damaged, UnitPrice = 150m,
            Status = "Approved", SubmittedBy = 3, ApprovedBy = 3, CreatedAt = DateTime.UtcNow.AddDays(-30),
        });
        pos.Db.SaveChanges();
        pos.SignIn(Manager);
        var controller = Controller(pos);

        var detail = (StockLossDetailDto)Assert.IsType<OkObjectResult>(await controller.GetStockLoss(500)).Value!;

        Assert.Equal(("Dropped crate", 4, 600m), (detail.Notes, detail.Quantity, detail.LossValue!.Value));
        Assert.Equal("Person responsible", detail.SignerRoleLabel); // the label still applies…
        Assert.Null(detail.SignerName);                               // …but nobody signed: "Not recorded"
        Assert.False(detail.HasSignature);
        Assert.Null(detail.SignatureUrl);
        Assert.IsType<NotFoundObjectResult>(await controller.GetStockLossSignature(500));
    }

    [Fact]
    public async Task A_manager_from_another_branch_cannot_open_the_details_or_the_signature()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var saved = await Service(pos).RecordStockLossAsync(Loss(StockLossReasons.Damaged));

        pos.SignIn(OtherBranchManager);
        var controller = Controller(pos);

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await controller.GetStockLoss(saved.LossId)).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await controller.GetStockLossSignature(saved.LossId)).StatusCode);
    }

    [Fact]
    public async Task Cashiers_have_no_stock_loss_access_even_in_their_own_branch()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.SignIn(Manager);
        var saved = await Service(pos).RecordStockLossAsync(Loss(StockLossReasons.Damaged));

        pos.SignIn(Cashier);
        var controller = Controller(pos);

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await controller.GetStockLoss(saved.LossId)).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await controller.GetStockLossSignature(saved.LossId)).StatusCode);
    }

    [Fact]
    public async Task Ids_that_are_not_stock_losses_are_not_found()
    {
        using var pos = new PosHarness();
        Seed(pos);
        pos.Db.StockAdjustments.Add(new StockAdjustment
        {
            AdjustmentId = 600, VariationId = 11, LocationId = 8, AdjustmentType = "Damage",
            Quantity = -1, Reason = "Pending report", Status = "PendingApproval", SubmittedBy = 1, CreatedAt = DateTime.UtcNow,
        });
        pos.Db.SaveChanges();
        pos.SignIn(Manager);
        var controller = Controller(pos);

        Assert.IsType<NotFoundObjectResult>(await controller.GetStockLoss(600));
        Assert.IsType<NotFoundObjectResult>(await controller.GetStockLoss(9999));
        Assert.IsType<NotFoundObjectResult>(await controller.GetStockLossSignature(9999));
    }
}

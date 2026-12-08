using Applications.ProofFiles;

namespace ApiPos.Tests;

public class ProofMetadataMismatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid FileId = Guid.Parse("c227ab17-191f-4940-abb6-8cc76e9e3cce");

    private static readonly ProofReference Upload = new()
    {
        FileId = FileId,
        StaffId = "staff-1",
        OrderId = 0,
        Kind = ProofKinds.GcashReceipt,
        Filename = "gcash-receipt.jpg",
        ContentType = FileStorageValues.Jpeg,
        Size = 1234,
        Phase = ProofReferencePhases.Pending,
        ExpiresAt = Now.AddMinutes(15).ToUnixTimeSeconds(),
    };

    private static StoredFile Matching() => new()
    {
        Id = FileId,
        Status = FileStorageValues.Active,
        Visibility = FileStorageValues.Private,
        RetentionType = FileStorageValues.Temporary,
        ExpiresAt = Now.AddDays(1),
        ContentType = FileStorageValues.Jpeg,
        Size = 1234,
    };

    [Fact]
    public void A_matching_confirm_response_has_no_mismatches() =>
        Assert.Empty(ProofUploadService.MetadataMismatches(Matching(), Upload, Now));

    [Fact]
    public void A_missing_expiry_is_named()
    {
        var found = ProofUploadService.MetadataMismatches(Matching() with { ExpiresAt = null }, Upload, Now);
        Assert.Equal(["expiresAt: expected a future time, got none"], found);
    }

    [Fact]
    public void Each_differing_field_is_named_with_both_values()
    {
        var confirmed = Matching() with
        {
            Status = "Active",
            Visibility = "",
            RetentionType = "permanent",
            ExpiresAt = Now.AddSeconds(-1),
            ContentType = "image/png",
            Size = 0,
        };

        var found = ProofUploadService.MetadataMismatches(confirmed, Upload, Now);

        Assert.Equal(6, found.Count);
        Assert.Contains("status: expected 'active', got 'Active'", found);
        Assert.Contains("visibility: expected 'private', got ''", found);
        Assert.Contains("retentionType: expected 'temporary', got 'permanent'", found);
        Assert.Contains(found, m => m.StartsWith("expiresAt: expected after "));
        Assert.Contains("contentType: expected 'image/jpeg', got 'image/png'", found);
        Assert.Contains($"size: expected 1 to {ProofStorageOptions.MaxJpegBytes}, got 0", found);
    }

    [Fact]
    public void A_stored_size_other_than_the_declared_one_is_allowed_within_the_budget()
    {
        // Seen live: browser declared 35738 bytes, storage re-encoded and reported 45121.
        Assert.Empty(ProofUploadService.MetadataMismatches(Matching() with { Size = 45121 }, Upload, Now));
        Assert.Equal([$"size: expected 1 to {ProofStorageOptions.MaxJpegBytes}, got {ProofStorageOptions.MaxJpegBytes + 1}"],
            ProofUploadService.MetadataMismatches(Matching() with { Size = ProofStorageOptions.MaxJpegBytes + 1 }, Upload, Now));
    }

    [Fact]
    public void A_wrapped_or_empty_body_shows_up_as_an_id_mismatch()
    {
        var found = ProofUploadService.MetadataMismatches(new StoredFile(), Upload, Now);
        Assert.Contains($"id: expected {FileId:D}, got {Guid.Empty:D}", found);
    }
}

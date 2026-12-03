using Api.Middlewares;
using Applications.Interfaces;
using Applications.ProofFiles;
using Domains.Entities;
using Infrastructures.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Applications.GcashPayments;

/// <summary>What the cashier entered in the wallet-check prompt, checked and ready to save.</summary>
public sealed record GcashEvidenceInput(string Reference, ProofReference Receipt, string AttemptId);

public interface IGcashEvidenceService
{
    /// <summary>Early feedback for the prompt. The unique index still decides concurrent saves.</summary>
    Task<bool> IsReferenceAvailableAsync(string canonicalReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// The reference, the receipt upload and the attempt they belong to, or a
    /// <see cref="GcashEvidenceException"/> naming the input to fix. <paramref name="orderId"/> is 0 at checkout.
    /// </summary>
    Task<GcashEvidenceInput> RequireAsync(int orderId, string? reference, string? receiptReference, string? attemptId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the evidence row and the receipt's storage task for this payment, to be saved in the
    /// caller's commit together with the payment and the order change.
    /// </summary>
    Task<ProofFileTask> AddAsync(Order order, Payment payment, string stage, GcashEvidenceInput input, DateTime now);

    /// <summary>The field-level refusal for a unique-constraint clash on GCash evidence, or null for anything else.</summary>
    GcashEvidenceException? Explain(DbUpdateException exception);

    /// <summary>Links the receipt to its order and keeps it; the background sweep retries what doesn't finish now.</summary>
    Task<bool> FinalizeAsync(ProofFileTask task);
}

public sealed class GcashEvidenceService : IGcashEvidenceService
{
    private const string ReceiptRefused = "Upload the GCash receipt again: the earlier upload is missing, expired, or from another payment.";

    private readonly PosDbContext _db;
    private readonly IProofUploadService _uploads;
    private readonly IProofFileFinalizer? _finalizer;
    private readonly IPosStaffIdentity _staff;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<GcashEvidenceService> _logger;

    public GcashEvidenceService(PosDbContext db, IProofUploadService uploads, IPosStaffIdentity staff, IHttpContextAccessor httpContextAccessor,
        ILogger<GcashEvidenceService> logger, IProofFileFinalizer? finalizer = null)
    {
        _db = db;
        _uploads = uploads;
        _staff = staff;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
        _finalizer = finalizer;
    }

    public Task<bool> IsReferenceAvailableAsync(string canonicalReference, CancellationToken cancellationToken = default) =>
        _db.GcashPaymentEvidence.AsNoTracking().AllAsync(e => e.ReferenceNumber != canonicalReference, cancellationToken);

    public async Task<GcashEvidenceInput> RequireAsync(int orderId, string? reference, string? receiptReference, string? attemptId,
        CancellationToken cancellationToken = default)
    {
        var attempt = attemptId?.Trim();
        if (string.IsNullOrEmpty(attempt) || attempt.Length > ProofUploadService.MaxAttemptIdLength)
            throw new GcashEvidenceException(StatusCodes.Status400BadRequest, "payment", "The payment attempt is missing. Close the dialog and start again.");

        var canonical = GcashReference.Normalize(reference);
        if (GcashReference.Problem(canonical) is { } problem)
            throw new GcashEvidenceException(StatusCodes.Status400BadRequest, "reference", problem);

        if (string.IsNullOrWhiteSpace(receiptReference))
            throw new GcashEvidenceException(StatusCodes.Status400BadRequest, "receipt", "Upload a photo or screenshot of the GCash receipt.");

        ProofReference receipt;
        try
        {
            receipt = _uploads.OpenReadyReference(orderId, ProofKinds.GcashReceipt, receiptReference, attempt);
        }
        catch (InvalidOperationException)
        {
            throw new GcashEvidenceException(StatusCodes.Status400BadRequest, "receipt", ReceiptRefused);
        }

        if (!await IsReferenceAvailableAsync(canonical!, cancellationToken))
            throw GcashEvidenceException.Used();
        // A receipt File backs one transfer: a deposit's receipt can't be sent again for the balance.
        if (await _db.GcashPaymentEvidence.AsNoTracking().AnyAsync(e => e.ReceiptFileId == receipt.FileId, cancellationToken) ||
            await _db.ProofFileTasks.AsNoTracking().AnyAsync(t => t.FileId == receipt.FileId, cancellationToken))
            throw GcashEvidenceException.ReceiptUsed();

        return new GcashEvidenceInput(canonical!, receipt, attempt);
    }

    public async Task<ProofFileTask> AddAsync(Order order, Payment payment, string stage, GcashEvidenceInput input, DateTime now)
    {
        var user = _httpContextAccessor.HttpContext?.GetCurrentUser();
        payment.GatewayReferenceNumber = input.Reference;
        await _db.GcashPaymentEvidence.AddAsync(new GcashPaymentEvidence
        {
            OrderId = order.OrderId,
            Payment = payment,
            Stage = stage,
            Amount = payment.AmountPaid,
            ReferenceNumber = input.Reference,
            ReceiptFileId = input.Receipt.FileId,
            AttemptId = input.AttemptId,
            ConfirmedBy = await _staff.CurrentStaffIdAsync(),
            ConfirmedByStaffId = ProofUploadService.StaffIdOf(user),
            ConfirmedByName = user is null ? null : (string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName),
            ConfirmedAt = now,
        });

        var task = new ProofFileTask
        {
            OrderId = order.OrderId,
            Kind = ProofKinds.GcashReceipt,
            FileId = input.Receipt.FileId,
            Stage = ProofFileTaskStages.Pending,
            FileExpiresAt = input.Receipt.FileExpiresAt is { } expires ? DateTimeOffset.FromUnixTimeSeconds(expires).UtcDateTime : null,
            NextAttemptAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await _db.ProofFileTasks.AddAsync(task);
        return task;
    }

    public GcashEvidenceException? Explain(DbUpdateException exception) =>
        exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } clash
            ? clash.ConstraintName switch
            {
                GcashEvidenceIndexes.Reference => GcashEvidenceException.Used(),
                GcashEvidenceIndexes.Receipt or "IX_ProofFileTasks_FileId" => GcashEvidenceException.ReceiptUsed(),
                GcashEvidenceIndexes.OrderStage => new GcashEvidenceException(StatusCodes.Status409Conflict, "payment",
                    "This payment was already recorded from another register. Reopen the order to see its balance."),
                _ => null,
            }
            : null;

    public async Task<bool> FinalizeAsync(ProofFileTask task)
    {
        if (_finalizer == null) return false;
        try
        {
            return await _finalizer.RunAsync(task.Id) == ProofFileTaskStages.Done;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Attaching GCash receipt File {FileId} for order {OrderId} will be retried.", task.FileId, task.OrderId);
            return false;
        }
    }
}

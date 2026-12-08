using Infrastructures.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Applications.Services;

/// <summary>
/// The money that went through one shift's cash drawer.
/// <para>
/// <see cref="CashTendered"/> is what customers handed over for cash sales and <see cref="ChangeGiven"/>
/// is what the cashier handed back. <see cref="KeptChange"/> is change customers let the store keep:
/// it stays in the drawer, so <c>CashTendered - ChangeGiven</c> is <c>CashSales + KeptChange</c>.
/// The drawer should then hold <c>starting cash + CashTendered - ChangeGiven - CashRefunds</c>.
/// </para>
/// </summary>
public readonly record struct ShiftCashTotals(
    decimal CashSales,
    decimal CashRefunds,
    decimal NonCashSales,
    decimal CashTendered,
    decimal ChangeGiven,
    decimal KeptChange = 0)
{
    public static readonly ShiftCashTotals Zero = new(0, 0, 0, 0, 0, 0);

    public decimal ExpectedCash(decimal startingCash) => startingCash + CashTendered - ChangeGiven - CashRefunds;
}

/// <summary>
/// Works out <see cref="ShiftCashTotals"/> for starting-cash entries. A closed shift is counted up to
/// its end; a shift still open is counted up to <c>asOf</c>, so the Money Audit can show the running
/// expected cash before the cashier counts the drawer.
/// <list type="bullet">
/// <item>Only cash goes into the drawer. GCash and other wallet payments are reported separately.</item>
/// <item>Change is the amount tendered less the amount paid, for cash payments with a recorded tender,
/// less any change the customer let the store keep. Sales recorded without a tender (older orders)
/// count as paid exactly, with no change.</item>
/// <item>Refunds only come out of the drawer when the order was paid in cash.</item>
/// <item>A branch has one shift (one drawer) per business day, so every sale at the branch counts once,
/// whoever rang it up: the cashier, or a manager covering the register (issue #42). Who rang up each
/// sale stays on the order.</item>
/// <item>A shift never counts past the end of its business day.</item>
/// </list>
/// </summary>
public static class ShiftCashCalculator
{
    /// <summary>
    /// <c>shift</c>: each entry's branch and counting window. <c>received</c>: one row per payment the
    /// shift counts, whoever rang it up. The totals and the per-sale list read the same rows, so a
    /// payment is counted once in both.
    /// </summary>
    private const string ShiftReceiptsCte = """
                WITH shift AS (
                    SELECT
                        e."Id",
                        e."LocationId",
                        (e."BusinessDate"::timestamp AT TIME ZONE 'Asia/Manila') AS "Start",
                        -- Never past the business day: the next day's sales belong to the next day's shift,
                        -- even while this one is still open (not yet auto-closed).
                        LEAST(
                            COALESCE(e."EndShiftAt", @asOf),
                            ((e."BusinessDate" + 1)::timestamp AT TIME ZONE 'Asia/Manila')) AS "Cutoff"
                    FROM public."StartingCashEntries" e
                    WHERE e."Id" = ANY(@entryIds)
                ),
                received AS (
                    SELECT
                        s."Id" AS "EntryId",
                        o."OrderId",
                        o."OrderNumber",
                        o."SubmittedBy",
                        p."PaidAt" AS "PaidAt",
                        COALESCE(p."PaymentChannel", o."PaymentMethod") AS "Channel",
                        COALESCE(LOWER(p."PaymentChannel"), '') = 'cash' AS "IsCash",
                        p."AmountPaid" AS "Amount",
                        CASE
                            WHEN COALESCE(LOWER(p."PaymentChannel"), '') = 'cash' AND o."AmountTendered" IS NOT NULL
                                THEN GREATEST(o."AmountTendered" - p."AmountPaid" - COALESCE(o."KeptChange", 0), 0)
                            ELSE 0
                        END AS "Change",
                        CASE
                            WHEN COALESCE(LOWER(p."PaymentChannel"), '') = 'cash' THEN COALESCE(o."KeptChange", 0)
                            ELSE 0
                        END AS "Kept"
                    FROM shift s
                    JOIN public."Orders" o ON o."LocationId" = s."LocationId"
                    JOIN public."Payments" p ON p."OrderId" = o."OrderId"
                    WHERE p."PaymentStatus" IN ('Success', 'Paid')
                      AND p."PaidAt" >= s."Start"
                      AND p."PaidAt" < s."Cutoff"
                      AND o."OrderStatus" <> 'Voided'
                      -- A cancelled order's forfeited (non-refundable) downpayment is still money received.
                      AND (o."OrderStatus" <> 'Cancelled' OR o."PaymentStatus" = 'Forfeited')
                    UNION ALL
                    -- Paid orders from before payments were recorded separately.
                    SELECT
                        s."Id",
                        o."OrderId",
                        o."OrderNumber",
                        o."SubmittedBy",
                        o."CreatedAt",
                        o."PaymentMethod",
                        COALESCE(LOWER(o."PaymentMethod"), '') = 'cash',
                        o."TotalAmount",
                        CASE
                            WHEN COALESCE(LOWER(o."PaymentMethod"), '') = 'cash' AND o."AmountTendered" IS NOT NULL
                                THEN GREATEST(o."AmountTendered" - o."TotalAmount" - COALESCE(o."KeptChange", 0), 0)
                            ELSE 0
                        END,
                        CASE
                            WHEN COALESCE(LOWER(o."PaymentMethod"), '') = 'cash' THEN COALESCE(o."KeptChange", 0)
                            ELSE 0
                        END
                    FROM shift s
                    JOIN public."Orders" o ON o."LocationId" = s."LocationId"
                    WHERE o."CreatedAt" >= s."Start"
                      AND o."CreatedAt" < s."Cutoff"
                      AND o."PaymentStatus" = 'Paid'
                      AND o."OrderStatus" NOT IN ('Voided', 'Cancelled')
                      AND NOT EXISTS (
                          SELECT 1
                          FROM public."Payments" p
                          WHERE p."OrderId" = o."OrderId"
                            AND p."PaymentStatus" IN ('Success', 'Paid')
                      )
                )
        """;

    public static async Task<Dictionary<int, ShiftCashTotals>> CalculateAsync(
        PosDbContext db,
        IReadOnlyCollection<int> entryIds,
        DateTime asOf,
        CancellationToken cancellationToken = default)
    {
        var totals = new Dictionary<int, ShiftCashTotals>();
        if (entryIds.Count == 0) return totals;

        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var closeConnectionWhenDone = connection.State != System.Data.ConnectionState.Open;
        if (closeConnectionWhenDone)
            await connection.OpenAsync(cancellationToken);

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;
            command.CommandText = ShiftReceiptsCte + Environment.NewLine + """
                SELECT
                    s."Id",
                    COALESCE((SELECT SUM(r."Amount") FROM received r WHERE r."EntryId" = s."Id" AND r."IsCash"), 0) AS "CashSales",
                    COALESCE((
                        -- The amount handed back (a Senior/PWD unit refunds its discounted price).
                        SELECT SUM(CASE
                            WHEN refund."RefundAmount" > 0 THEN refund."RefundAmount"
                            ELSE item."UnitPrice" * refund."QuantityToReturn"
                        END)
                        FROM public."RefundRequests" refund
                        JOIN public."OrderItems" item
                          ON item."OrderId" = refund."OrderId"
                         AND item."VariationId" = refund."VariationId"
                        JOIN public."Orders" o ON o."OrderId" = refund."OrderId"
                        WHERE refund."LocationId" = s."LocationId"
                          AND refund."Status" = 'Approved'
                          AND refund."ApprovedAt" >= s."Start"
                          AND refund."ApprovedAt" < s."Cutoff"
                          AND LOWER(o."PaymentMethod") = 'cash'
                    ), 0)
                    +
                    COALESCE((
                        SELECT SUM(o."TotalAmount")
                        FROM public."Orders" o
                        WHERE o."LocationId" = s."LocationId"
                          AND o."OrderStatus" = 'Refunded'
                          AND LOWER(o."PaymentMethod") = 'cash'
                          AND o."ApprovedAt" >= s."Start"
                          AND o."ApprovedAt" < s."Cutoff"
                          AND NOT EXISTS (
                              SELECT 1
                              FROM public."RefundRequests" refund
                              WHERE refund."OrderId" = o."OrderId"
                                AND refund."Status" = 'Approved'
                          )
                    ), 0) AS "CashRefunds",
                    COALESCE((SELECT SUM(r."Amount") FROM received r WHERE r."EntryId" = s."Id" AND NOT r."IsCash"), 0) AS "NonCashSales",
                    COALESCE((SELECT SUM(r."Change") FROM received r WHERE r."EntryId" = s."Id" AND r."IsCash"), 0) AS "ChangeGiven",
                    COALESCE((SELECT SUM(r."Kept") FROM received r WHERE r."EntryId" = s."Id" AND r."IsCash"), 0) AS "KeptChange"
                FROM shift s
                """;
            command.Parameters.AddWithValue("entryIds", NpgsqlDbType.Array | NpgsqlDbType.Integer, entryIds.ToArray());
            command.Parameters.AddWithValue("asOf", NpgsqlDbType.TimestampTz, DateTime.SpecifyKind(asOf, DateTimeKind.Utc));

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var cashSales = reader.GetDecimal(1);
                var change = reader.GetDecimal(4);
                var kept = reader.GetDecimal(5);
                totals[reader.GetInt32(0)] = new ShiftCashTotals(
                    CashSales: cashSales,
                    CashRefunds: reader.GetDecimal(2),
                    NonCashSales: reader.GetDecimal(3),
                    CashTendered: cashSales + change + kept,
                    ChangeGiven: change,
                    KeptChange: kept);
            }

            return totals;
        }
        finally
        {
            if (closeConnectionWhenDone)
                await connection.CloseAsync();
        }
    }

    /// <summary>
    /// The payments one shift counts, oldest first, each with who rang up the sale
    /// (<c>Orders.SubmittedBy</c>). Same rows as <see cref="CalculateAsync"/>, so the list adds up to the
    /// shift's cash and GCash totals. Refunds aren't listed; they are in the shift totals.
    /// </summary>
    public static async Task<List<ShiftSale>> ListSalesAsync(
        PosDbContext db,
        int entryId,
        DateTime asOf,
        CancellationToken cancellationToken = default)
    {
        var sales = new List<ShiftSale>();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var closeConnectionWhenDone = connection.State != System.Data.ConnectionState.Open;
        if (closeConnectionWhenDone)
            await connection.OpenAsync(cancellationToken);

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;
            command.CommandText = ShiftReceiptsCte + Environment.NewLine + """
                SELECT r."OrderId", r."OrderNumber", r."PaidAt", r."Amount", r."Channel", r."IsCash",
                       r."Change", r."Kept", r."SubmittedBy", su."DisplayName", su."Username"
                FROM received r
                LEFT JOIN public."PosStaffUsers" su ON su."Id" = r."SubmittedBy"
                ORDER BY r."PaidAt", r."OrderId"
                """;
            command.Parameters.AddWithValue("entryIds", NpgsqlDbType.Array | NpgsqlDbType.Integer, new[] { entryId });
            command.Parameters.AddWithValue("asOf", NpgsqlDbType.TimestampTz, DateTime.SpecifyKind(asOf, DateTimeKind.Utc));

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                sales.Add(new ShiftSale(
                    OrderId: reader.GetInt32(0),
                    OrderNumber: reader.IsDBNull(1) ? null : reader.GetString(1),
                    PaidAt: DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                    Amount: reader.GetDecimal(3),
                    PaymentMethod: reader.IsDBNull(4) ? null : reader.GetString(4),
                    IsCash: reader.GetBoolean(5),
                    ChangeGiven: reader.GetDecimal(6),
                    KeptChange: reader.GetDecimal(7),
                    StaffId: reader.IsDBNull(8) ? null : reader.GetInt32(8),
                    StaffDisplayName: reader.IsDBNull(9) ? null : reader.GetString(9),
                    StaffUsername: reader.IsDBNull(10) ? null : reader.GetString(10)));
            }

            return sales;
        }
        finally
        {
            if (closeConnectionWhenDone)
                await connection.CloseAsync();
        }
    }
}

/// <summary>One payment counted by a shift, and the employee who rang up its sale (null for older sales).</summary>
public sealed record ShiftSale(
    int OrderId,
    string? OrderNumber,
    DateTime PaidAt,
    decimal Amount,
    string? PaymentMethod,
    bool IsCash,
    decimal ChangeGiven,
    decimal KeptChange,
    int? StaffId,
    string? StaffDisplayName,
    string? StaffUsername);

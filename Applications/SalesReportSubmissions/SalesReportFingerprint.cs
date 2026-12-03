using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Api.Contracts.Analytics;

namespace Applications.SalesReportSubmissions;

/// <summary>
/// A short hash of what a Sales Report says: its period, branch scope and every figure on it.
/// Moments that change on their own (when it was generated, how many days a refund request has
/// waited, where an in-progress comparison period stops) are left out, so two loads of the same
/// figures agree and any change to a figure gives a new fingerprint.
/// </summary>
public static class SalesReportFingerprint
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    /// <param name="locations">The branches the figures cover; null for every branch.</param>
    public static string Of(SalesReportDto report, IEnumerable<int>? locations)
    {
        var snapshot = new
        {
            report.PeriodFrom,
            report.PeriodTo,
            Locations = locations?.Distinct().OrderBy(id => id).ToArray(),
            report.Current,
            report.Previous,
            report.ByBranch,
            report.ByChannel,
            report.ByPaymentMethod,
            report.ByProduct,
            report.ByLossReason,
            report.TrendGranularity,
            report.Trend,
            PendingRefunds = new
            {
                report.PendingRefunds.Opening,
                report.PendingRefunds.NewRequests,
                report.PendingRefunds.Approved,
                report.PendingRefunds.Rejected,
                report.PendingRefunds.Closing,
                Open = report.PendingRefunds.OpenRequests.Select(r => new { r.OrderId, r.OrderNumber, r.Branch, r.Reason, r.RequestedAt, r.Amount }),
            },
        };

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot, Json)));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}

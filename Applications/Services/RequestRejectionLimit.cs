using Domains.Entities;

namespace Applications.Services;

/// <summary>
/// An order may be put up for a void, or for a refund, at most <see cref="MaxRequests"/> times.
/// Each rejected request uses one attempt; once that many have been rejected the order is no longer
/// eligible for that kind of request. Void and refund attempts are counted separately.
/// </summary>
public static class RequestRejectionLimit
{
    public const int MaxRequests = 3;

    // RejectVoidAsync / RejectRefundAsync write these remarks on the history row that leaves the requested status.
    private const string VoidRejectedRemark = "Void rejected:";
    private const string RefundRejectedRemark = "Refund rejected:";

    public static int VoidRejections(IEnumerable<OrderStatusHistory>? history) =>
        Count(history, "Void Requested", VoidRejectedRemark);

    public static int RefundRejections(IEnumerable<OrderStatusHistory>? history) =>
        Count(history, "Refund Requested", RefundRejectedRemark);

    public static bool Exhausted(int rejections) => rejections >= MaxRequests;

    private static int Count(IEnumerable<OrderStatusHistory>? history, string requestedStatus, string remark) =>
        history?.Count(h =>
            string.Equals(h.OldStatus, requestedStatus, StringComparison.OrdinalIgnoreCase) &&
            h.Remarks is { } r && r.StartsWith(remark, StringComparison.OrdinalIgnoreCase)) ?? 0;
}

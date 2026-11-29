namespace Api.Contracts.Hrms;

/// <summary>GET /api-pos/integrations/hrms/cashier-sales response (sale definition net-sales-v1).</summary>
public sealed class CashierSalesResponseDto
{
    public string Definition { get; set; } = HrmsSaleDefinition.Version;
    public string TimeZone { get; set; } = "Asia/Manila";
    public string From { get; set; } = string.Empty;   // yyyy-MM-dd, Manila business day, inclusive
    public string To { get; set; } = string.Empty;     // yyyy-MM-dd, Manila business day, inclusive
    public DateTime GeneratedAt { get; set; }
    public List<CashierSalesRowDto> Rows { get; set; } = [];
}

/// <summary>One cashier at one branch on one Manila business day.</summary>
public sealed class CashierSalesRowDto
{
    public string BusinessDate { get; set; } = string.Empty; // yyyy-MM-dd
    public int StaffId { get; set; }                         // Orders.SubmittedBy (1000 and up)
    public string? PortalUserId { get; set; }                // Enterprise Portal user id, for mapping to an HRMS employee
    public int BranchId { get; set; }
    public string BranchName { get; set; } = string.Empty;
    public string BranchType { get; set; } = string.Empty;   // Store or Bazaar
    public int Orders { get; set; }
    public decimal GrossSales { get; set; }
    public decimal RefundAmount { get; set; }
    public decimal NetSales { get; set; }
}

public static class HrmsSaleDefinition
{
    public const string Version = "net-sales-v1";
}

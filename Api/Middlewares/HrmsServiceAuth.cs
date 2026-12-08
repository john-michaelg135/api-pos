using System.Security.Cryptography;
using System.Text;

namespace Api.Middlewares;

/// <summary>
/// Service-to-service sign-in for HRMS. HRMS is a server, so it sends
/// <c>Authorization: Bearer &lt;HRMS_SERVICE_KEY&gt;</c>. Unlike SCMS's routes, the HRMS routes
/// accept <b>only</b> this key: a staff session is refused there, so only HRMS can read them.
/// With no key configured the routes answer 401 to everyone.
/// </summary>
public static class HrmsServiceAuth
{
    public const string KeySetting = "HRMS_SERVICE_KEY";
    public const string ServiceRole = "HRMS Service";
    public const string CashierSalesPath = "/api-pos/integrations/hrms/cashier-sales";
    public const string BranchesPath = "/api-pos/integrations/hrms/branches";

    // A short shared secret is guessable; refuse to use one.
    private const int MinimumKeyLength = 32;

    /// <summary>Every route under the HRMS prefix belongs to HRMS, whatever the method.</summary>
    public static bool IsServiceRoute(PathString path) =>
        path.StartsWithSegments("/api-pos/integrations/hrms", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the request carries the configured HRMS key; signs the request in as HRMS.</summary>
    public static bool TryAuthenticate(HttpContext context, IConfiguration configuration, ILogger logger)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;

        var sent = header["Bearer ".Length..].Trim();
        var expected = configuration[KeySetting];
        if (string.IsNullOrWhiteSpace(expected) || expected.Length < MinimumKeyLength)
        {
            logger.LogWarning("HRMS called {Path} with a service key, but {Setting} is not set (or is shorter than {Min} characters).",
                context.Request.Path, KeySetting, MinimumKeyLength);
            return false;
        }

        // Constant-time comparison so the key can't be worked out from response timing.
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(expected)))
        {
            logger.LogWarning("Rejected an HRMS service call to {Path}: wrong service key.", context.Request.Path);
            return false;
        }

        context.Items["CurrentUser"] = new CurrentUserContext
        {
            Username = "hrms-service",
            DisplayName = "Human Resources Management System",
            Role = ServiceRole,
            IsSuperUser = true,
            Apps = ["HRMS"],
        };
        return true;
    }
}

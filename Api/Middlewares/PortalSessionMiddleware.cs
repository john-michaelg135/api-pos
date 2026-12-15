using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

namespace Api.Middlewares;

public sealed class PortalSessionMiddleware
{
    private const string SessionCookie = "pos_session";
    private const string LocationsPath = "/api-pos/locations";
    private const string DashboardPath = "/api-pos/dashboard";
    // Staff bell: validated against every bell Module, so each viewer sees the alerts of the Modules they hold.
    private const string NotificationsPath = "/api-pos/notifications";
    // Starting Cash belongs to no Module (the Role decides). The cash gate sits on the Sales Processing
    // page, so a session holding Sales Processing or Order Management proves who the cashier is.
    private const string StartingCashPath = "/api-pos/starting-cash";
    // Probe (issue #39) belongs to no Module: the Role decides. Any POS Module the Portal confirms proves who
    // the person is. The morning run is called by a scheduler with its own secret, outside the session.
    private const string ProbePath = "/api-pos/probe";
    private const string ProbeRunPath = "/api-pos/probe/insights/run";
    private const string ProbeModelCheckPath = "/api-pos/probe/model-check";
    private static readonly HashSet<string> ProbeRoles = new(StringComparer.Ordinal)
    {
        "Manager",
        "POS Manager",
        "General Manager",
        "Admin",
        "Super Admin",
        "CEO",
    };
    // Manage → Settings (web-pos#164) belongs to no Module either: the General Manager, and Managers the General
    // Manager granted, by Role. ManageSettingsController checks each subtab against the caller's grant.
    private const string ManagePath = "/api-pos/manage";
    // Admin opens it like the General Manager; the CEO (the Owner) doesn't.
    private static readonly HashSet<string> ManageRoles = new(StringComparer.Ordinal)
    {
        "Manager",
        "POS Manager",
        "General Manager",
        "Admin",
        "Super Admin",
    };
    private const string DashboardModule = "Dashboard";
    private const string LocationManagementModule = "Location Management";
    private const string SalesProcessingModule = "Sales Processing";
    private const string OrderManagementModule = "Order Management";
    private const string ProductManagementModule = "Product Management";
    private const string StockManagementModule = "Stock Management";
    private const string SalesReportsModule = "Sales Reports";
    private static readonly string[] PosModules =
    [
        SalesProcessingModule,
        OrderManagementModule,
        ProductManagementModule,
        StockManagementModule,
        SalesReportsModule,
    ];
    // The Enterprise Portal renamed "Super Admin" to "Admin"; the old name is kept for older sessions.
    private static readonly HashSet<string> AdministratorRoles = new(StringComparer.Ordinal)
    {
        "Admin",
        "Super Admin",
        "CEO",
    };
    private const string GeneralManagerRole = "General Manager";
    // The General Manager sees every location like the owner, but only in the Modules the Portal granted
    // and never the Dashboard.
    private static readonly HashSet<string> AllLocationRoles = new(StringComparer.Ordinal)
    {
        "Admin",
        "Super Admin",
        "CEO",
        GeneralManagerRole,
    };

    /// <summary>How long a Portal grant is reused (issue #68). Same as web-pos page loads; capped so a revoked grant can't linger.</summary>
    public const string CacheSecondsSetting = "PORTAL_VALIDATION_CACHE_SECONDS";
    private const int DefaultCacheSeconds = 30;
    private const int MaxCacheSeconds = 60;
    /// <summary>
    /// How long a Portal refusal is reused (issue #70). Every refusal is written to the Portal's System Logs, so
    /// it is kept far longer than a grant; a longer "no" can only keep access closed longer. Same as web-pos.
    /// </summary>
    public const string DenialCacheSecondsSetting = "PORTAL_DENIAL_CACHE_SECONDS";
    private const int DefaultDenialCacheSeconds = 600;
    private const int MaxDenialCacheSeconds = 900;

    private readonly RequestDelegate _next;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PortalSessionMiddleware> _logger;
    private readonly PortalAnswerCache<PortalAnswer> _answers;

    public PortalSessionMiddleware(
        RequestDelegate next,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<PortalSessionMiddleware> logger,
        TimeProvider? clock = null)
    {
        _next = next;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
        _answers = new PortalAnswerCache<PortalAnswer>(
            TimeSpan.FromSeconds(CacheSeconds(configuration)),
            TimeSpan.FromSeconds(DenialCacheSeconds(configuration)),
            clock);
    }

    public static int CacheSeconds(IConfiguration configuration) =>
        int.TryParse(configuration[CacheSecondsSetting], out var seconds)
            ? Math.Clamp(seconds, 0, MaxCacheSeconds)
            : DefaultCacheSeconds;

    public static int DenialCacheSeconds(IConfiguration configuration) =>
        int.TryParse(configuration[DenialCacheSecondsSetting], out var seconds)
            ? Math.Clamp(seconds, 0, MaxDenialCacheSeconds)
            : DefaultDenialCacheSeconds;

    public async Task InvokeAsync(HttpContext context)
    {
        // HRMS routes take only the HRMS service key: no staff session, no other system's key.
        if (HrmsServiceAuth.IsServiceRoute(context.Request.Path) && !HttpMethods.IsOptions(context.Request.Method))
        {
            if (HrmsServiceAuth.TryAuthenticate(context, _configuration, _logger))
                await _next(context);
            else
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "A valid HRMS service key is required.");
            return;
        }

        var requiredModule = GetRequiredModule(context.Request.Path, context.Request.Method);
        if (requiredModule is null)
        {
            await _next(context);
            return;
        }

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            await _next(context);
            return;
        }

        // SCMS (a server, not a staff member) signs in with its service key on its own routes.
        switch (ScmsServiceAuth.TryAuthenticate(context, _configuration, _logger))
        {
            case ScmsServiceAuth.Outcome.Authenticated:
                await _next(context);
                return;
            case ScmsServiceAuth.Outcome.Rejected:
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Invalid SCMS service key.");
                return;
        }

        if (!context.Request.Cookies.TryGetValue(SessionCookie, out var handle) ||
            string.IsNullOrWhiteSpace(handle))
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "A valid POS session is required.");
            return;
        }

        var portalUrl = _configuration["PORTAL_URL"]?.TrimEnd('/');
        var systemName = _configuration["PORTAL_SYSTEM_NAME"] ?? "POS";
        var secret = _configuration["PORTAL_SYSTEM_SECRET"];
        if (string.IsNullOrWhiteSpace(portalUrl) || string.IsNullOrWhiteSpace(secret))
        {
            _logger.LogError("Enterprise Portal authentication is not configured for api-pos.");
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Enterprise Portal authentication is not configured.");
            return;
        }

        // The location list feeds every page's location selector, so any POS Module may read it.
        var isMineRequest = IsMineRequest(context.Request.Path) || IsLocationListRequest(context.Request);
        // Super Admin and CEO open the Dashboard whatever the Portal granted, so any POS Module proves who they are.
        var isDashboardRequest = context.Request.Path.StartsWithSegments(DashboardPath, StringComparison.OrdinalIgnoreCase);
        var isLocationManagementRequest =
            context.Request.Path.StartsWithSegments(LocationsPath, StringComparison.OrdinalIgnoreCase) &&
            !isMineRequest;
        var isNotificationsRequest = context.Request.Path.StartsWithSegments(NotificationsPath, StringComparison.OrdinalIgnoreCase);
        var isStartingCashRequest = context.Request.Path.StartsWithSegments(StartingCashPath, StringComparison.OrdinalIgnoreCase);
        var isProbeRequest = context.Request.Path.StartsWithSegments(ProbePath, StringComparison.OrdinalIgnoreCase);
        var isManageRequest = context.Request.Path.StartsWithSegments(ManagePath, StringComparison.OrdinalIgnoreCase);
        // Modules tried in turn; a Module the Portal refuses is skipped and the next one tried.
        var anyOfModules = isMineRequest || isDashboardRequest || isNotificationsRequest || isStartingCashRequest || isProbeRequest || isManageRequest;
        string[] modulesToValidate = isMineRequest
            ? [.. PosModules, LocationManagementModule]
            : isDashboardRequest
            ? [DashboardModule, .. PosModules]
            : isNotificationsRequest
            ? [OrderManagementModule, StockManagementModule]
            : isStartingCashRequest
            ? [SalesProcessingModule, OrderManagementModule]
            // An Admin may hold only the Dashboard, so Manage asks it too. Once the Role is remembered, Modules it can
            // never use (the Dashboard for a General Manager or Manager) are dropped before asking; see below.
            : isProbeRequest || isManageRequest
            ? [.. PosModules, LocationManagementModule, DashboardModule]
            : [requiredModule];

        // Issue #70: every Portal refusal is logged as "Denied a System request", so only ask what could be
        // granted. A Module still remembered as refused is dropped (it would have been skipped anyway), and once
        // this session's Role is known (from a grant in the last 30 s) so are the Modules that Role can never
        // use (they would have been rejected after the answer). The Module chosen is the same; the batch is smaller.
        // A route for one Module is someone opening that Module (it is in their sidebar), so a refusal is trusted
        // only for the grant window there: a Module granted a moment ago works as soon as web-pos shows it after a
        // refresh. "Any of" routes (location selector, bell, Dashboard, Probe, Starting Cash) keep the long window.
        TimeSpan? trustDenialFor = anyOfModules ? null : _answers.Window;
        var knownRole = _answers.RememberedRole(handle);
        var roleExcludedAll = knownRole is not null && modulesToValidate.All(m => !RoleMayUseModule(knownRole, m));
        modulesToValidate =
        [
            .. modulesToValidate.Where(module =>
                (knownRole is null || RoleMayUseModule(knownRole, module)) &&
                !_answers.IsRememberedDenial(handle, module, trustDenialFor)),
        ];
        PortalValidationResponse? validation = null;
        var validatedModule = string.Empty;
        var grantedModules = new List<string>();

        // Every Module is asked at once (or answered from the short-lived cache), then the answers are read in
        // the listed order exactly as the old one-by-one loop did, so the Module and Role chosen are the same.
        var portalStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        (PortalAnswer Answer, bool FromCache)[] answers;
        try
        {
            var client = _httpClientFactory.CreateClient("EnterprisePortal");
            answers = await Task.WhenAll(modulesToValidate.Select(module => _answers.GetAsync(
                handle,
                module,
                () => AskPortalAsync(client, portalUrl, systemName, secret, handle, module),
                answer => answer.Decision switch
                {
                    PortalDecision.Allowed => PortalAnswerKind.Grant,
                    PortalDecision.Denied => PortalAnswerKind.Denial,
                    _ => PortalAnswerKind.Forget,
                },
                context.RequestAborted,
                trustDenialFor)));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        RequestTimings.For(context)?.RecordPortal(
            System.Diagnostics.Stopwatch.GetElapsedTime(portalStarted),
            answers.All(a => a.FromCache));

        // A grant fresh from the Portal tells the Role for the next requests (kept for the grant window only).
        foreach (var (answer, fromCache) in answers)
        {
            if (!fromCache && answer.Decision == PortalDecision.Allowed && answer.Validation?.Staff?.Role is { } freshRole)
                _answers.RememberRole(handle, freshRole);
        }

        for (var i = 0; i < modulesToValidate.Length; i++)
        {
            var module = modulesToValidate[i];
            var answer = answers[i].Answer;

            switch (answer.Decision)
            {
                case PortalDecision.Denied when anyOfModules:
                    continue;
                case PortalDecision.Denied:
                    await WriteErrorAsync(context, StatusCodes.Status403Forbidden, $"You do not have access to {module}.");
                    return;
                case PortalDecision.InvalidHandle:
                    await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Your POS session is invalid or expired.");
                    return;
                case PortalDecision.Misconfigured:
                    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "POS integration authentication is misconfigured.");
                    return;
                case PortalDecision.Unavailable:
                    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Enterprise Portal validation is temporarily unavailable.");
                    return;
                case PortalDecision.Malformed:
                    await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Enterprise Portal returned an invalid validation response.");
                    return;
            }

            var moduleValidation = answer.Validation!;
            if (!isNotificationsRequest)
            {
                validation = moduleValidation;
                validatedModule = module;
                break;
            }

            // Bell: keep every Module the Portal confirms for this session (and this role may use).
            if (!RoleMayUseModule(moduleValidation.Staff!.Role!, module)) continue;
            grantedModules.Add(module);
            if (validation is null)
            {
                validation = moduleValidation;
                validatedModule = module;
            }
        }

        if (validation is null)
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status403Forbidden,
                anyOfModules
                    ? "You do not have access to a POS module."
                    : roleExcludedAll
                    ? "Your POS role does not allow access to this module."
                    : $"You do not have access to {requiredModule}.");
            return;
        }

        if (!IsValid(validation, systemName, validatedModule))
        {
            await WriteErrorAsync(context, StatusCodes.Status503ServiceUnavailable, "Enterprise Portal returned an invalid validation response.");
            return;
        }

        // IsValid guarantees a staff record with a username and role.
        var staff = validation.Staff!;
        var role = staff.Role!;

        if (isDashboardRequest && !AdministratorRoles.Contains(role))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Only Admins and CEOs may view the Dashboard.");
            return;
        }

        if (isLocationManagementRequest && !AllLocationRoles.Contains(role))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Only Admins, CEOs and General Managers can manage locations.");
            return;
        }

        if (isProbeRequest && !ProbeRoles.Contains(role))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Your Role cannot open Probe.");
            return;
        }

        if (isManageRequest && !ManageRoles.Contains(role))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Only the General Manager, Admins and the Managers they allow can open Settings.");
            return;
        }

        if (!isProbeRequest && !isManageRequest && !RoleMayUseModule(role, validatedModule))
        {
            await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Your POS role does not allow access to this module.");
            return;
        }

        context.Items["CurrentUser"] = new CurrentUserContext
        {
            PortalUserId = validation.UserId,
            PortalModules = isNotificationsRequest ? [.. grantedModules] : [validatedModule],
            Username = staff.Username!,
            Email = staff.Email,
            DisplayName = staff.Name,
            Role = role,
            IsSuperUser = AllLocationRoles.Contains(role),
            Apps = ["POS"],
        };

        await _next(context);
    }

    /// <summary>
    /// One Portal question: may this session use this Module right now? Never throws, and runs without the
    /// caller's cancellation because other requests may share it (the Portal client's own 5 s timeout bounds it).
    /// </summary>
    private async Task<PortalAnswer> AskPortalAsync(
        HttpClient client, string portalUrl, string systemName, string secret, string handle, string module)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{portalUrl}/api/integrations/validate")
            {
                Content = JsonContent.Create(new { handle, module }),
            };
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{systemName}:{secret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);

            using var response = await client.SendAsync(request, CancellationToken.None);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                return PortalAnswer.Of(PortalDecision.Denied);

            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                var error = await response.Content.ReadFromJsonAsync<PortalError>();
                if (string.Equals(error?.Code, "invalid_handle", StringComparison.Ordinal))
                    return PortalAnswer.Of(PortalDecision.InvalidHandle);

                _logger.LogError("Enterprise Portal rejected the configured POS client credentials.");
                return PortalAnswer.Of(PortalDecision.Misconfigured);
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Enterprise Portal validation returned HTTP {StatusCode}.", (int)response.StatusCode);
                return PortalAnswer.Of(PortalDecision.Unavailable);
            }

            var validation = await response.Content.ReadFromJsonAsync<PortalValidationResponse>();
            return IsValid(validation, systemName, module)
                ? new PortalAnswer(PortalDecision.Allowed, validation)
                : PortalAnswer.Of(PortalDecision.Malformed);
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Enterprise Portal validation failed with {ExceptionType}.", exception.GetType().Name);
            return PortalAnswer.Of(PortalDecision.Unavailable);
        }
    }

    private enum PortalDecision { Allowed, Denied, InvalidHandle, Misconfigured, Unavailable, Malformed }

    private sealed record PortalAnswer(PortalDecision Decision, PortalValidationResponse? Validation)
    {
        public static PortalAnswer Of(PortalDecision decision) => new(decision, null);
    }

    private static bool IsValid(PortalValidationResponse? validation, string systemName, string module) =>
        validation is { Active: true } &&
        string.Equals(validation.System, systemName, StringComparison.Ordinal) &&
        string.Equals(validation.Module, module, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(validation.UserId) &&
        validation.Staff is not null &&
        !string.IsNullOrWhiteSpace(validation.Staff.Username) &&
        !string.IsNullOrWhiteSpace(validation.Staff.Role);

    private static bool IsMineRequest(PathString path) =>
        path.Value?.Equals($"{LocationsPath}/mine", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsLocationListRequest(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) &&
        request.Path.Equals(LocationsPath, StringComparison.OrdinalIgnoreCase);

    private static string? GetRequiredModule(PathString path, string method)
    {
        if (path.StartsWithSegments(LocationsPath, StringComparison.OrdinalIgnoreCase))
        {
            if (IsMineRequest(path)) return LocationManagementModule;
            if (HttpMethods.IsGet(method) &&
                path.Equals(LocationsPath, StringComparison.OrdinalIgnoreCase))
            {
                return SalesProcessingModule;
            }

            return LocationManagementModule;
        }

        if (path.StartsWithSegments(DashboardPath, StringComparison.OrdinalIgnoreCase))
            return DashboardModule;
        if (path.Equals(ProbeRunPath, StringComparison.OrdinalIgnoreCase) || path.Equals(ProbeModelCheckPath, StringComparison.OrdinalIgnoreCase))
            return null; // the scheduler's own secret; see ProbeRunController and ProbeModelCheckController
        if (path.StartsWithSegments(ProbePath, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments(ManagePath, StringComparison.OrdinalIgnoreCase))
            return SalesReportsModule; // validated against any POS Module; see InvokeAsync
        if (path.StartsWithSegments(NotificationsPath, StringComparison.OrdinalIgnoreCase))
            return OrderManagementModule; // validated against both bell Modules; see InvokeAsync
        if (path.StartsWithSegments("/api-pos/order-entry/orders/ecommerce", StringComparison.OrdinalIgnoreCase))
            return null;
        if (path.StartsWithSegments("/api-pos/order-entry", StringComparison.OrdinalIgnoreCase))
            return SalesProcessingModule;
        if (path.StartsWithSegments("/api-pos/order-management", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api-pos/refunds", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments(StartingCashPath, StringComparison.OrdinalIgnoreCase) || // also Sales Processing; see InvokeAsync
            path.StartsWithSegments("/api-pos/user-pin", StringComparison.OrdinalIgnoreCase))
            return OrderManagementModule;
        // Pricing Configuration (the Senior/PWD discount rule) lives on the Product Management page.
        if (path.StartsWithSegments("/api-pos/product-catalog", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api-pos/pricing", StringComparison.OrdinalIgnoreCase))
            return ProductManagementModule;
        if (path.StartsWithSegments("/api-pos/analytics", StringComparison.OrdinalIgnoreCase))
            return SalesReportsModule;
        if (path.StartsWithSegments("/api-pos/inventory", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api-pos/transfers", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api-pos/stock-requests", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/api-pos/branches", StringComparison.OrdinalIgnoreCase))
            return StockManagementModule;

        return null;
    }

    private static bool RoleMayUseModule(string role, string module)
    {
        if (AdministratorRoles.Contains(role)) return true;

        return role switch
        {
            "Cashier" => module is SalesProcessingModule or OrderManagementModule,
            "POS Manager" or "Manager" => module is SalesProcessingModule
                or OrderManagementModule
                or ProductManagementModule
                or StockManagementModule
                or SalesReportsModule,
            GeneralManagerRole => module is not DashboardModule,
            _ => false,
        };
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { message }, context.RequestAborted);
    }

    private sealed record PortalValidationResponse(
        [property: JsonPropertyName("active")] bool Active,
        [property: JsonPropertyName("user_id")] string? UserId,
        [property: JsonPropertyName("system")] string? System,
        [property: JsonPropertyName("module")] string? Module,
        [property: JsonPropertyName("staff")] PortalStaff? Staff);

    private sealed record PortalStaff(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("username")] string? Username,
        [property: JsonPropertyName("email")] string? Email,
        [property: JsonPropertyName("role")] string? Role);

    private sealed record PortalError(
        [property: JsonPropertyName("error")] string? Code);
}

using Microsoft.EntityFrameworkCore;
using Infrastructures.Persistence;
using Infrastructures.Externals;
using Applications.Interfaces;
using Applications.Services;
using Api.Middlewares;


DotNetEnv.Env.Load();

// ── Load .env file (if present) so `dotnet run` works without scripts ──
var envPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".env");
if (File.Exists(envPath))
{
    foreach (var line in File.ReadAllLines(envPath))
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;
        var idx = trimmed.IndexOf('=');
        if (idx <= 0) continue;
        var key   = trimmed[..idx].Trim();
        var value = trimmed[(idx + 1)..].Split('#')[0].Trim(); // strip inline comments
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
            Environment.SetEnvironmentVariable(key, value);
    }
}


var builder = WebApplication.CreateBuilder(args);

// Share the local demo settings with the sibling Next.js checkout.
string[] sharedWebKeys = [Applications.Services.InstitutionalMinimumWeight.EnvironmentKey, Applications.Services.LowStockThreshold.EnvironmentKey];
var missingWebKeys = sharedWebKeys.Where(key => Environment.GetEnvironmentVariable(key) is null).ToArray();
if (builder.Environment.IsDevelopment() && missingWebKeys.Length > 0)
{
    var webEnv = Path.Combine(builder.Environment.ContentRootPath, "..", "web-pos", ".env.local");
    if (File.Exists(webEnv))
    {
        var settings = DotNetEnv.Env.NoEnvVars().Load(webEnv).ToList();
        foreach (var key in missingWebKeys)
            Environment.SetEnvironmentVariable(key, settings.LastOrDefault(pair => pair.Key == key).Value);
    }
}

// ── Kestrel limits ──
// The web-pos frontend proxies /api-pos/* through Next.js, which forwards the
// browser's NextAuth session cookie. For cashier accounts that cookie is large
// (multi-chunk, ~55 KB) and exceeds Kestrel's default request header limit,
// causing HTTP 431 (Request Header Fields Too Large). api-pos does not use that
// cookie (it authenticates via Bearer tokens), but we raise the limit so the
// oversized header is tolerated rather than rejected.
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestHeadersTotalSize = 128 * 1024; // 128 KB (default 32 KB)
});

// ── Controllers & OpenAPI ──
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSignalR(); // US-POS-025

// ── Dependency Injection — POS Services ──

// Sprint 1
builder.Services.AddScoped<IProductCatalogService, ProductCatalogService>();
builder.Services.AddScoped<IOrderEntryService, OrderEntryService>();
builder.Services.AddScoped<Applications.SeniorPwd.SeniorPwdDiscountService>(); // Senior/PWD rule and pricing (issue #17)
builder.Services.AddScoped<Applications.Manage.ManageSettingsService>(sp => new( // Manage → Settings (web-pos#164)
    sp.GetRequiredService<Infrastructures.Persistence.PosDbContext>(),
    sp.GetRequiredService<IHttpContextAccessor>(),
    sp.GetRequiredService<Applications.Interfaces.IAuditLogService>(),
    sp.GetRequiredService<Applications.Interfaces.IPortalUserDirectory>(),
    cache: sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()));
builder.Services.AddHostedService<Applications.Manage.PosSettingsRefresher>(); // saved minimum weight and low-stock level
builder.Services.AddScoped<ILocationService, LocationService>();
builder.Services.AddScoped<IPortalUserDirectory, PortalUserDirectory>();
builder.Services.AddHttpClient("EnterprisePortal", client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});
// Manager PIN reveal: confirms the Portal account password with Neon Auth (ticket #15).
// Cookies are handled by hand so the short-lived check session is never kept in a shared jar.
builder.Services.AddScoped<IAccountPasswordVerifier, NeonAuthPasswordVerifier>();
builder.Services.AddHttpClient(NeonAuthPasswordVerifier.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(8);
})
.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    UseCookies = false,
    AllowAutoRedirect = false,
});

// Sprint 2
builder.Services.AddScoped<IPosStaffIdentity, PosStaffIdentity>();
builder.Services.AddScoped<IOrderManagementService, OrderManagementService>();
// Provisional Transaction Summaries (issue #98), not BIR invoices. Business details come from TXN_SUMMARY_*
// variables; see TRANSACTION-SUMMARY.md. The NON-VAT status stays off until TXN_SUMMARY_NON_VAT_VERIFIED=true.
builder.Services.AddSingleton(Applications.TransactionSummaries.TransactionSummaryOptions.FromEnvironment(Environment.GetEnvironmentVariable));
builder.Services.AddScoped<Applications.TransactionSummaries.ITransactionSummaryService>(sp => new Applications.TransactionSummaries.TransactionSummaryService(
    sp.GetRequiredService<Infrastructures.Persistence.PosDbContext>(),
    sp.GetRequiredService<IHttpContextAccessor>(),
    sp.GetRequiredService<Applications.TransactionSummaries.TransactionSummaryOptions>(),
    sp.GetRequiredService<IAuditLogService>(),
    sp.GetRequiredService<ILogger<Applications.TransactionSummaries.TransactionSummaryService>>()));
builder.Services.AddScoped<IInventoryService, InventoryService>();
// Reports:RetailOverviewEnabled (default off): the Retail Overview is slow to build, so it is turned off for now.
builder.Services.AddSingleton(Applications.Services.ReportSettings.From(builder.Configuration));
builder.Services.AddScoped<IAnalyticsService, AnalyticsService>();
builder.Services.AddScoped<IDashboardService, DashboardService>(); // Owner dashboard
builder.Services.AddMemoryCache(); // Short-lived owner dashboard cache

// Gzip/Brotli for JSON responses. "Fastest" keeps the CPU cost low; JSON still shrinks a lot.
// Compression applies to plain-HTTP traffic (the default), i.e. behind a TLS-terminating host proxy.
builder.Services.AddResponseCompression(options =>
{
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(
    options => options.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(
    options => options.Level = System.IO.Compression.CompressionLevel.Fastest);

// Sprint 3
builder.Services.AddScoped<IRefundService, RefundService>();
builder.Services.AddScoped<IStockAdjustmentService, StockAdjustmentService>();
builder.Services.AddScoped<IScmsIntegrationService, ScmsIntegrationService>();
builder.Services.AddScoped<IReconciliationService, ReconciliationService>(); // POS↔SCM reconciliation
builder.Services.AddHostedService<ReconciliationSweepBackgroundService>(); // auto-retry failed SCM status callbacks
builder.Services.AddScoped<IShiftAutoCloseService, ShiftAutoCloseService>();
builder.Services.AddScoped<LocationSyncService>(); // pushes POS branches to SCMS and store/bazaar changes to HRMS
builder.Services.AddScoped<HrmsBranchListService>(); // the store/bazaar list HRMS reads and is sent (HRMS-BRANCH-SYNC.md)
builder.Services.AddScoped<HrmsCashierSalesService>(); // cashier sales for HRMS (HRMS_SERVICE_KEY)
builder.Services.AddScoped<TransferReceivingService>(); // Receive Stock for SCMS deliveries
builder.Services.AddScoped<StockRequestService>(); // branch stock requests to IMS (STOCK-REQUEST-INTEGRATION.md)
builder.Services.AddHostedService<StockRequestSenderBackgroundService>(); // re-send requests IMS hasn't acknowledged
builder.Services.AddHostedService<ShiftAutoCloseBackgroundService>(); // auto-close shifts nobody ended by end of day
builder.Services.AddScoped<ICrmsQueryService, CrmsQueryService>();

builder.Services.AddScoped<IXenditService, XenditService>();

builder.Services.AddScoped<IRefundNotificationService, RefundNotificationService>(); // US-POS-025
// US-POS-027: POS audit events go through the shared API gateway (see "Shared audit" below).
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
builder.Services.AddSingleton<IAuditWriter, AuditLogClient>();

// E-Commerce Module 4
builder.Services.AddScoped<ICustomerPortalService, CustomerPortalService>();


// ── HTTP Clients ──

// Auth service client (US-POS-023)
var authServiceUrl = Environment.GetEnvironmentVariable("AUTH_SERVICE_URL");
if (string.IsNullOrWhiteSpace(authServiceUrl))
    authServiceUrl = "http://api-auth:5000";
builder.Services.AddHttpClient("AuthService", client =>
{
    client.BaseAddress = new Uri(authServiceUrl);
    client.Timeout     = TimeSpan.FromSeconds(5);
});

// SCMS integration client (US-POS-028)
// Use a valid placeholder when SCMS_API_BASE_URL is unset OR empty — an empty
// value would make `new Uri("")` throw during DI, which crashes EVERY request
// that constructs a controller injecting ScmsApiClient (not just SCM calls).
var scmsApiUrl = Environment.GetEnvironmentVariable("SCMS_API_BASE_URL");
if (string.IsNullOrWhiteSpace(scmsApiUrl))
    scmsApiUrl = "http://api-scm:5000";
builder.Services.AddTransient<ScmsRequestHeadersHandler>();
builder.Services.AddHttpClient<ScmsApiClient>(client =>
{
    client.BaseAddress = new Uri(scmsApiUrl);
    client.Timeout     = TimeSpan.FromSeconds(30);
})
// Service key (SCMS_API_KEY), X-Correlation-ID and X-Source-System on every call to SCMS.
.AddHttpMessageHandler<ScmsRequestHeadersHandler>();

// HRMS branch-change client (HRMS-BRANCH-SYNC.md). Reads HRMS_API_BASE_URL and HRMS_API_KEY itself;
// with either unset nothing is sent. HRMS is on Vercel and answers fast, so a short timeout.
builder.Services.AddHttpClient<HrmsApiClient>(client => client.Timeout = TimeSpan.FromSeconds(20));

// Xendit client (US-POS-Xendit)
builder.Services.AddHttpClient("XenditClient", client =>
{
    client.BaseAddress = new Uri("https://api.xendit.co/");
    client.Timeout     = TimeSpan.FromSeconds(15);
    var secretKey = Environment.GetEnvironmentVariable("XENDIT_SECRET_KEY") ?? string.Empty;
    var base64Key = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{secretKey}:"));
    client.DefaultRequestHeaders.Authorization =
        new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", base64Key);
});

// Shared audit (US-POS-027): POST {POS_GATEWAY_URL}/audit/events with the "pos" Caller key.
// AUDIT_SERVICE_ENABLED=false (the default) means zero outbound calls. Enabled with incomplete
// settings logs a warning below and stays off, so POS keeps serving requests.
var auditOptions = Applications.Audit.AuditDeliveryOptions.FromEnvironment(Environment.GetEnvironmentVariable);
builder.Services.AddSingleton(auditOptions);
builder.Services.AddHttpClient(AuditLogClient.HttpClientName, client =>
{
    client.Timeout = auditOptions.Timeout;
});

// Proof photos (delivery and refund) in the shared file-storage service, through the same gateway
// "pos" Caller. POS_UPLOAD_SIGNING_SECRET signs upload references. Incomplete settings turn new
// uploads off (503); saved legacy photos stay readable.
var proofStorageOptions = Applications.ProofFiles.ProofStorageOptions.FromEnvironment(Environment.GetEnvironmentVariable);
builder.Services.AddSingleton(proofStorageOptions);
builder.Services.AddHttpClient(FileStorageClient.GatewayClientName, client =>
{
    // Per-call deadlines come from ProofStorageOptions; this is only an outer bound.
    client.Timeout = proofStorageOptions.Timeout + TimeSpan.FromSeconds(5);
});
builder.Services.AddHttpClient(FileStorageClient.SignedReadClientName, client =>
{
    client.Timeout = proofStorageOptions.ReadTimeout + TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<Applications.ProofFiles.IFileStorage, FileStorageClient>();
builder.Services.AddScoped<Applications.ProofFiles.IProofUploadService, Applications.ProofFiles.ProofUploadService>();
builder.Services.AddScoped<Applications.ProofFiles.IProofFileFinalizer, Applications.ProofFiles.ProofFileFinalizer>();
builder.Services.AddScoped<Applications.GcashPayments.IGcashEvidenceService, Applications.GcashPayments.GcashEvidenceService>();
builder.Services.AddHostedService<Applications.ProofFiles.ProofFileFinalizerBackgroundService>();

// Staff bell (refund/void requests and decisions, SCMS deliveries, low stock). Alerts are always
// recorded and served to the POS bell; Portal copies and the live refresh notice go out through the
// gateway's "pos" Caller only while STAFF_ALERTS_ENABLED=true (set false to pause; pending copies wait).
var staffAlertOptions = Applications.StaffAlerts.StaffAlertOptions.FromEnvironment(Environment.GetEnvironmentVariable);
builder.Services.AddSingleton(staffAlertOptions);
builder.Services.AddHttpClient(StaffAlertGatewayClient.HttpClientName, client =>
{
    // Per-call deadlines come from StaffAlertOptions; this is only an outer bound.
    client.Timeout = staffAlertOptions.Timeout + TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<Applications.StaffAlerts.IStaffAlertGateway, StaffAlertGatewayClient>();
builder.Services.AddScoped<Applications.StaffAlerts.StaffAlertFeed>();
builder.Services.AddScoped<Applications.StaffAlerts.StaffAlertDispatcher>();
builder.Services.AddHostedService<Applications.StaffAlerts.StaffAlertDispatcherBackgroundService>();

// Signed Sales Report emailed to the owner (issue #30): SALES_REPORT_OWNER_EMAIL receives it, sent by
// the Google Apps Script web app at SALES_REPORT_MAILER_URL (deploy/sales-report-mailer.gs) with the
// shared SALES_REPORT_MAILER_SECRET. Unset = Submit shows what's missing; print and Excel keep working.
var salesReportSubmissionOptions = Applications.SalesReportSubmissions.SalesReportSubmissionOptions.FromEnvironment(Environment.GetEnvironmentVariable);
builder.Services.AddSingleton(salesReportSubmissionOptions);
builder.Services.AddHttpClient(Applications.SalesReportSubmissions.AppsScriptMailer.HttpClientName, client =>
{
    // The per-call deadline comes from SalesReportSubmissionOptions; this is only an outer bound.
    client.Timeout = salesReportSubmissionOptions.Timeout + TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<Applications.SalesReportSubmissions.IReportMailer, Applications.SalesReportSubmissions.AppsScriptMailer>();
builder.Services.AddScoped<Applications.SalesReportSubmissions.SalesReportSubmissionService>();
// The all-locations Sales Summary, auto-submitted daily at 10 PM Manila (issue #64). Runs once the email
// setup above is complete, unless SALES_REPORT_SCHEDULE_ENABLED=false; the GitHub workflow
// sales-summary-schedule.yml wakes a sleeping instance with SALES_REPORT_CRON_SECRET.
builder.Services.AddScoped<Applications.SalesReportSubmissions.IScheduledSalesSummaryReader, Applications.SalesReportSubmissions.AllLocationsSalesSummaryReader>();
builder.Services.AddScoped<Applications.SalesReportSubmissions.ScheduledSalesSummaryService>(sp => new(
    sp.GetRequiredService<Infrastructures.Persistence.PosDbContext>(),
    sp.GetRequiredService<Applications.SalesReportSubmissions.IScheduledSalesSummaryReader>(),
    sp.GetRequiredService<Applications.SalesReportSubmissions.IReportMailer>(),
    sp.GetRequiredService<Applications.SalesReportSubmissions.SalesReportSubmissionOptions>(),
    sp.GetRequiredService<ILogger<Applications.SalesReportSubmissions.ScheduledSalesSummaryService>>()));
builder.Services.AddHostedService<Applications.SalesReportSubmissions.ScheduledSalesSummaryBackgroundService>();

// Lalamove courier tracking for institutional shipments (issue #31). Off unless
// LALAMOVE_INTEGRATION=true: then linked bookings are looked up, signed webhooks are applied and a
// bounded reconciler catches missed updates. Off = no provider calls; staff use the tracking link.
var lalamoveOptions = Applications.CourierTracking.LalamoveOptions.FromEnvironment(Environment.GetEnvironmentVariable);
builder.Services.AddSingleton(lalamoveOptions);
builder.Services.AddHttpClient(LalamoveClient.HttpClientName, client =>
{
    // The per-call deadline comes from LalamoveOptions; this is only an outer bound.
    client.Timeout = lalamoveOptions.Timeout + TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<Applications.CourierTracking.ILalamoveClient, LalamoveClient>();
builder.Services.AddScoped<Applications.CourierTracking.CourierTrackingService>();
builder.Services.AddHostedService<Applications.CourierTracking.CourierReconciliationBackgroundService>();

// Probe (issue #39): AI insights, and anomaly alerts (issue #49). PROBE_CRON_SECRET guards the morning run; GROQ_* and
// GEMINI_* are optional, and without them Probe stores its cards with the rules' own next steps.
builder.Services.AddSingleton(Applications.Probe.ProbeOptions.From(builder.Configuration));
builder.Services.AddHttpClient(Applications.Probe.ProbeModelClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddScoped<Applications.Probe.IProbeLanguageModel, Applications.Probe.ProbeModelClient>();
builder.Services.AddScoped<Applications.Probe.ProbeFactsLoader>();
builder.Services.AddScoped<Applications.Probe.ProbeInsightService>();
// Anomaly alerts (issue #49): POS trains (ml/probe_anomaly), loads the newest artifact from PROBE_ANOMALY_MODEL_DIR
// (default probe-models/), scans every PROBE_ANOMALY_SCAN_MINUTES (default 10) and stores the alerts; the page only reads them.
builder.Services.AddSingleton(Applications.Probe.Anomaly.ProbeAnomalyOptions.From(builder.Configuration, builder.Environment.ContentRootPath));
builder.Services.AddSingleton<Applications.Probe.Anomaly.ProbeAnomalyModelStore>();
builder.Services.AddScoped<Applications.Probe.Anomaly.ProbeAnomalyScanner>();
builder.Services.AddScoped<Applications.Probe.Anomaly.ProbeAnomalyAlertService>();
builder.Services.AddHostedService<Applications.Probe.Anomaly.ProbeAnomalyScanBackgroundService>();
// Copilot (issue #46): the same GROQ_* / GEMINI_* keys, streamed through their OpenAI-compatible endpoints.
builder.Services.AddScoped<Applications.Probe.IProbeChatModel, Applications.Probe.ProbeChatModelClient>();
builder.Services.AddScoped<Applications.Probe.ProbeRestockForecast>();
builder.Services.AddScoped<Applications.Probe.ProbeAdvisorService>();

// ── Database ──
// Supports a single DATABASE_URL (Neon / Render managed Postgres, SSL enforced)
// or the split POSTGRES_* vars for local docker. See ConnectionStringFactory.
var connectionString = ConnectionStringFactory.Build();

// Server-Timing (issue #68): each EF Core command's duration is added to the request's "db" entry.
var serverTimingEnabled = ServerTimingMiddleware.Enabled(builder.Configuration);
builder.Services.AddSingleton<DbTimingInterceptor>();
builder.Services.AddDbContext<PosDbContext>((serviceProvider, options) =>
{
    options.UseNpgsql(connectionString);
    if (serverTimingEnabled) options.AddInterceptors(serviceProvider.GetRequiredService<DbTimingInterceptor>());
});

// ── Repeated-request protection (issue #66) ──
// Short-window throttles share one allowance across replicas in the API database (RATE_LIMIT_STORE=memory keeps
// them per process); if the database is unreachable each replica falls back to its own memory. Order and refund
// decisions are made exactly once by OrderDecisionRunner (row lock + Idempotency-Key record), with or without the
// middleware. PROBE generation shares PROBE_GENERATION_CAPACITY slots. See RateLimitOptions / ProbeCapacityOptions.
var requestDataSource = new Npgsql.NpgsqlDataSourceBuilder(connectionString).Build();
builder.Services.AddSingleton(requestDataSource);
var rateLimitOptions = RateLimitOptions.From(builder.Configuration);
builder.Services.AddSingleton(rateLimitOptions);
builder.Services.AddSingleton<InMemoryRateLimitStore>();
builder.Services.AddSingleton<IRateLimitStore>(sp => rateLimitOptions.Store == RateLimitOptions.Memory
    ? sp.GetRequiredService<InMemoryRateLimitStore>()
    : new ResilientRateLimitStore(
        new PostgresRateLimitStore(sp.GetRequiredService<Npgsql.NpgsqlDataSource>()),
        sp.GetRequiredService<InMemoryRateLimitStore>(),
        rateLimitOptions,
        sp.GetRequiredService<ILogger<ResilientRateLimitStore>>()));
builder.Services.AddScoped<Applications.RequestProtection.OrderDecisionRunner>();
builder.Services.AddSingleton(Applications.Probe.ProbeCapacityOptions.From(builder.Configuration));
builder.Services.AddSingleton<Applications.Probe.IProbeGenerationCapacity>(sp => new Applications.Probe.ProbeGenerationCapacity(
    sp.GetRequiredService<Npgsql.NpgsqlDataSource>(),
    sp.GetRequiredService<Applications.Probe.ProbeCapacityOptions>(),
    sp.GetRequiredService<ILogger<Applications.Probe.ProbeGenerationCapacity>>()));

// ── CORS for the web-pos frontend ──
// Production: restrict to the deployed web-pos origin (WEB_POS_URL). Multiple
// origins may be provided comma-separated. Local dev origins are always allowed.
var corsOrigins = new List<string>
{
    "http://localhost:3002",
    "https://localhost:3002",
};
var webPosUrl = Environment.GetEnvironmentVariable("WEB_POS_URL");
if (!string.IsNullOrWhiteSpace(webPosUrl))
{
    corsOrigins.AddRange(
        webPosUrl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Select(o => o.TrimEnd('/')));
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
        policy.WithOrigins(corsOrigins.Distinct().ToArray())
              .AllowAnyHeader()
              .AllowAnyMethod()
              // How the branch sync to SCMS/HRMS went after a branch save (LocationController).
              .WithExposedHeaders("X-Scms-Sync", "X-Hrms-Sync", "X-Hrms-Outcome")
              .AllowCredentials());
});

// ── Authentication (br-auth integration guide, Step 13) ──
// Validate the bearer access token locally against the Auth Service's published
// OIDC signing keys (via {JWT_AUTHORITY}/.well-known/openid-configuration).
// This replaces the per-request call to /api-auth/validate-token.
// Enforcement is gated by AUTH_MIDDLEWARE_ENABLED so local dev can bypass auth.
var authEnabled = string.Equals(
    Environment.GetEnvironmentVariable("AUTH_MIDDLEWARE_ENABLED"), "true",
    StringComparison.OrdinalIgnoreCase);

// JWT_AUTHORITY is the public HTTPS root of the Auth Service (guide naming).
// Fall back to AUTH_SERVICE_URL (existing var) then localhost for dev.
var jwtAuthority =
    Environment.GetEnvironmentVariable("JWT_AUTHORITY")
    ?? Environment.GetEnvironmentVariable("AUTH_SERVICE_URL")
    ?? "https://localhost:5001";

if (authEnabled)
{
    builder.Services
        .AddAuthentication(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.Authority = jwtAuthority;
            options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
            // The current Auth Service does not issue resource audiences, so
            // audience validation stays disabled (per the guide).
            options.TokenValidationParameters.ValidateAudience = false;
        });

    builder.Services.AddAuthorization();
}

var app = builder.Build();

if (auditOptions.Requested && !auditOptions.IsComplete)
{
    app.Logger.LogWarning(
        "{Enabled}=true but {Url} or {Key} is missing or invalid; POS audit delivery stays off.",
        Applications.Audit.AuditDeliveryOptions.EnabledVariable,
        Applications.Audit.AuditDeliveryOptions.GatewayUrlVariable,
        Applications.Audit.AuditDeliveryOptions.CallerKeyVariable);
}

if (!proofStorageOptions.UploadsEnabled)
{
    app.Logger.LogWarning(
        "{Url}, {Key} or {Secret} (at least {Bytes} bytes) is missing or invalid; new proof photo uploads are off.",
        Applications.ProofFiles.ProofStorageOptions.GatewayUrlVariable,
        Applications.ProofFiles.ProofStorageOptions.CallerKeyVariable,
        Applications.ProofFiles.ProofStorageOptions.SigningSecretVariable,
        Applications.ProofFiles.ProofStorageOptions.MinSigningSecretBytes);
}

if (staffAlertOptions.Requested && !staffAlertOptions.SendsEnabled)
{
    app.Logger.LogWarning(
        "{Enabled}=true but the gateway ({Url}, {Key}) or Portal directory (PORTAL_URL, PORTAL_SYSTEM_SECRET) is missing or invalid; " +
        "staff alerts stay in the POS bell only.",
        Applications.StaffAlerts.StaffAlertOptions.EnabledVariable,
        Applications.StaffAlerts.StaffAlertOptions.GatewayUrlVariable,
        Applications.StaffAlerts.StaffAlertOptions.CallerKeyVariable);
}

// ── Auto-run migrations & seed data ──
// Set RUN_DB_MIGRATIONS=true on first deploy (and whenever new migrations ship)
// so the managed database schema is created/updated at startup. Seeding only
// runs once the schema exists, so a fresh DB with migrations disabled won't crash.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PosDbContext>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
        .CreateLogger("Startup.Database");

    var runMigrations = string.Equals(
        Environment.GetEnvironmentVariable("RUN_DB_MIGRATIONS"), "true",
        StringComparison.OrdinalIgnoreCase);

    try
    {
        if (runMigrations)
        {
            startupLogger.LogInformation("RUN_DB_MIGRATIONS=true — applying EF Core migrations...");
            await db.Database.MigrateAsync();
        }

        // Only seed when the schema is present. On a fresh database with
        // migrations disabled, skip seeding rather than crash on missing tables.
        var pendingMigrations = await db.Database.GetPendingMigrationsAsync();
        var appliedMigrations = await db.Database.GetAppliedMigrationsAsync();
        if (appliedMigrations.Any() && !pendingMigrations.Any())
        {
            await DbSeeder.SeedAsync(db);
        }
        else if (!appliedMigrations.Any())
        {
            startupLogger.LogWarning(
                "Database has no applied migrations. Skipping seed. " +
                "Set RUN_DB_MIGRATIONS=true to create the schema on startup.");
        }
        else
        {
            startupLogger.LogWarning(
                "Database has pending migrations ({Count}). Skipping seed until migrated.",
                pendingMigrations.Count());
        }
    }
    catch (Exception ex)
    {
        startupLogger.LogError(ex, "Database startup (migrate/seed) failed.");
        throw; // fail fast — a broken DB connection should not serve traffic
    }
}

// ── HTTP Pipeline ──
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUi(options =>
    {
        options.DocumentPath = "/openapi/v1.json";
    });
}

// app.UseHttpsRedirection();

// Server-Timing header on every response: Portal check, database and total time (issue #68).
// SERVER_TIMING_ENABLED=false turns it off.
if (serverTimingEnabled) app.UseMiddleware<ServerTimingMiddleware>();

// Issue #94: POS reads are never kept by a browser, proxy or CDN (web-pos keeps its own short, in-memory copy).
app.UseMiddleware<PrivateNoStoreMiddleware>();

app.UseResponseCompression();

// ── Global error surfacing ──
// Production hides exception detail by default, which turns real DB/schema
// errors into opaque 500s. This handler logs the full exception and (when
// EXPOSE_ERRORS=true) returns the message + type in the JSON response so we can
// diagnose deployed failures. Set EXPOSE_ERRORS=false to hide detail again.
var exposeErrors = !string.Equals(
    Environment.GetEnvironmentVariable("EXPOSE_ERRORS"), "false",
    StringComparison.OrdinalIgnoreCase);
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        var logger = context.RequestServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("UnhandledException");
        logger.LogError(ex, "Unhandled exception for {Method} {Path}",
            context.Request.Method, context.Request.Path);

        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";
            var payload = exposeErrors
                ? new { message = ex.Message, type = ex.GetType().Name, inner = ex.InnerException?.Message }
                : new { message = "Internal server error.", type = (string?)null, inner = (string?)null };
            await context.Response.WriteAsJsonAsync(payload);
        }
    }
});

app.UseCors("AllowFrontend");

// Location endpoints use the Enterprise Portal's opaque session and live
// module validation; the legacy JWT bridge remains available for other APIs.
app.UseMiddleware<PortalSessionMiddleware>();

// US-POS-023: Authentication + RBAC (br-auth guide Step 13).
// JwtBearer validates the token signature against the Auth Service's OIDC keys.
// The bridge middleware then requires an authenticated user (public routes excepted)
// and projects the validated claims into CurrentUserContext so existing services
// (GetCurrentUser()) keep working unchanged. All gated by AUTH_MIDDLEWARE_ENABLED.
if (authEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseMiddleware<CurrentUserBridgeMiddleware>();
}

// Rate limiting — placed after auth so the authenticated user identity is available.
// Blocks duplicate submissions (double-clicked checkout, spammed refund/approve, etc.)
// on endpoints marked with [RateLimit]. Toggle with RATE_LIMIT_ENABLED=true/false.
app.UseMiddleware<RateLimitingMiddleware>();

// ── Health check ──
// Lightweight liveness endpoint for the platform health check (Render's
// healthCheckPath: /health). Bypasses auth via the public-route list.
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

app.MapControllers();
app.MapHub<Api.Hubs.RefundHub>("/hubs/refund");

app.Run();

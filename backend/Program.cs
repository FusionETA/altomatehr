using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Email;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using AltomateHR.Api.Common;
using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Accounts;
using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Modules.Approvals;
using AltomateHR.Api.Modules.Approvals.Cron;
using AltomateHR.Api.Modules.Attendance;
using AltomateHR.Api.Modules.Attendance.Cron;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Ai;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Claims;
using AltomateHR.Api.Modules.Dashboard;
using AltomateHR.Api.Modules.Leave;
using AltomateHR.Api.Modules.Leave.Cron;
using AltomateHR.Api.Modules.Notifications;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Holidays;
using AltomateHR.Api.Modules.Overtime;
using AltomateHR.Api.Modules.Onboarding;
using AltomateHR.Api.Modules.Partners;
using AltomateHR.Api.Modules.Provisioning;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Policies;
using AltomateHR.Api.Modules.Projects;
using AltomateHR.Api.Modules.Realtime;
using AltomateHR.Api.Modules.Shifts;
using AltomateHR.Api.Modules.Teams;
using AltomateHR.Api.Modules.Xero;
using AltomateHR.Api.Modules.Fah;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;

// QuestPDF requires the licence to be declared before the first render.
// Community is free for organisations under USD 1M annual revenue.
//
// Confirmed 2026-09-02: Community is fine for now. Revisit if revenue
// approaches that threshold, or before selling this as a hosted product —
// the licence is judged on the organisation's revenue, not the app's.
QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;

var builder = WebApplication.CreateBuilder(args);

// ---- Services: the DI container ----
builder.Services.AddControllers(o =>
    {
        o.Filters.Add<PartnerAccessFilter>();   // deny-by-default for partner tokens
        // A policy-limited admin reaches no employee outside their scope by id.
        o.Filters.Add<AltomateHR.Api.Modules.Organizations.EmployeeScopeRouteFilter>();
        // An Employee & admin can't change their own record from the admin portal.
        o.Filters.Add<AltomateHR.Api.Modules.Employees.OwnRecordRouteFilter>();
    })
    .AddJsonOptions(o =>
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
// Xero's OAuth tokens are encrypted with this key ring (XeroService), so the keys
// MUST outlive the container — the default location is container-local, and losing
// it orphans the stored tokens and forces a reconnect on every redeploy.
// storage/ is the mounted volume, same as uploaded receipts/photos.
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(
        Path.Combine(builder.Environment.ContentRootPath, "storage", "dp-keys")))
    .SetApplicationName("AltomateHR");
builder.Services.Configure<XeroOptions>(builder.Configuration.GetSection("Xero"));
builder.Services.Configure<PortalOptions>(builder.Configuration.GetSection(PortalOptions.SectionName));
builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection("Gemini"));
builder.Services.Configure<HolidayImportOptions>(
    builder.Configuration.GetSection(HolidayImportOptions.SectionName));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection("EngineMailer"));

// CORS — let the Vite frontend (:5173) read our responses from the browser.
builder.Services.AddCors(options =>
    options.AddPolicy("frontend", policy =>
        policy.WithOrigins(
                  "http://localhost:5173",
                  "http://127.0.0.1:5173")
              .AllowAnyHeader()
              .AllowAnyMethod()
              // A download's file name, and what a zip left out, are headers
              // the browser hides from a cross-origin page unless named here.
              .WithExposedHeaders("Content-Disposition", "X-Bundle-Skipped", "X-Bundle-File-Count")
              .AllowCredentials()));   // allow the browser to send/receive cookies cross-origin

// The public payroll calculator on altomate.io's payroll page: its own,
// narrower policy — the marketing site only, POST with a JSON body, no
// credentials. Origins live in config (PayrollCalculator:AllowedOrigins) so
// staging can be added without a code change.
builder.Services.AddCors(options =>
    options.AddPolicy(AltomateHR.Api.Modules.PayrollCalculator.PayrollCalculatorController.PolicyName, policy =>
        policy.WithOrigins(
                  builder.Configuration.GetSection("PayrollCalculator:AllowedOrigins").Get<string[]>() ?? [])
              .WithMethods("POST", "OPTIONS")
              .WithHeaders("Content-Type")));

// Database (EF Core + Pomelo/MySQL). Connection string from user-secrets — never committed.
var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException(
        "Connection string 'Default' is not set. Run:\n" +
        "  dotnet user-secrets set \"ConnectionStrings:Default\" \"Server=...;Port=...;Database=...;User=...;Password=...;SslMode=Required\"");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 0)),
        mySqlOptions => mySqlOptions.EnableRetryOnFailure(maxRetryCount: 5)));

// ---- Distributed cache (Redis) ----
// Backs the partner-integration ticket/token store (and general caching). If a Redis
// connection string is configured → real Redis; otherwise an in-memory IDistributedCache
// so dev/tests run with no Redis installed. Both expose the same IDistributedCache API.
var redisConnection = builder.Configuration.GetConnectionString("Redis")
    ?? builder.Configuration["Redis:ConnectionString"];
if (!string.IsNullOrWhiteSpace(redisConnection))
    builder.Services.AddStackExchangeRedisCache(o => o.Configuration = redisConnection);
else
    builder.Services.AddDistributedMemoryCache();

// ---- Authentication ----
var jwt = builder.Configuration.GetSection("Jwt");
var jwtKey = jwt["Key"]
    ?? throw new InvalidOperationException(
        "Jwt:Key is not set. Run: dotnet user-secrets set \"Jwt:Key\" \"$(openssl rand -base64 48)\"");

// THREE credential types share ONE pipeline. A "Smart" policy scheme peeks at the
// Authorization header per request and forwards to the right handler by token shape:
//   • "wp_live_..."  → ApiKey handler        (machine keys / external apps)
//   • "apx_live_..." → PartnerToken handler  (partner apps, e.g. Appraisify)
//   • anything else  → JWT handler           (human logins from the frontend)
// All produce the same claim shape (sub/org/role + scopes), so every controller works unchanged.
builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = "Smart";
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,          // reject expired tokens
            ValidateIssuerSigningKey = true,  // verify the signature with our key
            ValidIssuer = jwt["Issuer"],
            ValidAudience = jwt["Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
        };
    })
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationDefaults.Scheme, _ => { })
    .AddScheme<AuthenticationSchemeOptions, PartnerTokenAuthenticationHandler>(
        PartnerAuthenticationDefaults.Scheme, _ => { })
    .AddPolicyScheme("Smart", "JWT, wp_live_ key, or apx_live_ partner token", options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            var header = context.Request.Headers.Authorization.ToString();
            var token = (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? header["Bearer ".Length..]
                : header).TrimStart();
            if (token.StartsWith(ApiTokenGenerator.Prefix, StringComparison.Ordinal))
                return ApiKeyAuthenticationDefaults.Scheme;                         // wp_live_ → machine key
            if (token.StartsWith(PartnerTokenGenerator.AccessTokenPrefix, StringComparison.Ordinal))
                return PartnerAuthenticationDefaults.Scheme;                        // apx_live_ → partner app
            return JwtBearerDefaults.AuthenticationScheme;                          // anything else → human JWT
        };
    });
builder.Services.AddAuthorization(options =>
{
    // Platform gate: only SUPERADMIN_EMAILS staff (never org Owners) may provision plans.
    options.AddPolicy(AuthPolicies.Superadmin, policy =>
        policy.Requirements.Add(new SuperadminRequirement()));
});
builder.Services.AddSingleton<ISuperadminRegistry, SuperadminRegistry>();
builder.Services.AddSingleton<IAiActorRegistry, AiActorRegistry>();
builder.Services.AddSingleton<IAuthorizationHandler, SuperadminAuthorizationHandler>();

// Rate limiting protects auth endpoints from brute-force guessing.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)retryAfter.TotalSeconds).ToString();
        }

        // The public payroll calculator answers in its widget's error shape.
        if (context.HttpContext.Request.Path.StartsWithSegments(
                "/" + AltomateHR.Api.Modules.PayrollCalculator.PayrollCalculatorController.RoutePath))
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            await Results.Json(
                new AltomateHR.Api.Modules.PayrollCalculator.Dtos.PayrollCalculatorErrorBody(
                    new AltomateHR.Api.Modules.PayrollCalculator.Dtos.PayrollCalculatorError(
                        null, "rate_limited", "Too many calculations in a short time. Wait a minute, then try again.")),
                statusCode: StatusCodes.Status429TooManyRequests)
                .ExecuteAsync(context.HttpContext);
            return;
        }

        await Results.Problem(
            title: "Too many requests.",
            detail: "Too many attempts. Please wait before trying again.",
            statusCode: StatusCodes.Status429TooManyRequests)
            .ExecuteAsync(context.HttpContext);
    };

    // The public payroll calculator: anyone on the internet can call it, so a
    // per-IP cap (the handover's 30 a minute). Cheap to compute, but unbounded
    // calls are still unbounded.
    options.AddPolicy(AltomateHR.Api.Modules.PayrollCalculator.PayrollCalculatorController.PolicyName, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "payroll-calculator"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // A flood guard, not the brute-force defence: LoginGuard locks an account
    // after 5 wrong passwords and blocks an IP after 10. This counts every
    // attempt, right or wrong, per real client IP — an outlet's staff signing
    // in on one wifi at 9am share it, so it is set well above a busy minute.
    options.AddPolicy("auth-login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "auth-login"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // Password reset is the most abusable unauthenticated endpoint here: it
    // sends mail and can be used to probe for accounts. Tighter than login.
    options.AddPolicy("auth-forgot-password", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "auth-forgot-password"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 3,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // OCR calls cost money per request — this is the only cost control there is.
    options.AddPolicy("ocr", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "ocr"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // FAH, the assistant: every message is a paid model call, often several.
    options.AddPolicy("fah", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "fah"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 15,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // Files attached in FAH: a message can carry five, so more room than
    // "fah" — still capped, as each image or PDF is stored with the provider.
    options.AddPolicy("fah-files", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "fah-files"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // "Write with AI" for document templates — also paid per request, and a
    // drafting session is a handful of turns, not dozens.
    options.AddPolicy("ai-documents", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "ai-documents"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    // The companion endpoints that carry NO password — /auth/access,
    // /auth/organizations and /whoami. None is the guessing oracle
    // /auth/verify is, so each only needs a bound against a runaway loop. A
    // companion asks once per company at sign-in, again on refresh, and again
    // before each payroll run, all from ONE server address, so the login limit
    // of 5 (shared with /auth/login and /auth/verify) throttled an ordinary
    // afternoon.
    options.AddPolicy("partner-access", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "partner-access"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    options.AddPolicy("auth-refresh", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: GetClientPartitionKey(httpContext, "auth-refresh"),
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
});

// Multi-tenancy + request context (ICurrentUser reads the JWT via IHttpContextAccessor)
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
// Acting as the same person in another of their companies (FAH's cross-company changes).
builder.Services.AddScoped<CompanyPrincipal>();
builder.Services.AddScoped<ICompanyScopes, CompanyScopes>();

// Realtime (SSE). The HUB is a singleton because it holds open connections,
// which outlive the request that opened them; the service around it is scoped
// like every other service so it can read ICurrentUser.
builder.Services.AddSingleton<IRealtimeHub, RealtimeHub>();
builder.Services.AddScoped<IRealtimeService, RealtimeService>();
builder.Services.AddScoped<INotificationRepository, NotificationRepository>();
builder.Services.AddScoped<IWebPushSubscriptionRepository, WebPushSubscriptionRepository>();
builder.Services.AddScoped<IWebPushService, WebPushService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
// Announcements to staff — sent only through FAH (no screen); delivered by the bell above.
builder.Services.AddScoped<AltomateHR.Api.Modules.Announcements.IAnnouncementRepository,
    AltomateHR.Api.Modules.Announcements.AnnouncementRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Announcements.IAnnouncementService,
    AltomateHR.Api.Modules.Announcements.AnnouncementService>();
builder.Services.AddScoped<IOrganizationRepository, OrganizationRepository>();
builder.Services.AddScoped<IOrganizationService, OrganizationService>();
// Company logo (printed on Documents letters): disk storage + its service.
builder.Services.AddScoped<IOrganizationLogoStorage, OrganizationLogoStorage>();
builder.Services.AddScoped<IOrganizationLogoService, OrganizationLogoService>();
// Saved signatures for letters: same branding storage, tenant-scoped rows.
builder.Services.AddScoped<IOrganizationSignatureRepository, OrganizationSignatureRepository>();
builder.Services.AddScoped<IOrganizationSignatureService, OrganizationSignatureService>();
builder.Services.AddScoped<IOrganizationDefaultsService, OrganizationDefaultsService>();
builder.Services.AddScoped<IModuleAccessService, ModuleAccessService>();
builder.Services.AddScoped<IAdminAccessResolver, AdminAccessResolver>();
// The request's employee scope, read by AppDbContext's filters; filled by EmployeeScopeMiddleware.
builder.Services.AddScoped<AltomateHR.Api.Common.EmployeeScope>();
builder.Services.AddScoped<AltomateHR.Api.Common.IEmployeeScope>(sp => sp.GetRequiredService<AltomateHR.Api.Common.EmployeeScope>());
builder.Services.AddScoped<IProjectRepository, ProjectRepository>();
builder.Services.AddScoped<IProjectService, ProjectService>();
builder.Services.AddScoped<IChartOfAccountRepository, ChartOfAccountRepository>();
builder.Services.AddScoped<IChartOfAccountService, ChartOfAccountService>();
builder.Services.AddScoped<IAttendanceRepository, AttendanceRepository>();
builder.Services.AddScoped<IAttendanceSessionRepository, AttendanceSessionRepository>();
builder.Services.AddScoped<IAttendanceBreakRepository, AttendanceBreakRepository>();
builder.Services.AddScoped<IAttendanceApprovalRequestRepository, AttendanceApprovalRequestRepository>();
builder.Services.AddScoped<IAttendancePhotoStorage, AttendancePhotoStorage>();
builder.Services.AddScoped<IAttendanceService, AttendanceService>();
builder.Services.AddScoped<IAttendanceScopeService, AttendanceScopeService>();
builder.Services.AddScoped<IHoursSummaryService, HoursSummaryService>();
builder.Services.AddHostedService<LeaveRolloverBackgroundService>();
builder.Services.AddHostedService<LeaveAccrualBackgroundService>();
builder.Services.AddHostedService<AutoClockOutBackgroundService>();
builder.Services.AddHostedService<OtWarningBackgroundService>();
builder.Services.AddScoped<ILeaveTypeRepository, LeaveTypeRepository>();
builder.Services.AddScoped<ILeaveApplicationRepository, LeaveApplicationRepository>();
builder.Services.AddScoped<ILeaveTypeService, LeaveTypeService>();
builder.Services.AddScoped<ILeaveEntitlementRepository, LeaveEntitlementRepository>();
builder.Services.AddScoped<ILeaveCronService, LeaveCronService>();
builder.Services.AddScoped<ILeaveService, LeaveService>();
builder.Services.AddScoped<ILeaveCreditRequestRepository, LeaveCreditRequestRepository>();
builder.Services.AddScoped<ILeaveCreditRepository, LeaveCreditRepository>();
builder.Services.AddScoped<ILeaveCreditService, LeaveCreditService>();
builder.Services.AddScoped<ILeaveCreditLookup, LeaveCreditLookup>();
builder.Services.AddScoped<IOvertimeRepository, OvertimeRepository>();
builder.Services.AddScoped<IOvertimePhotoStorage, OvertimePhotoStorage>();
builder.Services.AddScoped<IOvertimeService, OvertimeService>();
builder.Services.AddScoped<IOtRateService, OtRateService>();
builder.Services.AddScoped<IApprovedOvertimeService, ApprovedOvertimeService>();
builder.Services.AddScoped<IOvertimeTypeRepository, OvertimeTypeRepository>();
builder.Services.AddScoped<IOvertimeTypeService, OvertimeTypeService>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Policies.IPolicyOvertimeRateRepository,
    AltomateHR.Api.Modules.Policies.PolicyOvertimeRateRepository>();
builder.Services.AddScoped<IHolidayRepository, HolidayRepository>();
builder.Services.AddScoped<IHolidayService, HolidayService>();
builder.Services.AddScoped<IEmployeePolicyRepository, EmployeePolicyRepository>();
builder.Services.AddSingleton<AltomateHR.Api.Common.ISecretBox, AltomateHR.Api.Common.SecretBox>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Payroll.Cron.IPastLeaverArchiver,
    AltomateHR.Api.Modules.Payroll.Cron.PastLeaverArchiver>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.Payroll.Cron.ArchivePastLeaversBackgroundService>();
builder.Services.AddScoped<IPayrollEmployeeImportService, PayrollEmployeeImportService>();
builder.Services.AddScoped<IPayrollEmployeeDirectoryService, PayrollEmployeeDirectoryService>();
builder.Services.AddScoped<IYtdImportService, YtdImportService>();
builder.Services.AddScoped<IPortalCredentialRepository, PortalCredentialRepository>();
builder.Services.AddScoped<IPortalCredentialService, PortalCredentialService>();
builder.Services.AddScoped<ISalaryChangeRepository, SalaryChangeRepository>();
builder.Services.AddScoped<ISalaryChangeService, SalaryChangeService>();
builder.Services.AddScoped<ISalaryAdjustmentImportService, SalaryAdjustmentImportService>();
builder.Services.AddScoped<IPayrollAnnualReportService, PayrollAnnualReportService>();
builder.Services.AddScoped<IEmployeePayrollService, EmployeePayrollService>();
builder.Services.AddScoped<IEmployeeLoanRepository, EmployeeLoanRepository>();
builder.Services.AddScoped<IEmployeeLoanService, EmployeeLoanService>();
builder.Services.AddScoped<IPayrollXeroSyncService, PayrollXeroSyncService>();
builder.Services.AddScoped<IPayrollJournalSplitService, PayrollJournalSplitService>();
builder.Services.AddScoped<IPayrollSettingsRepository, PayrollSettingsRepository>();
builder.Services.AddScoped<IPayrollSettingsService, PayrollSettingsService>();
// Payroll Vault: per-company encryption of payroll figures (PLAN.md).
// The key store is a singleton — an unlocked key outlives the request that
// unlocked it, and lives only in this process's memory.
builder.Services.Configure<AltomateHR.Api.Modules.PayrollVault.PayrollVaultOptions>(
    builder.Configuration.GetSection(AltomateHR.Api.Modules.PayrollVault.PayrollVaultOptions.Section));
builder.Services.AddSingleton<AltomateHR.Api.Modules.PayrollVault.IVaultKeyStore>(
    _ => new AltomateHR.Api.Modules.PayrollVault.VaultKeyStore(TimeProvider.System));
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.IVaultRepository, AltomateHR.Api.Modules.PayrollVault.VaultRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.IVaultKeyAccess, AltomateHR.Api.Modules.PayrollVault.VaultKeyAccess>();
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.IVaultMigrationRepository, AltomateHR.Api.Modules.PayrollVault.VaultMigrationRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.VaultSessionOpener>();
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.IVaultCompanies, AltomateHR.Api.Modules.PayrollVault.VaultCompanies>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Auth.IPasswordSignInHook>(
    sp => sp.GetRequiredService<AltomateHR.Api.Modules.PayrollVault.VaultSessionOpener>());
builder.Services.AddSingleton<AltomateHR.Api.Modules.PayrollVault.VaultJobRunner>();
builder.Services.AddSingleton<AltomateHR.Api.Modules.PayrollVault.IVaultJobRunner>(
    sp => sp.GetRequiredService<AltomateHR.Api.Modules.PayrollVault.VaultJobRunner>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AltomateHR.Api.Modules.PayrollVault.VaultJobRunner>());
builder.Services.AddHostedService<AltomateHR.Api.Modules.PayrollVault.VaultKeySweeper>();
// Sealed copies of unlocked keys, so a restart (every deploy) doesn't make
// everyone type their password again. See VaultSessionKey.
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.IVaultSessionKeyRepository,
    AltomateHR.Api.Modules.PayrollVault.VaultSessionKeyRepository>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.PayrollVault.VaultKeyBackupWriter>();
builder.Services.AddSingleton<AltomateHR.Api.Modules.PayrollVault.VaultTurnOnLocks>();
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.IPayrollVaultService, AltomateHR.Api.Modules.PayrollVault.PayrollVaultService>();
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollVault.IPayrollSupportView, AltomateHR.Api.Modules.PayrollVault.PayrollSupportView>();
// Public payroll calculator (altomate.io) — prices a hypothetical employee with
// the payroll engine; no database.
builder.Services.AddScoped<AltomateHR.Api.Modules.PayrollCalculator.IPayrollCalculatorService,
    AltomateHR.Api.Modules.PayrollCalculator.PayrollCalculatorService>();
builder.Services.AddScoped<IPayrollCompanyInfoRepository, PayrollCompanyInfoRepository>();
builder.Services.AddScoped<IPayrollCompanyInfoService, PayrollCompanyInfoService>();
builder.Services.AddScoped<IPayrollRunRepository, PayrollRunRepository>();
builder.Services.AddScoped<IPayrollDraftStaleness, PayrollDraftStaleness>();
builder.Services.AddScoped<IPayslipRepository, PayslipRepository>();
builder.Services.AddScoped<IPayrollRunService, PayrollRunService>();
builder.Services.AddScoped<IPayrollRunAdjustmentRepository, PayrollRunAdjustmentRepository>();
builder.Services.AddScoped<IPayrollRunAdjustmentService, PayrollRunAdjustmentService>();
builder.Services.AddScoped<IPayrollAdjustmentImportService, PayrollAdjustmentImportService>();
builder.Services.AddScoped<IPayrollRunClaimRepository, PayrollRunClaimRepository>();
builder.Services.AddScoped<IPayrollRunMemberRepository, PayrollRunMemberRepository>();
builder.Services.AddScoped<IUnpaidLeaveSettlementRepository, UnpaidLeaveSettlementRepository>();
builder.Services.AddScoped<IPayrollRunClaimService, PayrollRunClaimService>();
builder.Services.AddScoped<IStatutoryFileService, StatutoryFileService>();
builder.Services.AddScoped<IPayslipPasswordService, PayslipPasswordService>();
builder.Services.AddScoped<IPayslipPasswordHistoryRepository, PayslipPasswordHistoryRepository>();
builder.Services.AddScoped<ITp1FormService, Tp1FormService>();
builder.Services.AddScoped<IPayslipEmailService, PayslipEmailService>();
builder.Services.AddScoped<IPolicyLeaveEntitlementRepository, PolicyLeaveEntitlementRepository>();
builder.Services.AddScoped<IPolicyService, PolicyService>();
builder.Services.AddScoped<IShiftRepository, ShiftRepository>();
builder.Services.AddScoped<IShiftService, ShiftService>();
builder.Services.AddScoped<ITeamRepository, TeamRepository>();
builder.Services.AddScoped<ITeamMembershipRepository, TeamMembershipRepository>();
builder.Services.AddScoped<ITeamApprovalOverrideRepository, TeamApprovalOverrideRepository>();
builder.Services.AddScoped<IApprovalChainService, ApprovalChainService>();
builder.Services.AddScoped<IApprovalRouter, ApprovalRouter>();
builder.Services.AddScoped<IApprovalReconciliationService, ApprovalReconciliationService>();
builder.Services.AddScoped<IAdminAttendanceService, AdminAttendanceService>();
builder.Services.AddScoped<IAuditRepository, AuditRepository>();
builder.Services.AddScoped<ISupportAuditRepository, SupportAuditRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Support.ISupportService, AltomateHR.Api.Modules.Support.SupportService>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Support.ISupportLoginBlockService, AltomateHR.Api.Modules.Support.SupportLoginBlockService>();
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<IApprovalDigestService, ApprovalDigestService>();
builder.Services.AddHostedService<ApprovalDigestBackgroundService>();

// Settings → Notifications, and the daily work permit / passport reminders.
builder.Services.AddScoped<AltomateHR.Api.Modules.NotificationSettings.INotificationSettingRepository,
    AltomateHR.Api.Modules.NotificationSettings.NotificationSettingRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.NotificationSettings.INotificationSettingService,
    AltomateHR.Api.Modules.NotificationSettings.NotificationSettingService>();
builder.Services.AddScoped<AltomateHR.Api.Modules.DocumentExpiry.IDocumentExpiryRepository,
    AltomateHR.Api.Modules.DocumentExpiry.DocumentExpiryRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.DocumentExpiry.IDocumentExpiryReminderService,
    AltomateHR.Api.Modules.DocumentExpiry.DocumentExpiryReminderService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.DocumentExpiry.Cron.DocumentExpiryReminderBackgroundService>();
builder.Services.AddScoped<ITeamService, TeamService>();
builder.Services.AddScoped<IApproverPositions, ApproverPositions>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Employees.IOwnRecordRule, AltomateHR.Api.Modules.Employees.OwnRecordRule>();
builder.Services.AddScoped<IXeroRepository, XeroRepository>();
builder.Services.AddScoped<IXeroService, XeroService>();
builder.Services.AddScoped<IXeroAppRepository, XeroAppRepository>();
builder.Services.AddScoped<IXeroAppResolver, XeroAppResolver>();
builder.Services.AddScoped<IXeroAppsService, XeroAppsService>();

// FAH, the in-app assistant: the model, the MCP server it reaches AltomateHR through, its chats.
builder.Services.Configure<FahOptions>(builder.Configuration.GetSection("Fah"));
builder.Services.AddHttpClient<IMcpClient, McpClient>(
    http => http.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddScoped<IFahModel, ClaudeFahModel>();
builder.Services.AddScoped<IFahRepository, FahRepository>();
builder.Services.AddScoped<IFahAttachmentRepository, FahAttachmentRepository>();
builder.Services.AddScoped<IFahImportService, FahImportService>();
builder.Services.AddScoped<IFahCompanyChanges, FahCompanyChanges>();
builder.Services.AddScoped<IFahAnnouncements, FahAnnouncements>();
builder.Services.AddScoped<IFahService, FahService>();
builder.Services.AddScoped<IProjectTrackingScope, ProjectTrackingScope>();
// Same instance behind the narrow upload port the storage classes take.
builder.Services.AddScoped<IXeroFileUploader>(sp => sp.GetRequiredService<IXeroService>());
builder.Services.AddScoped<IXeroFileReader>(sp => sp.GetRequiredService<IXeroService>());
builder.Services.AddScoped<IInboundSsoService, InboundSsoService>();
builder.Services.AddScoped<IOnboardingService, OnboardingService>();
builder.Services.AddScoped<IMasterKeyRepository, MasterKeyRepository>();
builder.Services.AddScoped<IProvisioningService, ProvisioningService>();
builder.Services.AddScoped<IOrgAdminService, OrgAdminService>();
builder.Services.AddScoped<IPartnerIdentityService, PartnerIdentityService>();
builder.Services.AddHttpClient<IXeroClient, XeroClient>();
builder.Services.AddScoped<IReceiptOcrService, ReceiptOcrService>();
builder.Services.AddScoped<IMileageScanService, MileageScanService>();
builder.Services.AddHttpClient<IGeminiClient, GeminiClient>();
// Claude first, Gemini as the fallback (Modules/Ai/AiTextClient.cs).
builder.Services.AddScoped<IAiTextClient, AiTextClient>();
builder.Services.AddHttpClient<IPublicHolidaySource, PublicHolidaySource>();

// Email: fall back to a logging stub when EngineMailer isn't configured, the same
// way the cache above falls back to in-memory when Redis isn't. Keeps dev working
// with no credentials instead of throwing on the first send.
var emailConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["EngineMailer:ApiKey"])
                      && !string.IsNullOrWhiteSpace(builder.Configuration["EngineMailer:FromEmail"]);
if (emailConfigured)
{
    builder.Services.AddHttpClient<IEmailSender, EngineMailerEmailSender>();
}
else
{
    builder.Services.AddScoped<IEmailSender, LoggingEmailSender>();
}

// Modules
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
builder.Services.AddScoped<IPasswordResetOtpRepository, PasswordResetOtpRepository>();
builder.Services.AddScoped<IUserRepository, UserRepository>();
builder.Services.AddScoped<IOrganizationMembershipRepository, OrganizationMembershipRepository>();
// The shared identity/membership read surface every module depends on — see
// IDirectoryService. Keeps the Employees/Auth repositories out of other modules.
builder.Services.AddScoped<IDirectoryService, DirectoryService>();
builder.Services.AddScoped<IEmployeeScopeResolver, EmployeeScopeResolver>();
builder.Services.AddScoped<IEmployeeService, EmployeeService>();
builder.Services.AddScoped<IEmployeeImportService, EmployeeImportService>();
builder.Services.AddScoped<IEmployeeProfileRepository, EmployeeProfileRepository>();
builder.Services.AddScoped<IEmployeeProfileService, EmployeeProfileService>();
builder.Services.AddScoped<IEmployeeTransferRepository, EmployeeTransferRepository>();
builder.Services.AddScoped<IEmploymentPeriodRepository, EmploymentPeriodRepository>();
builder.Services.AddScoped<IEmploymentHistory, EmploymentHistory>();
builder.Services.AddScoped<IEmployeeTransferService, EmployeeTransferService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.Employees.Cron.ExecuteDueTransfersBackgroundService>();
builder.Services.AddScoped<IEmployeeDocumentStorage, EmployeeDocumentStorage>();
builder.Services.AddScoped<IEmployeeDocumentService, EmployeeDocumentService>();
// HR letters from templates (Modules/Documents).
builder.Services.AddScoped<AltomateHR.Api.Modules.Documents.IDocumentTemplateRepository, AltomateHR.Api.Modules.Documents.DocumentTemplateRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Documents.IGeneratedDocumentRepository, AltomateHR.Api.Modules.Documents.GeneratedDocumentRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Documents.IGeneratedDocumentStorage, AltomateHR.Api.Modules.Documents.GeneratedDocumentStorage>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Documents.IDocumentTemplateService, AltomateHR.Api.Modules.Documents.DocumentTemplateService>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Documents.IGeneratedLetterService, AltomateHR.Api.Modules.Documents.GeneratedLetterService>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Documents.ITemplateAiService, AltomateHR.Api.Modules.Documents.TemplateAiService>();
builder.Services.AddScoped<AltomateHR.Api.Modules.LhdnForms.ILhdnFormsService, AltomateHR.Api.Modules.LhdnForms.LhdnFormsService>();
builder.Services.AddScoped<ISupervisionService, SupervisionService>();
builder.Services.AddScoped<IEmployeeRowResolver, EmployeeRowResolver>();
builder.Services.AddScoped<IClaimsRepository, ClaimsRepository>();
builder.Services.AddScoped<IClaimReceiptStorage, ClaimReceiptStorage>();
builder.Services.AddScoped<ILeaveAttachmentStorage, LeaveAttachmentStorage>();
builder.Services.AddScoped<IClaimsService, ClaimsService>();
builder.Services.AddScoped<IAdminOverviewService, AdminOverviewService>();
builder.Services.AddScoped<IApiKeyRepository, ApiKeyRepository>();
builder.Services.AddScoped<IApiKeyService, ApiKeyService>();
builder.Services.AddScoped<IActingKeyService, ActingKeyService>();

// API monitoring: one row per request, queued by the middleware and saved by the
// writer in batches; the cleanup worker enforces the retention window.
builder.Services.Configure<AltomateHR.Api.Modules.ApiMonitoring.ApiMonitoringOptions>(
    builder.Configuration.GetSection(AltomateHR.Api.Modules.ApiMonitoring.ApiMonitoringOptions.SectionName));
builder.Services.AddSingleton<AltomateHR.Api.Modules.ApiMonitoring.IApiRequestLogQueue,
    AltomateHR.Api.Modules.ApiMonitoring.ApiRequestLogQueue>();
builder.Services.AddScoped<AltomateHR.Api.Modules.ApiMonitoring.IApiRequestLogRepository,
    AltomateHR.Api.Modules.ApiMonitoring.ApiRequestLogRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.ApiMonitoring.IApiMonitoringService,
    AltomateHR.Api.Modules.ApiMonitoring.ApiMonitoringService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.ApiMonitoring.Cron.ApiRequestLogWriterBackgroundService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.ApiMonitoring.Cron.ApiRequestLogCleanupBackgroundService>();

// User activity (Fusioneta only): a session per sign-in, and what the person
// did in it. Actions are queued by UserActivityMiddleware and saved in batches
// by the writer; page views and clicks arrive from the browser tracker.
builder.Services.Configure<AltomateHR.Api.Modules.Activity.ActivityOptions>(
    builder.Configuration.GetSection(AltomateHR.Api.Modules.Activity.ActivityOptions.SectionName));
builder.Services.AddSingleton<AltomateHR.Api.Modules.Activity.IActivityEventQueue,
    AltomateHR.Api.Modules.Activity.ActivityEventQueue>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Activity.IActivityRepository,
    AltomateHR.Api.Modules.Activity.ActivityRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.Activity.IActivityService,
    AltomateHR.Api.Modules.Activity.ActivityService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.Activity.Cron.ActivityEventWriterBackgroundService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.Activity.Cron.ActivityCleanupBackgroundService>();

// Whether a company is deactivated: read on every request, so cached briefly.
builder.Services.AddMemoryCache();
builder.Services.AddScoped<AltomateHR.Api.Modules.Organizations.IOrganizationStatus,
    AltomateHR.Api.Modules.Organizations.OrganizationStatus>();

// Team chat: three Bitrix group chats — Action (what customers did), Alert
// (sign-ins and things to look at) and Daily (the 18:00 summary). Quiet unless
// Bitrix:WebhookUrl (a secret) and a chat id are set; see TeamChatOptions.
builder.Services.Configure<AltomateHR.Api.Modules.TeamChat.TeamChatOptions>(
    builder.Configuration.GetSection(AltomateHR.Api.Modules.TeamChat.TeamChatOptions.SectionName));
builder.Services.AddSingleton<AltomateHR.Api.Modules.TeamChat.ITeamChatQueue,
    AltomateHR.Api.Modules.TeamChat.TeamChatQueue>();
builder.Services.AddScoped<AltomateHR.Api.Modules.TeamChat.ITeamChatAlerts,
    AltomateHR.Api.Modules.TeamChat.TeamChatAlerts>();
// No request logging: the webhook's token is in the URL path, which the
// default HttpClient logs would write out on every message.
builder.Services.AddHttpClient<AltomateHR.Api.Modules.TeamChat.IBitrixClient,
    AltomateHR.Api.Modules.TeamChat.BitrixClient>().RemoveAllLoggers();
// Wazzup (WhatsApp groups). Wazzup:ApiKey is only a fallback for groups with
// no key stored; see WazzupOptions.
builder.Services.Configure<AltomateHR.Api.Modules.TeamChat.WazzupOptions>(
    builder.Configuration.GetSection(AltomateHR.Api.Modules.TeamChat.WazzupOptions.SectionName));
// No request logging, like Bitrix: keep message text out of the logs.
builder.Services.AddHttpClient<AltomateHR.Api.Modules.TeamChat.IWazzupClient,
    AltomateHR.Api.Modules.TeamChat.WazzupClient>().RemoveAllLoggers();
// WhatsApp notification groups (Support page): each stores its own Wazzup key
// (ISecretBox), channel, group chat and which notifications it gets.
builder.Services.AddScoped<AltomateHR.Api.Modules.TeamChat.IWhatsAppGroupRepository,
    AltomateHR.Api.Modules.TeamChat.WhatsAppGroupRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.TeamChat.IWhatsAppGroupDirectory,
    AltomateHR.Api.Modules.TeamChat.WhatsAppGroupDirectory>();
builder.Services.AddScoped<AltomateHR.Api.Modules.TeamChat.IWhatsAppGroupService,
    AltomateHR.Api.Modules.TeamChat.WhatsAppGroupService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.TeamChat.Cron.TeamChatSenderBackgroundService>();
// Account lockout and IP blocking on sign-in (in memory, one server).
builder.Services.AddSingleton<AltomateHR.Api.Modules.Auth.ILoginGuard, AltomateHR.Api.Modules.Auth.LoginGuard>();
builder.Services.AddScoped<AltomateHR.Api.Modules.TeamChat.ITeamChatActivityRepository,
    AltomateHR.Api.Modules.TeamChat.TeamChatActivityRepository>();
builder.Services.AddScoped<AltomateHR.Api.Modules.TeamChat.ITeamChatDailySummaryService,
    AltomateHR.Api.Modules.TeamChat.TeamChatDailySummaryService>();
builder.Services.AddHostedService<AltomateHR.Api.Modules.TeamChat.Cron.TeamChatDailySummaryBackgroundService>();
builder.Services.AddScoped<IApiClientRepository, ApiClientRepository>();
builder.Services.AddScoped<IPartnerAuthStore, PartnerAuthStore>();
builder.Services.AddScoped<IPartnerAuthService, PartnerAuthService>();

var app = builder.Build();

// ---- Middleware pipeline (order matters) ----
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();   // Swagger-style UI at /scalar
}

// Outermost, so it times the whole request and records the status the caller
// actually got — after the exception handler below has turned a crash into one.
app.UseMiddleware<AltomateHR.Api.Modules.ApiMonitoring.ApiRequestLogMiddleware>();

// Also outside the exception handler, for the same reason: a person's failed
// action is recorded with the status they were actually shown.
app.UseMiddleware<AltomateHR.Api.Modules.Activity.UserActivityMiddleware>();

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerPathFeature>()?.Error;
        var logger = context.RequestServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("GlobalExceptionHandler");

        // Someone (or the Payroll Vault's background job) saved the same record
        // between this request loading it and saving it. Nothing was written;
        // trying again works on the fresh record.
        if (exception is Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            logger.LogWarning("Concurrent update while processing {Path}", context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "This record was just updated by something else. Nothing was saved — please try again.",
                code = "concurrent_update",
            });
            return;
        }

        // A Payroll Vault company's protected figures touched without its key
        // (AppDbContext.Vault.cs): the save was refused, nothing was written.
        // Same answer as the vault gate, so the frontend shows the unlock card.
        if (exception is AltomateHR.Api.Modules.PayrollVault.VaultLockedException locked)
        {
            logger.LogWarning("Payroll Vault locked while processing {Path}", context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status423Locked;
            await context.Response.WriteAsJsonAsync(new
            {
                error = locked.Message,
                code = locked.ErrorCode,
            });
            return;
        }

        // A Xero connection Xero itself has killed is an expected operational
        // state, not a crash: answer 409 with a stable code the frontend keys
        // off, and log a warning rather than an error. Handled here rather than
        // per-action because claim settlement reaches Xero too, not just the
        // /xero endpoints.
        if (exception is XeroReconnectRequiredException reconnect)
        {
            logger.LogWarning(reconnect, "Xero reconnect required while processing {Path}", context.Request.Path);

            context.Response.StatusCode = StatusCodes.Status409Conflict;
            context.Response.ContentType = "application/problem+json";

            await context.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Title = "Xero needs reconnecting.",
                // Deliberately shown in production too: it is the admin's cue to
                // act, and carries no more than Xero's own error description.
                Detail = reconnect.Message,
                Extensions = { ["code"] = "xero_reconnect_required" },
            });
            return;
        }

        // Any other Xero failure: say what Xero said. These carry no more than
        // Xero's own error summary (or one of our "connect Xero first"
        // sentences), and a generic "unexpected error" left an admin with no
        // idea whether to retry, reconnect, or fix something in Xero.
        if (exception is XeroConnectionException xero)
        {
            logger.LogWarning(xero, "Xero call failed while processing {Path}", context.Request.Path);

            // A status means Xero answered and refused; none means we refused
            // before asking (not connected, category gone).
            var status = xero.StatusCode is null ? StatusCodes.Status409Conflict : StatusCodes.Status502BadGateway;
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/problem+json";

            await context.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Status = status,
                Title = "Xero request failed.",
                Detail = xero.Message,
                Extensions = { ["code"] = "xero_error" },
            });
            return;
        }

        if (exception is not null)
        {
            logger.LogError(exception, "Unhandled exception while processing {Path}", context.Request.Path);
        }

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/problem+json";

        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = StatusCodes.Status500InternalServerError,
            Title = "Something went wrong.",
            Detail = app.Environment.IsDevelopment()
                ? exception?.Message
                : "The server hit an unexpected error. Please try again later.",
        });
    });
});

app.UseCors("frontend");
app.UseRateLimiter();
app.UseAuthentication();   // WHO are you?  (JWT or wp_live_ key) — MUST be before UseAuthorization
app.UseAuthorization();    // WHAT may you do?  ([Authorize] is enforced here)
app.UseMiddleware<AltomateHR.Api.Modules.Organizations.CompanyDeactivatedMiddleware>();  // a deactivated company is closed to everyone in it
app.UseMiddleware<AltomateHR.Api.Modules.Auth.FormerEmployeeReadOnlyMiddleware>();
app.UseMiddleware<AltomateHR.Api.Modules.Employees.EmployeeScopeMiddleware>();  // a policy-limited admin sees only their employees  // a former employer's company is view-only
app.UseMiddleware<ApiKeyAuditMiddleware>();  // audit + LastUsedAt for wp_live_ traffic (after the endpoint)
app.UseMiddleware<ActingKeyWriteAllowlistMiddleware>();  // FAH keys change data only through FAH's own routes (refusals still audited above)
app.MapControllers();

// `dotnet run -- dump-chains <path>` writes every COMPUTED approval chain and
// exits without serving. Deliberately ahead of the boot block below: a
// verification dump must neither migrate the schema nor seed demo rows into
// whatever database it happens to be pointed at.
// `dotnet run -- seed-org-defaults [--commit]` backfills organisations created
// before the defaults were seeded at creation. Same placement and reasoning as
// the dump below: it must not migrate the schema or seed demo rows.
if (args.Contains("seed-org-defaults"))
{
    await AltomateHR.Api.Tools.SeedOrgDefaults.RunAsync(app.Services, args.Contains("--commit"));
    return;
}

if (args.Contains("dump-chains"))
{
    var outPath = args.SkipWhile(a => a != "dump-chains").Skip(1).FirstOrDefault() ?? "chains.json";
    await AltomateHR.Api.Tools.ChainDump.RunAsync(app.Services, outPath);
    return;
}

// On boot: ensure the schema exists, then (dev only) seed demo data.
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;

    // Apply any pending EF migrations so the schema is ready — a Droplet deploy needs no
    // separate `dotnet ef database update`. Guarded to relational providers so the in-memory
    // test host (which can't migrate) is skipped. Real data comes from the legacy migration.
    var db = services.GetRequiredService<AppDbContext>();
    if (db.Database.IsRelational())
        await db.Database.MigrateAsync();

    // Demo org + users (admin@altomate.com / password123, …) are DEVELOPMENT-ONLY — never
    // create these accounts against a real database; they'd be a public backdoor.
    //
    // Seed:DemoData exists because user-secrets only load in Development, so pointing a
    // dev run at a REAL database is the one case where "Development" and "safe to seed"
    // come apart. Set it to false and the demo rows are never written.
    if (app.Environment.IsDevelopment() && app.Configuration.GetValue("Seed:DemoData", true))
    {
        var organizations = services.GetRequiredService<IOrganizationRepository>();
        var users = services.GetRequiredService<IUserRepository>();
        var memberships = services.GetRequiredService<IOrganizationMembershipRepository>();
        var claims = services.GetRequiredService<IClaimsRepository>();
        var leaveTypes = services.GetRequiredService<ILeaveTypeRepository>();
        var policies = services.GetRequiredService<IEmployeePolicyRepository>();
        var projects = services.GetRequiredService<IProjectRepository>();
        var attendance = services.GetRequiredService<IAttendanceRepository>();
        var attendanceApprovalRequests = services.GetRequiredService<IAttendanceApprovalRequestRepository>();
        var attendanceSessions = services.GetRequiredService<IAttendanceSessionRepository>();
        var apiClients = services.GetRequiredService<IApiClientRepository>();
        var overtime = services.GetRequiredService<IOvertimeRepository>();
        var overtimePhotos = services.GetRequiredService<IOvertimePhotoStorage>();
        var leaveApplications = services.GetRequiredService<ILeaveApplicationRepository>();
        var shifts = services.GetRequiredService<IShiftRepository>();
        var teams = services.GetRequiredService<ITeamRepository>();
        var teamMemberships = services.GetRequiredService<ITeamMembershipRepository>();
        await DbSeeder.SeedAsync(organizations, users, memberships, claims, leaveTypes, policies, projects, attendance, attendanceApprovalRequests, attendanceSessions, apiClients, overtime, overtimePhotos, leaveApplications, shifts, teams, teamMemberships);

        // Demo payslips go through the real payroll services, which read the
        // tenant and the actor from ICurrentUser — so they run in their own
        // scope whose HttpContext carries the demo org's Owner.
        using var payrollScope = app.Services.CreateScope();
        var payrollServices = payrollScope.ServiceProvider;
        payrollServices.GetRequiredService<IHttpContextAccessor>().HttpContext =
            new DefaultHttpContext { User = DemoPayrollSeeder.DemoOwner(), RequestServices = payrollServices };
        try
        {
            await DemoPayrollSeeder.SeedAsync(
                payrollServices.GetRequiredService<IEmployeeProfileRepository>(),
                payrollServices.GetRequiredService<IOrganizationMembershipRepository>(),
                payrollServices.GetRequiredService<IPayrollCompanyInfoRepository>(),
                payrollServices.GetRequiredService<IPayrollRunService>(),
                payrollServices.GetRequiredService<ILoggerFactory>().CreateLogger("DemoPayrollSeeder"));
        }
        catch (Exception ex)
        {
            // Demo data must never stop the API from starting.
            app.Logger.LogWarning(ex, "Demo payroll seeding failed");
        }
        finally
        {
            payrollServices.GetRequiredService<IHttpContextAccessor>().HttpContext = null;
        }
    }
}

app.Run();

// Per real client, through nginx — not the connection, which is nginx itself
// for everyone (that made each limit one bucket for the whole app).
static string GetClientPartitionKey(HttpContext context, string policyName)
{
    // An IPv6 client by its /64, as LoginGuard counts it — one client holds it whole.
    var ip = AltomateHR.Api.Common.ClientIp.Of(context);
    return $"{policyName}:{(ip is null ? "unknown" : AltomateHR.Api.Modules.Auth.LoginGuard.IpKey(ip))}";
}

public partial class Program { }

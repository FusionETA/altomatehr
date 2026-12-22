using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Accounts.Entities;
using AltomateHR.Api.Modules.ApiKeys.Entities;
using AltomateHR.Api.Modules.Attendance.Entities;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Audit.Entities;
using AltomateHR.Api.Modules.Claims.Entities;
using AltomateHR.Api.Modules.Documents.Entities;
using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Holidays.Entities;
using AltomateHR.Api.Modules.Notifications.Entities;
using AltomateHR.Api.Modules.Organizations.Entities;
using AltomateHR.Api.Modules.Overtime.Entities;
using AltomateHR.Api.Modules.Partners.Entities;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.PayrollVault;
using AltomateHR.Api.Modules.PayrollVault.Entities;
using AltomateHR.Api.Modules.Policies.Entities;
using AltomateHR.Api.Modules.Projects.Entities;
using AltomateHR.Api.Modules.Shifts.Entities;
using AltomateHR.Api.Modules.Teams.Entities;
using AltomateHR.Api.Modules.Xero.Entities;
using AltomateHR.Api.Modules.Fah.Entities;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Data;

public partial class AppDbContext : DbContext
{
    private readonly ICurrentUser _currentUser;

    // The request's employee scope (a policy-limited admin). Unlimited when
    // absent — background jobs, seeding, and tests that build the context.
    private readonly IEmployeeScope _scope;

    // `vaultKeys`: which company key this request may seal and unseal Payroll
    // Vault rows with (AppDbContext.Vault.cs). Absent in most tests, where no
    // company has the vault.
    public AppDbContext(
        DbContextOptions<AppDbContext> options, ICurrentUser currentUser, IEmployeeScope? scope = null,
        IVaultKeyAccess? vaultKeys = null)
        : base(options)
    {
        _currentUser = currentUser;
        _scope = scope ?? new EmployeeScope();
        _vaultKeys = vaultKeys;
    }

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Modules.TeamChat.Entities.TeamChatDailyPost> TeamChatDailyPosts => Set<Modules.TeamChat.Entities.TeamChatDailyPost>();
    // Platform configuration spanning companies (like Organization): NOT
    // tenant-scoped, no query filter. Only superadmin endpoints and the
    // senders read it, always naming the company.
    public DbSet<Modules.TeamChat.Entities.WhatsAppNotificationGroup> WhatsAppNotificationGroups => Set<Modules.TeamChat.Entities.WhatsAppNotificationGroup>();
    public DbSet<Claim> Claims => Set<Claim>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    // Not tenant-scoped on purpose — see SupportAuditLog.
    public DbSet<SupportAuditLog> SupportAuditLogs => Set<SupportAuditLog>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<PasswordResetOtp> PasswordResetOtps => Set<PasswordResetOtp>();
    public DbSet<User> Users => Set<User>();
    public DbSet<OrganizationMembership> OrganizationMemberships => Set<OrganizationMembership>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectManager> ProjectManagers => Set<ProjectManager>();
    public DbSet<ProjectGeofencePoint> ProjectGeofencePoints => Set<ProjectGeofencePoint>();
    public DbSet<ProjectAllowedIp> ProjectAllowedIps => Set<ProjectAllowedIp>();
    public DbSet<ChartOfAccount> ChartOfAccounts => Set<ChartOfAccount>();
    public DbSet<AttendanceRecord> AttendanceRecords => Set<AttendanceRecord>();
    public DbSet<AttendanceSession> AttendanceSessions => Set<AttendanceSession>();
    public DbSet<AttendanceBreak> AttendanceBreaks => Set<AttendanceBreak>();
    public DbSet<AttendanceApprovalRequest> AttendanceApprovalRequests => Set<AttendanceApprovalRequest>();
    public DbSet<LeaveType> LeaveTypes => Set<LeaveType>();
    public DbSet<LeaveTypeDaysChange> LeaveTypeDaysChanges => Set<LeaveTypeDaysChange>();
    public DbSet<LeaveApplication> LeaveApplications => Set<LeaveApplication>();
    public DbSet<LeaveEntitlement> LeaveEntitlements => Set<LeaveEntitlement>();
    public DbSet<LeaveCreditRequest> LeaveCreditRequests => Set<LeaveCreditRequest>();
    public DbSet<LeaveCredit> LeaveCredits => Set<LeaveCredit>();
    public DbSet<OvertimeRequest> OvertimeRequests => Set<OvertimeRequest>();
    public DbSet<EmployeePolicy> EmployeePolicies => Set<EmployeePolicy>();
    public DbSet<PolicyLeaveEntitlement> PolicyLeaveEntitlements => Set<PolicyLeaveEntitlement>();
    public DbSet<OvertimeType> OvertimeTypes => Set<OvertimeType>();
    public DbSet<PolicyOvertimeRate> PolicyOvertimeRates => Set<PolicyOvertimeRate>();
    public DbSet<Shift> Shifts => Set<Shift>();
    public DbSet<Holiday> Holidays => Set<Holiday>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<TeamMembership> TeamMemberships => Set<TeamMembership>();
    public DbSet<TeamApprovalOverride> TeamApprovalOverrides => Set<TeamApprovalOverride>();
    public DbSet<XeroConnection> XeroConnections => Set<XeroConnection>();
    public DbSet<XeroOAuthState> XeroOAuthStates => Set<XeroOAuthState>();
    // Platform-level, set by the superadmin: deliberately NOT company-filtered.
    public DbSet<XeroApp> XeroApps => Set<XeroApp>();
    public DbSet<XeroOwnerSetting> XeroOwnerSettings => Set<XeroOwnerSetting>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<FahConversation> FahConversations => Set<FahConversation>();
    public DbSet<FahAttachment> FahAttachments => Set<FahAttachment>();

    // Not ITenantScoped, so it gets no global query filter — that is the point.
    // See MasterKey: provisioning cannot require a credential that already
    // belongs to the organization it is about to create.
    public DbSet<Modules.Provisioning.MasterKey> MasterKeys => Set<Modules.Provisioning.MasterKey>();
    public DbSet<ApiKeyAuditLog> ApiKeyAuditLogs => Set<ApiKeyAuditLog>();
    // Also not tenant-scoped: superadmins read it across companies, and a
    // background worker saves it with no current org to stamp.
    public DbSet<Modules.ApiMonitoring.Entities.ApiRequestLog> ApiRequestLogs =>
        Set<Modules.ApiMonitoring.Entities.ApiRequestLog>();
    // User activity (Modules/Activity): not tenant-scoped either, for the same
    // reasons — Fusioneta superadmins read it across companies, and the writer
    // saves it with no current org. OrganizationId is set explicitly instead.
    public DbSet<Modules.Activity.Entities.UserSession> UserSessions =>
        Set<Modules.Activity.Entities.UserSession>();
    public DbSet<Modules.Activity.Entities.UserActivityEvent> UserActivityEvents =>
        Set<Modules.Activity.Entities.UserActivityEvent>();
    public DbSet<ApiClient> ApiClients => Set<ApiClient>();
    public DbSet<EmployeeProfile> EmployeeProfiles => Set<EmployeeProfile>();
    public DbSet<EmployeeTransfer> EmployeeTransfers => Set<EmployeeTransfer>();
    public DbSet<EmploymentPeriod> EmploymentPeriods => Set<EmploymentPeriod>();
    public DbSet<EmployeeLoan> EmployeeLoans => Set<EmployeeLoan>();
    public DbSet<EmployeeLoanRepayment> EmployeeLoanRepayments => Set<EmployeeLoanRepayment>();
    public DbSet<SalaryChange> SalaryChanges => Set<SalaryChange>();
    public DbSet<PayrollPortalCredential> PayrollPortalCredentials => Set<PayrollPortalCredential>();
    public DbSet<PayrollSettings> PayrollSettings => Set<PayrollSettings>();
    public DbSet<PayrollCompanyInfo> PayrollCompanyInfos => Set<PayrollCompanyInfo>();
    public DbSet<PayrollRun> PayrollRuns => Set<PayrollRun>();
    public DbSet<Payslip> Payslips => Set<Payslip>();
    public DbSet<PayslipLineItem> PayslipLineItems => Set<PayslipLineItem>();
    public DbSet<PayslipPasswordHistory> PayslipPasswordHistories => Set<PayslipPasswordHistory>();
    public DbSet<VaultCompanyKey> VaultCompanyKeys => Set<VaultCompanyKey>();
    public DbSet<VaultUserKey> VaultUserKeys => Set<VaultUserKey>();
    // Sealed copies of unlocked session keys, so they survive a restart. NOT
    // tenant-scoped (like RefreshToken): written by a background writer and
    // read at /auth/refresh, before any company is current.
    public DbSet<Modules.PayrollVault.Entities.VaultSessionKey> VaultSessionKeys => Set<Modules.PayrollVault.Entities.VaultSessionKey>();
    public DbSet<PayrollRunAdjustment> PayrollRunAdjustments => Set<PayrollRunAdjustment>();
    public DbSet<PayrollRunClaim> PayrollRunClaims => Set<PayrollRunClaim>();
    public DbSet<PayrollRunMember> PayrollRunMembers => Set<PayrollRunMember>();
    public DbSet<UnpaidLeaveSettlement> UnpaidLeaveSettlements => Set<UnpaidLeaveSettlement>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<Modules.Announcements.Entities.Announcement> Announcements => Set<Modules.Announcements.Entities.Announcement>();
    public DbSet<Modules.NotificationSettings.Entities.NotificationSetting> NotificationSettings => Set<Modules.NotificationSettings.Entities.NotificationSetting>();
    public DbSet<Modules.DocumentExpiry.Entities.DocumentExpiryReminder> DocumentExpiryReminders => Set<Modules.DocumentExpiry.Entities.DocumentExpiryReminder>();
    public DbSet<WebPushSubscription> WebPushSubscriptions => Set<WebPushSubscription>();
    public DbSet<DocumentTemplate> DocumentTemplates => Set<DocumentTemplate>();
    public DbSet<GeneratedDocument> GeneratedDocuments => Set<GeneratedDocument>();
    public DbSet<OrganizationSignature> OrganizationSignatures => Set<OrganizationSignature>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var audit = modelBuilder.Entity<AuditLog>();
        // One composite index does both jobs: its uniqueness serialises
        // concurrent appends without an advisory lock (two writers racing for
        // the same seq means one insert fails and retries), and it is the order
        // the feed reads in, with Seq as the cursor.
        audit.HasIndex(a => new { a.OrganizationId, a.Seq })
            .IsUnique()
            .HasDatabaseName("IX_AuditLogs_Org_Seq_Desc");
        audit.HasIndex(a => a.Action);
        audit.HasIndex(a => a.CreatedAt);

        var claim = modelBuilder.Entity<Claim>();
        claim.HasIndex(c => c.ClaimNumber).IsUnique();
        claim.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
        claim.Property(c => c.ClaimType).HasConversion<string>().HasMaxLength(20);
        claim.Property(c => c.PaymentType).HasConversion<string>().HasMaxLength(20);
        claim.Property(c => c.Category).HasConversion<string>().HasMaxLength(20);
        claim.Property(c => c.MileageUnitUsed).HasConversion<string>().HasMaxLength(20);
        claim.Property(c => c.XeroSyncStatus).HasConversion<string>().HasMaxLength(20);
        claim.Property(c => c.Settlement).HasConversion<string>().HasMaxLength(20);

        // A Xero bill belongs to exactly one claim, so a duplicate id means a
        // double-push and the database should refuse it rather than leave two
        // claims pointing at one bill. Filtered to non-null by MySQL's own
        // treatment of nulls in unique indexes.
        claim.HasIndex(c => c.XeroBillId).IsUnique();

        // The daily team-chat summary: one row per day posted, the day its key.
        modelBuilder.Entity<Modules.TeamChat.Entities.TeamChatDailyPost>().HasKey(p => p.Day);
        modelBuilder.Entity<Modules.PayrollVault.Entities.VaultSessionKey>()
            .HasIndex(k => new { k.SessionId, k.OrganizationId, k.UserId, k.Personal }).IsUnique();
        modelBuilder.Entity<Modules.PayrollVault.Entities.VaultSessionKey>()
            .HasIndex(k => new { k.OrganizationId, k.UserId });
        modelBuilder.Entity<Organization>().HasIndex(o => o.WhatsAppGroupId);

        modelBuilder.Entity<Organization>()
            .Property(o => o.MileageUnit)
            .HasConversion<string>()
            .HasMaxLength(20);
        modelBuilder.Entity<Organization>()
            .Property(o => o.Plan).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<Organization>()
            .Property(o => o.ClaimSettlementRoute).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<Organization>()
            .Property(o => o.XeroBillStage).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<Organization>()
            .Property(o => o.Tier).HasConversion<string>().HasMaxLength(20);

        modelBuilder.Entity<RefreshToken>().HasIndex(t => t.Token).IsUnique();
        // Looked up by email when redeeming a code, and by user when invalidating.
        // NOT unique — a user accumulates consumed/expired rows over time.
        modelBuilder.Entity<PasswordResetOtp>().HasIndex(o => o.Email);
        modelBuilder.Entity<PasswordResetOtp>().HasIndex(o => o.UserId);
        modelBuilder.Entity<User>().HasIndex(u => u.Email).IsUnique();
        modelBuilder.Entity<OrganizationMembership>().HasIndex(m => new { m.OrganizationId, m.UserId }).IsUnique();
        modelBuilder.Entity<OrganizationMembership>().HasIndex(m => m.UserId);
        modelBuilder.Entity<ChartOfAccount>().HasIndex(a => new { a.OrganizationId, a.XeroAccountId });
        modelBuilder.Entity<Project>().HasIndex(p => new { p.OrganizationId, p.XeroProjectId });

        var attendance = modelBuilder.Entity<AttendanceRecord>();
        attendance.HasIndex(r => new { r.EmployeeId, r.Date }).IsUnique();  // one row per employee per day
        attendance.HasIndex(r => new { r.Status, r.Date });
        attendance.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);

        var attendanceSession = modelBuilder.Entity<AttendanceSession>();
        attendanceSession.HasIndex(s => s.AttendanceRecordId);
        attendanceSession.HasIndex(s => new { s.AttendanceRecordId, s.EndedAt });
        attendanceSession.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);

        var attendanceBreak = modelBuilder.Entity<AttendanceBreak>();
        attendanceBreak.HasIndex(b => b.AttendanceSessionId);
        attendanceBreak.HasIndex(b => new { b.AttendanceSessionId, b.EndedAt });
        attendanceBreak.HasIndex(b => b.AttendanceRecordId);

        var approvalRequest = modelBuilder.Entity<AttendanceApprovalRequest>();
        approvalRequest.Property(a => a.Kind).HasConversion<string>().HasMaxLength(20);
        approvalRequest.Property(a => a.ApprovalStatus).HasConversion<string>().HasMaxLength(20);
        approvalRequest.HasIndex(a => a.AttendanceRecordId);
        approvalRequest.HasIndex(a => a.AttendanceBreakId);
        approvalRequest.HasIndex(a => new { a.ApprovalStatus, a.Kind });
        approvalRequest.HasIndex(a => new { a.EmployeeId, a.SubmittedAt });

        modelBuilder.Entity<LeaveType>().HasIndex(t => new { t.OrganizationId, t.Code }).IsUnique();
        modelBuilder.Entity<LeaveType>()
            .Property(t => t.AccrualMethod).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<LeaveType>()
            .Property(t => t.EligibleGender).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<LeaveType>()
            .HasMany(t => t.DaysChanges)
            .WithOne()
            .HasForeignKey(c => c.LeaveTypeId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<LeaveTypeDaysChange>()
            .HasIndex(c => new { c.LeaveTypeId, c.FromYear }).IsUnique();
        modelBuilder.Entity<LeaveType>()
            .Property(t => t.DaysSource).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<LeaveType>()
            .Property(t => t.GrantLimit).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<LeaveType>()
            .Property(t => t.GrantRule).HasConversion<string>().HasMaxLength(20);

        var creditRequest = modelBuilder.Entity<LeaveCreditRequest>();
        creditRequest.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        creditRequest.HasIndex(r => new { r.OrganizationId, r.Status });
        creditRequest.HasIndex(r => new { r.EmployeeId, r.WorkedDate });

        var credit = modelBuilder.Entity<LeaveCredit>();
        credit.Property(c => c.Source).HasConversion<string>().HasMaxLength(20);
        credit.HasIndex(c => new { c.EmployeeId, c.LeaveTypeId });
        // One credit per approved request: a second approval of the same
        // request fails here instead of granting its days twice.
        credit.HasIndex(c => c.RequestId).IsUnique();


        modelBuilder.Entity<LeaveApplication>()
            .Property(a => a.Duration).HasConversion<string>().HasMaxLength(20);

        var entitlement = modelBuilder.Entity<LeaveEntitlement>();
        // One row per employee per type per year — the rollover relies on this
        // to stay idempotent (re-running must update, never duplicate).
        entitlement.HasIndex(e => new { e.OrganizationId, e.EmployeeId, e.LeaveTypeId, e.Year }).IsUnique();
        entitlement.HasIndex(e => e.Year);
        // The monthly sweep looks up "carried, not yet expired" rows.
        entitlement.HasIndex(e => new { e.CarriedExpired, e.CarriedExpiresAt });
        entitlement.Property(e => e.AccrualMethod).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<LeaveApplication>()
            .Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<LeaveApplication>()
            .Property(a => a.CancellationStatus).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<LeaveApplication>().HasIndex(a => a.EmployeeId);

        var overtime = modelBuilder.Entity<OvertimeRequest>();
        overtime.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        overtime.HasIndex(r => r.EmployeeId);
        overtime.HasIndex(r => new { r.Status, r.WorkDate });

        var policy = modelBuilder.Entity<EmployeePolicy>();
        policy.HasIndex(p => new { p.OrganizationId, p.Name }).IsUnique();
        policy.Property(p => p.SalaryType).HasConversion<string>().HasMaxLength(20);
        policy.Property(p => p.OtMethod).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<PolicyLeaveEntitlement>()
            .Property(e => e.AccrualMethod).HasConversion<string>().HasMaxLength(20);
        modelBuilder.Entity<PolicyLeaveEntitlement>()
            .HasIndex(e => new { e.PolicyId, e.LeaveTypeId, e.EffectiveFromYear }).IsUnique();

        var otType = modelBuilder.Entity<OvertimeType>();
        otType.Property(t => t.Kind).HasConversion<string>().HasMaxLength(20);
        otType.HasIndex(t => new { t.OrganizationId, t.Kind });
        modelBuilder.Entity<PolicyOvertimeRate>()
            .HasIndex(r => new { r.PolicyId, r.OvertimeTypeId }).IsUnique();

        modelBuilder.Entity<Shift>().HasIndex(s => new { s.ProjectId, s.Name }).IsUnique();
        modelBuilder.Entity<Shift>().HasIndex(s => new { s.ProjectId, s.IsDefault });

        // One holiday per (org, date, scope) — the DB is the real guarantee against
        // duplicate holidays; the service-level clash check is just for a nicer error.
        // Also serves the by-date lookup. NOTE: MySQL treats NULLs as distinct, so a
        // NULL ProjectId (org-wide holiday) is NOT deduped at the DB — that case still
        // leans on the service check. Project-scoped holidays are fully enforced.
        modelBuilder.Entity<Holiday>().HasIndex(h => new { h.OrganizationId, h.Date, h.ProjectId }).IsUnique();
        modelBuilder.Entity<Holiday>().HasIndex(h => h.ProjectId);

        modelBuilder.Entity<Team>().HasIndex(t => new { t.ProjectId, t.Name }).IsUnique();
        modelBuilder.Entity<TeamMembership>().HasIndex(m => new { m.TeamId, m.EmployeeId }).IsUnique();
        modelBuilder.Entity<TeamMembership>().HasIndex(m => m.EmployeeId);
        modelBuilder.Entity<TeamApprovalOverride>()
            .HasIndex(o => new { o.TeamId, o.EmployeeId, o.Layer }).IsUnique();

        // Mirrors the legacy unique(projectId, userId) — one row per manager per
        // project, so a re-run of the migration can't duplicate an assignment.
        modelBuilder.Entity<ProjectManager>().HasIndex(m => new { m.ProjectId, m.UserId }).IsUnique();
        modelBuilder.Entity<ProjectManager>().HasIndex(m => m.UserId);
        modelBuilder.Entity<ProjectGeofencePoint>().HasIndex(g => new { g.ProjectId, g.SortOrder });
        modelBuilder.Entity<ProjectAllowedIp>().HasIndex(a => a.ProjectId);

        modelBuilder.Entity<XeroConnection>().HasIndex(c => c.OrganizationId).IsUnique();
        modelBuilder.Entity<XeroConnection>().HasIndex(c => c.TenantId);
        modelBuilder.Entity<XeroOAuthState>().HasIndex(s => s.State).IsUnique();
        modelBuilder.Entity<XeroOwnerSetting>().HasIndex(s => s.OwnerUserId).IsUnique();
        modelBuilder.Entity<XeroOwnerSetting>().Property(s => s.Choice).HasConversion<string>().HasMaxLength(20);

        modelBuilder.Entity<ApiKey>().HasIndex(k => k.TokenHash).IsUnique();  // the per-request lookup
        modelBuilder.Entity<ApiKey>().HasIndex(k => k.OrganizationId);
        modelBuilder.Entity<ApiKeyAuditLog>().HasIndex(l => new { l.ApiKeyId, l.CreatedAt });

        // CreatedAt alone serves the nightly purge and an unfiltered range; the
        // others serve the monitoring screen's filters.
        var requestLog = modelBuilder.Entity<Modules.ApiMonitoring.Entities.ApiRequestLog>();
        requestLog.HasIndex(l => l.CreatedAt);
        requestLog.HasIndex(l => new { l.Route, l.CreatedAt });
        requestLog.HasIndex(l => new { l.OrganizationId, l.CreatedAt });
        requestLog.HasIndex(l => new { l.StatusCode, l.CreatedAt });

        // User activity. Sessions: newest-first list, per person, per company,
        // "online now" off LastSeenAt (also the purge). Events: a session's
        // timeline, and CreatedAt for the purge.
        var userSession = modelBuilder.Entity<Modules.Activity.Entities.UserSession>();
        userSession.HasIndex(s => s.StartedAt);
        userSession.HasIndex(s => new { s.UserId, s.StartedAt });
        userSession.HasIndex(s => new { s.OrganizationId, s.StartedAt });
        userSession.HasIndex(s => s.LastSeenAt);
        var activityEvent = modelBuilder.Entity<Modules.Activity.Entities.UserActivityEvent>();
        activityEvent.Property(e => e.Kind).HasConversion<string>().HasMaxLength(10);
        activityEvent.HasIndex(e => new { e.SessionId, e.CreatedAt });
        activityEvent.HasIndex(e => e.CreatedAt);

        // ApiClient (partner-app registry) is GLOBAL config — not tenant-scoped, so no
        // query filter. Name is the launch slug (unique); SecretHash is the per-request
        // client lookup.
        modelBuilder.Entity<ApiClient>().HasIndex(c => c.Name).IsUnique();
        modelBuilder.Entity<ApiClient>().HasIndex(c => c.SecretHash);

        // EmployeeProfile — one rich per-org record per user (the monolith's PayrollProfile).
        var profile = modelBuilder.Entity<EmployeeProfile>();
        profile.HasIndex(p => new { p.OrganizationId, p.UserId }).IsUnique();
        profile.Property(p => p.Gender).HasConversion<string>().HasMaxLength(20);
        profile.Property(p => p.IdType).HasConversion<string>().HasMaxLength(20);
        profile.Property(p => p.MaritalStatus).HasConversion<string>().HasMaxLength(20);
        profile.Property(p => p.EmploymentStatus).HasConversion<string>().HasMaxLength(30);
        profile.Property(p => p.SocsoScheme).HasConversion<string>().HasMaxLength(40);
        profile.Property(p => p.SpecialTaxScheme).HasConversion<string>().HasMaxLength(30);
        profile.Property(p => p.PaymentMethod).HasConversion<string>().HasMaxLength(20);

        // EmployeeTransfer — the employee screen asks "is one pending for this
        // person?"; the daily job asks "which are due?".
        var transfer = modelBuilder.Entity<EmployeeTransfer>();
        transfer.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
        transfer.HasIndex(t => new { t.OrganizationId, t.UserId, t.Status });
        transfer.HasIndex(t => new { t.Status, t.EffectiveDate });

        // EmploymentPeriod — read per person, and "the open one" per (org, person).
        modelBuilder.Entity<EmploymentPeriod>().HasIndex(p => new { p.OrganizationId, p.UserId, p.LeaveDate });

        // Payroll config — exactly one row per org, so the tenant column is the
        // unique key rather than merely an index.
        // One run can only ever be the journal it posted.
        modelBuilder.Entity<PayrollRun>()
            .HasIndex(r => r.XeroManualJournalId)
            .IsUnique();
        modelBuilder.Entity<PayrollRun>()
            .Property(r => r.XeroSyncStatus).HasConversion<string>().HasMaxLength(20);

        // One saved login per portal per org.
        var portalCredential = modelBuilder.Entity<PayrollPortalCredential>();
        portalCredential.HasIndex(c => new { c.OrganizationId, c.Portal }).IsUnique();
        portalCredential.Property(c => c.Portal).HasConversion<string>().HasMaxLength(20);

        var salaryChange = modelBuilder.Entity<SalaryChange>();
        salaryChange.HasIndex(c => new { c.EmployeeProfileId, c.EffectiveDate });
        salaryChange.HasIndex(c => new { c.OrganizationId, c.EffectiveDate });
        salaryChange.Property(c => c.Reason).HasConversion<string>().HasMaxLength(20);
        salaryChange.Property(c => c.PreviousSalaryType).HasConversion<string>().HasMaxLength(20);
        salaryChange.Property(c => c.NewSalaryType).HasConversion<string>().HasMaxLength(20);

        var loan = modelBuilder.Entity<EmployeeLoan>();
        loan.HasIndex(l => new { l.OrganizationId, l.Status });
        loan.HasIndex(l => l.EmployeeProfileId);
        loan.Property(l => l.Mode).HasConversion<string>().HasMaxLength(20);
        loan.Property(l => l.Status).HasConversion<string>().HasMaxLength(20);
        // A database default, so loans recorded before the type existed read
        // as loans.
        loan.Property(l => l.Type).HasConversion<string>().HasMaxLength(20)
            .HasDefaultValue(EmployeeLoanType.LOAN);
        loan.HasMany(l => l.OutsideRepayments).WithOne()
            .HasForeignKey(r => r.EmployeeLoanId)
            .OnDelete(DeleteBehavior.Cascade);

        var payrollSettings = modelBuilder.Entity<PayrollSettings>();
        payrollSettings.HasIndex(s => s.OrganizationId).IsUnique();
        payrollSettings.Property(s => s.WorkingDaysRule).HasConversion<string>().HasMaxLength(20);

        // Payroll Vault: a protected row's sealed blob is its concurrency token.
        // A background job that loaded a row can't then write its older copy over
        // what a request saved meanwhile (the job skips that row and retries).
        // For a company without the vault the column is always null, so nothing
        // changes for it.
        modelBuilder.Entity<Payslip>().Property(x => x.VaultSealed).IsConcurrencyToken();
        modelBuilder.Entity<PayslipLineItem>().Property(x => x.VaultSealed).IsConcurrencyToken();
        modelBuilder.Entity<PayrollRun>().Property(x => x.VaultSealed).IsConcurrencyToken();
        modelBuilder.Entity<PayrollRunAdjustment>().Property(x => x.VaultSealed).IsConcurrencyToken();
        modelBuilder.Entity<SalaryChange>().Property(x => x.VaultSealed).IsConcurrencyToken();
        modelBuilder.Entity<EmployeeProfile>().Property(x => x.VaultSealed).IsConcurrencyToken();

        // Payroll Vault: one company key per org, one key pair per person per org.
        modelBuilder.Entity<VaultCompanyKey>().HasIndex(k => k.OrganizationId).IsUnique();
        modelBuilder.Entity<VaultUserKey>().HasIndex(k => new { k.OrganizationId, k.UserId }).IsUnique();

        var companyInfo = modelBuilder.Entity<PayrollCompanyInfo>();
        companyInfo.HasIndex(c => c.OrganizationId).IsUnique();
        companyInfo.Property(c => c.DeclarantIdType).HasConversion<string>().HasMaxLength(20);

        // Payroll runs — a month can hold several (one per staff group), each
        // with its own number, so two runs started at the same moment can't
        // both become the month's run 1. What is also unique is a person
        // within a month: see the Payslip and PayrollRunMember indexes below.
        var payrollRun = modelBuilder.Entity<PayrollRun>();
        payrollRun.HasIndex(r => new { r.OrganizationId, r.PeriodYear, r.PeriodMonth, r.RunNumber }).IsUnique();
        payrollRun.HasIndex(r => new { r.OrganizationId, r.Status });
        payrollRun.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        payrollRun.Property(r => r.Source).HasConversion<string>().HasMaxLength(20);

        // One payslip per (run, employee). The unique index is what stops a
        // half-failed regeneration from leaving two payslips for one person.
        var payslip = modelBuilder.Entity<Payslip>();
        payslip.HasIndex(p => new { p.PayrollRunId, p.EmployeeProfileId }).IsUnique();
        // One payslip per person per MONTH, across every run of that month —
        // what lets a month hold several runs without anyone being paid twice.
        payslip.HasIndex(p => new { p.OrganizationId, p.PeriodYear, p.PeriodMonth, p.EmployeeProfileId }).IsUnique();
        // The YTD read walks the year's payslips per employee, so this is the
        // index it needs; the run's own detail page uses the unique one above.
        payslip.HasIndex(p => new { p.OrganizationId, p.EmployeeProfileId });
        payslip.Property(p => p.SnapshotSalaryType).HasConversion<string>().HasMaxLength(20);

        var lineItem = modelBuilder.Entity<PayslipLineItem>();
        lineItem.HasIndex(li => li.PayslipId);

        // One adjustment per (run, employee). The unique index is the whole
        // contract: an admin's typed-in overtime has exactly one home, so two
        // concurrent saves collide rather than quietly producing two rows that
        // generation would then apply twice.
        var adjustment = modelBuilder.Entity<PayrollRunAdjustment>();
        adjustment.HasIndex(a => new { a.PayrollRunId, a.EmployeeProfileId }).IsUnique();

        // A claim can sit on at most ONE run, ever — reimbursing it twice is
        // paying it twice. Unique on the claim alone rather than per run, and
        // deliberately not scoped to the org: a claim belongs to one org, so a
        // second org attaching it would be a bug worth failing loudly on.
        var runClaim = modelBuilder.Entity<PayrollRunClaim>();
        runClaim.HasIndex(c => c.ClaimId).IsUnique();
        runClaim.HasIndex(c => c.PayrollRunId);

        // The admin's chosen roster for a run. One row per (run, employee) — the
        // unique index stops a double-insert leaving someone on the run twice.
        var runMember = modelBuilder.Entity<PayrollRunMember>();
        runMember.HasIndex(m => new { m.PayrollRunId, m.EmployeeProfileId }).IsUnique();
        // And one run per person per month: two runs of a month can't both
        // hold the same person, even if two admins pick them at once.
        runMember.HasIndex(m => new { m.OrganizationId, m.PeriodYear, m.PeriodMonth, m.EmployeeProfileId }).IsUnique();

        // Which payslip settled which unpaid leave — read by year, rebuilt by run.
        var settlement = modelBuilder.Entity<UnpaidLeaveSettlement>();
        settlement.HasIndex(s => new { s.OrganizationId, s.PeriodYear });
        settlement.HasIndex(s => s.PayrollRunId);
        lineItem.Property(li => li.Kind).HasConversion<string>().HasMaxLength(20);
        profile.Property(p => p.SalaryType).HasConversion<string>().HasMaxLength(20);

        var notification = modelBuilder.Entity<Notification>();
        notification.Property(n => n.Type).HasConversion<string>().HasMaxLength(30);
        // The bell's two queries: "my recent notifications" and "my unread count".
        notification.HasIndex(n => new { n.UserId, n.CreatedAt });
        notification.HasIndex(n => new { n.UserId, n.ReadAt });
        // "Who has read the announcement": its bell rows.
        notification.HasIndex(n => n.AnnouncementId);

        // Announcements (sent through FAH): one row per company per send.
        var announcement = modelBuilder.Entity<Modules.Announcements.Entities.Announcement>();
        announcement.Property(a => a.Channels).HasConversion<string>().HasMaxLength(20);
        announcement.Property(a => a.CreatedVia).HasConversion<string>().HasMaxLength(20);
        announcement.HasIndex(a => new { a.OrganizationId, a.CreatedAt });
        announcement.HasIndex(a => new { a.OrganizationId, a.GroupId });

        // Settings → Notifications: one row per company per notification.
        var notificationSetting = modelBuilder.Entity<Modules.NotificationSettings.Entities.NotificationSetting>();
        notificationSetting.Property(s => s.Kind).HasConversion<string>().HasMaxLength(40);
        notificationSetting.HasIndex(s => new { s.OrganizationId, s.Kind }).IsUnique();

        // Each expiry reminder once per (person, document, date, stage, days left).
        var expiryReminder = modelBuilder.Entity<Modules.DocumentExpiry.Entities.DocumentExpiryReminder>();
        expiryReminder.Property(r => r.Document).HasConversion<string>().HasMaxLength(20);
        expiryReminder.Property(r => r.Stage).HasConversion<string>().HasMaxLength(20);
        expiryReminder.HasIndex(r => new { r.OrganizationId, r.UserId, r.Document, r.ExpiryDate, r.Stage, r.DaysLeft }).IsUnique();

        // A re-subscribing browser upserts by Endpoint — see WebPushSubscriptionRepository.
        modelBuilder.Entity<WebPushSubscription>().HasIndex(s => s.Endpoint).IsUnique();
        modelBuilder.Entity<WebPushSubscription>().HasIndex(s => s.UserId);

        // HR letters (Documents module).
        var documentTemplate = modelBuilder.Entity<DocumentTemplate>();
        documentTemplate.Property(t => t.Category).HasConversion<string>().HasMaxLength(20);
        documentTemplate.Property(t => t.Body).HasColumnType("longtext");
        documentTemplate.HasIndex(t => t.OrganizationId);

        var generatedDocument = modelBuilder.Entity<GeneratedDocument>();
        generatedDocument.Property(d => d.Category).HasConversion<string>().HasMaxLength(20);
        generatedDocument.Property(d => d.ValuesJson).HasColumnType("longtext");
        // The two reads: one employee's letters, newest first.
        generatedDocument.HasIndex(d => new { d.OrganizationId, d.EmployeeUserId, d.CreatedAt });

        // Saved letter signatures (Settings → Organization). The one read: a
        // company's active signatures.
        modelBuilder.Entity<OrganizationSignature>().HasIndex(sg => new { sg.OrganizationId, sg.RemovedAt });

        // ---- Multi-tenant global query filters ----
        // Employee-keyed rows also carry the request's EMPLOYEE SCOPE (a
        // policy-limited admin — see IEmployeeScope): a no-op unless limited.
        // Every query on a tenant-scoped entity is auto-restricted to the current org.
        // When there's no current org (startup/seeding, or the unauthenticated login/refresh
        // calls), the filter is a no-op so those flows still work.
        modelBuilder.Entity<AuditLog>().HasQueryFilter(
            a => _currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Claim>().HasQueryFilter(
            c => (_currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(c.EmployeeId)));
        // User is global (not tenant-scoped) — a login account reaches its orgs
        // through OrganizationMembership, which carries the org filter instead.
        modelBuilder.Entity<OrganizationMembership>().HasQueryFilter(
            m => _currentUser.OrganizationId == null || m.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Project>().HasQueryFilter(
            p => _currentUser.OrganizationId == null || p.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<ChartOfAccount>().HasQueryFilter(
            a => _currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<AttendanceRecord>().HasQueryFilter(
            r => (_currentUser.OrganizationId == null || r.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(r.EmployeeId)));
        modelBuilder.Entity<AttendanceSession>().HasQueryFilter(
            s => (_currentUser.OrganizationId == null || s.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(s.EmployeeId)));
        modelBuilder.Entity<AttendanceBreak>().HasQueryFilter(
            b => (_currentUser.OrganizationId == null || b.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(b.EmployeeId)));
        modelBuilder.Entity<AttendanceApprovalRequest>().HasQueryFilter(
            a => (_currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(a.EmployeeId)));
        modelBuilder.Entity<LeaveType>().HasQueryFilter(
            t => _currentUser.OrganizationId == null || t.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<LeaveTypeDaysChange>().HasQueryFilter(
            c => _currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<LeaveApplication>().HasQueryFilter(
            a => (_currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(a.EmployeeId)));
        modelBuilder.Entity<LeaveEntitlement>().HasQueryFilter(
            e => (_currentUser.OrganizationId == null || e.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(e.EmployeeId)));
        modelBuilder.Entity<LeaveCreditRequest>().HasQueryFilter(
            r => (_currentUser.OrganizationId == null || r.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(r.EmployeeId)));
        modelBuilder.Entity<LeaveCredit>().HasQueryFilter(
            c => (_currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(c.EmployeeId)));
        modelBuilder.Entity<OvertimeRequest>().HasQueryFilter(
            r => (_currentUser.OrganizationId == null || r.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(r.EmployeeId)));
        modelBuilder.Entity<EmployeePolicy>().HasQueryFilter(
            p => _currentUser.OrganizationId == null || p.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<PolicyLeaveEntitlement>().HasQueryFilter(
            e => _currentUser.OrganizationId == null || e.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<OvertimeType>().HasQueryFilter(
            t => _currentUser.OrganizationId == null || t.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<PolicyOvertimeRate>().HasQueryFilter(
            r => _currentUser.OrganizationId == null || r.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Shift>().HasQueryFilter(
            s => _currentUser.OrganizationId == null || s.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Holiday>().HasQueryFilter(
            h => _currentUser.OrganizationId == null || h.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Team>().HasQueryFilter(
            t => _currentUser.OrganizationId == null || t.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<TeamMembership>().HasQueryFilter(
            m => _currentUser.OrganizationId == null || m.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<TeamApprovalOverride>().HasQueryFilter(
            o => _currentUser.OrganizationId == null || o.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<ProjectManager>().HasQueryFilter(
            m => _currentUser.OrganizationId == null || m.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<ProjectGeofencePoint>().HasQueryFilter(
            g => _currentUser.OrganizationId == null || g.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<ProjectAllowedIp>().HasQueryFilter(
            a => _currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<XeroConnection>().HasQueryFilter(
            c => _currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<XeroOAuthState>().HasQueryFilter(
            s => _currentUser.OrganizationId == null || s.OrganizationId == _currentUser.OrganizationId);
        // ApiKey is tenant-scoped for MANAGEMENT (an Owner only sees their org's keys). The
        // auth lookup by hash deliberately IgnoreQueryFilters() — it runs before any org is
        // known. ApiKeyAuditLog is NOT tenant-scoped (internal operational log).
        modelBuilder.Entity<ApiKey>().HasQueryFilter(
            k => _currentUser.OrganizationId == null || k.OrganizationId == _currentUser.OrganizationId);
        // A FAH chat belongs to one person in one company; FahRepository adds the person.
        modelBuilder.Entity<FahConversation>().HasQueryFilter(
            c => _currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<FahConversation>().HasIndex(c => new { c.OrganizationId, c.UserId, c.UpdatedAt });
        // An attached file, the same: FahAttachmentRepository adds the person.
        modelBuilder.Entity<FahAttachment>().HasQueryFilter(
            a => _currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<FahAttachment>().HasIndex(a => new { a.OrganizationId, a.UserId, a.ConversationId });
        modelBuilder.Entity<FahAttachment>().Property(a => a.Kind).HasConversion<string>().HasMaxLength(10);
        modelBuilder.Entity<EmployeeProfile>().HasQueryFilter(
            p => (_currentUser.OrganizationId == null || p.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(p.UserId)));
        modelBuilder.Entity<EmployeeTransfer>().HasQueryFilter(
            t => (_currentUser.OrganizationId == null || t.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(t.UserId)));
        modelBuilder.Entity<EmploymentPeriod>().HasQueryFilter(
            p => (_currentUser.OrganizationId == null || p.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(p.UserId)));
        modelBuilder.Entity<PayrollSettings>().HasQueryFilter(
            s => _currentUser.OrganizationId == null || s.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<VaultCompanyKey>().HasQueryFilter(
            k => _currentUser.OrganizationId == null || k.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<VaultUserKey>().HasQueryFilter(
            k => _currentUser.OrganizationId == null || k.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<EmployeeLoan>().HasQueryFilter(
            l => (_currentUser.OrganizationId == null || l.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(l.EmployeeProfileId)));
        modelBuilder.Entity<EmployeeLoanRepayment>().HasQueryFilter(
            r => _currentUser.OrganizationId == null || r.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<SalaryChange>().HasQueryFilter(
            c => (_currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(c.EmployeeProfileId)));
        modelBuilder.Entity<PayrollPortalCredential>().HasQueryFilter(
            c => _currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<PayrollCompanyInfo>().HasQueryFilter(
            c => _currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<PayrollRun>().HasQueryFilter(
            r => _currentUser.OrganizationId == null || r.OrganizationId == _currentUser.OrganizationId);
        // Payslip and PayslipLineItem carry their own OrganizationId rather than
        // inheriting the run's. The reference schema keys them off the employee
        // profile alone, which would leave both tables outside this filter.
        modelBuilder.Entity<Payslip>().HasQueryFilter(
            p => (_currentUser.OrganizationId == null || p.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(p.EmployeeProfileId)));
        modelBuilder.Entity<PayslipLineItem>().HasQueryFilter(
            li => _currentUser.OrganizationId == null || li.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<PayslipPasswordHistory>().HasQueryFilter(
            h => (_currentUser.OrganizationId == null || h.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(h.EmployeeProfileId)));
        modelBuilder.Entity<PayslipPasswordHistory>()
            .HasIndex(h => new { h.OrganizationId, h.EmployeeProfileId, h.UsedUntil });
        modelBuilder.Entity<PayrollRunAdjustment>().HasQueryFilter(
            a => (_currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(a.EmployeeProfileId)));
        modelBuilder.Entity<PayrollRunClaim>().HasQueryFilter(
            c => (_currentUser.OrganizationId == null || c.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(c.EmployeeProfileId)));
        modelBuilder.Entity<PayrollRunMember>().HasQueryFilter(
            m => (_currentUser.OrganizationId == null || m.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(m.EmployeeProfileId)));
        modelBuilder.Entity<UnpaidLeaveSettlement>().HasQueryFilter(
            s => (_currentUser.OrganizationId == null || s.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.ProfileIds == null || _scope.ProfileIds.Contains(s.EmployeeProfileId)));
        modelBuilder.Entity<Notification>().HasQueryFilter(
            n => _currentUser.OrganizationId == null || n.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Modules.Announcements.Entities.Announcement>().HasQueryFilter(
            a => _currentUser.OrganizationId == null || a.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Modules.NotificationSettings.Entities.NotificationSetting>().HasQueryFilter(
            s => _currentUser.OrganizationId == null || s.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<Modules.DocumentExpiry.Entities.DocumentExpiryReminder>().HasQueryFilter(
            r => _currentUser.OrganizationId == null || r.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<DocumentTemplate>().HasQueryFilter(
            t => _currentUser.OrganizationId == null || t.OrganizationId == _currentUser.OrganizationId);
        modelBuilder.Entity<OrganizationSignature>().HasQueryFilter(
            sg => _currentUser.OrganizationId == null || sg.OrganizationId == _currentUser.OrganizationId);
        // A letter is employee-keyed: a policy-limited admin sees only letters
        // for people in their scope.
        modelBuilder.Entity<GeneratedDocument>().HasQueryFilter(
            d => (_currentUser.OrganizationId == null || d.OrganizationId == _currentUser.OrganizationId)
                 && (_scope.UserIds == null || _scope.UserIds.Contains(d.EmployeeUserId)));
    }

    // SaveChanges / SaveChangesAsync are overridden in AppDbContext.Vault.cs:
    // they stamp the tenant (below), then seal Payroll Vault rows.

    // Auto-STAMP OrganizationId on newly-added tenant-scoped entities, so services never
    // have to remember to set it. (Seeding sets it explicitly, before any request context.)
    private void StampTenant()
    {
        var org = _currentUser.OrganizationId;
        if (string.IsNullOrEmpty(org)) return;

        foreach (var entry in ChangeTracker.Entries<ITenantScoped>())
        {
            if (entry.State == EntityState.Added && string.IsNullOrEmpty(entry.Entity.OrganizationId))
                entry.Entity.OrganizationId = org;
        }
    }
}

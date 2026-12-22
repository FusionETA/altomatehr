namespace AltomateHR.Api.Modules.Audit;

// The action vocabulary, namespaced "module.verb" so the feed can be grouped and
// filtered, and so a code stays greppable in the database long after the UI
// label has been reworded.
//
// Keep it CURATED. An audit log is only readable if it records things an admin
// would actually ask about — who changed the org's configuration — not every
// page view, form keystroke and cache miss.
public static class AuditActions
{
    // Org configuration
    public const string SettingsOrgUpdate = "settings.org.update";
    public const string SettingsOrgLogoUpdate = "settings.org.logo.update";
    public const string SettingsOrgLogoRemove = "settings.org.logo.remove";
    public const string SettingsOrgSignatureAdd = "settings.org.signature.add";
    public const string SettingsOrgSignatureUpdate = "settings.org.signature.update";
    public const string SettingsOrgSignatureRemove = "settings.org.signature.remove";
    public const string SettingsClaimsUpdate = "settings.claims.update";
    public const string SettingsNotificationsUpdate = "settings.notifications.update";

    // A partner app's wp_live_ token given different access. The token is in
    // someone else's system, so widening it is the change worth tracing.
    public const string ApiKeyUpdate = "api-key.update";

    // Payroll configuration — what these decide ends up on a statutory filing,
    // so every change is recorded.
    public const string PayrollSettingsUpdate = "payroll.settings.update";
    public const string PayrollCompanyInfoUpdate = "payroll.company-info.update";
    public const string PayrollRunXeroSync = "payroll.run.xero-sync";

    // The Payroll Vault: who turned it on, who unlocked it, and who was given,
    // lost or had reset their copy of the company key — the trail of who
    // could read the company's payroll.
    public const string PayrollVaultEnable = "payroll.vault.enable";
    public const string PayrollVaultUnlock = "payroll.vault.unlock";
    public const string PayrollVaultAccessGive = "payroll.vault.access-give";
    public const string PayrollVaultAccessRemove = "payroll.vault.access-remove";
    public const string PayrollVaultAccessReset = "payroll.vault.access-reset";
    public const string PayrollVaultRecover = "payroll.vault.recover";
    public const string PayrollVaultTurnOff = "payroll.vault.turn-off";
    public const string PayrollVaultTurnedOff = "payroll.vault.turned-off";

    // Staff loans. What an employee repays each month comes off their pay, so
    // who recorded the loan and on what terms is an audit question.
    public const string PayrollLoanCreate = "payroll.loan.create";

    // An announcement sent to staff (through FAH): who sent what, to how many.
    public const string AnnouncementSend = "announcement.send";

    // Fusioneta support: opening a customer's org, and provisioning a company.
    public const string SupportEnter = "support.enter";
    public const string SupportCompanyCreate = "support.company.create";
    public const string SupportCompanyDeactivate = "support.company.deactivate";
    public const string SupportCompanyReactivate = "support.company.reactivate";
    // Lifting a sign-in lock (an account) or block (an IP) before it ran out.
    public const string SupportLoginUnblock = "support.login.unblock";
    // Setting or clearing the WhatsApp group a company's news also goes to.
    public const string SupportWhatsAppGroupSet = "support.whatsapp-group.set";
    public const string SupportWhatsAppGroupClear = "support.whatsapp-group.clear";
    // A WhatsApp notification group itself (internal support log only).
    public const string SupportWhatsAppGroupSave = "support.whatsapp-group.save";
    public const string SupportWhatsAppGroupDelete = "support.whatsapp-group.delete";
    public const string PayrollLoanUpdate = "payroll.loan.update";
    public const string PayrollLoanDelete = "payroll.loan.delete";
    // Changes to a loan already repaying: the balance re-spread, months
    // skipped, a pause and its resumption. Metadata carries the schedule
    // before and after.
    public const string PayrollLoanReplan = "payroll.loan.replan";
    public const string PayrollLoanSkip = "payroll.loan.skip";
    public const string PayrollLoanPause = "payroll.loan.pause";
    public const string PayrollLoanResume = "payroll.loan.resume";
    // Money repaid outside payroll (cash, transfer), recorded or taken back out.
    public const string PayrollLoanRepaymentAdd = "payroll.loan.repayment.add";
    public const string PayrollLoanRepaymentRemove = "payroll.loan.repayment.remove";

    // A salary change is read back by LHDN, by an IR dispute, and by a
    // retrenchment payout turning on "last drawn salary".
    public const string PayrollSalaryChange = "payroll.salary-change";

    // Saved statutory-portal logins. Reading one discloses a password, so
    // the READ is audited here as well as the writes — that is the whole
    // reason this vocabulary has a "reveal".
    public const string PayrollPortalCredentialSave = "payroll.portal-credential.save";
    public const string PayrollPortalCredentialReveal = "payroll.portal-credential.reveal";
    public const string PayrollPortalCredentialDelete = "payroll.portal-credential.delete";

    // A person's payslip password (one per person, EmployeeProfile): a
    // payroll admin looking at it opens every payslip they have, and resetting
    // it is what lets someone back in who forgot theirs. The employee changing
    // their own is recorded too — never the password itself.
    public const string PayrollPayslipPasswordReveal = "payroll.payslip-password.reveal";
    public const string PayrollPayslipPasswordReset = "payroll.payslip-password.reset";
    // ...and one of their PREVIOUS passwords, which opens copies sent back then.
    public const string PayrollPayslipPasswordHistoryReveal = "payroll.payslip-password.history-reveal";
    public const string PayslipPasswordChange = "payslip-password.change";

    // Seeding a year of history writes SUBMITTED payslips that every later
    // month's PCB reads from. Worth recording who did it and when.
    public const string PayrollYtdImport = "payroll.ytd-import";
    public const string PayrollEmployeeImport = "payroll.employee-import";

    // Payroll runs. Generation is destructive — it replaces the run's
    // payslips — so the log is the only record that an earlier set existed.
    public const string PayrollRunCreate = "payroll.run.create";
    public const string PayrollRunGenerate = "payroll.run.generate";

    // A run setting that changes what generation pays (SkipProration).
    public const string PayrollRunUpdate = "payroll.run.update";

    // Per-run inputs that SURVIVE a generation — the hand-entered overtime,
    // one-off pay and attached reimbursements. Generation rebuilds payslips
    // from these, so a figure nobody can explain is traced back through here
    // rather than through the payslip it landed on.
    public const string PayrollRunAdjustmentSave = "payroll.run.adjustment.save";
    public const string PayrollRunAdjustmentClear = "payroll.run.adjustment.clear";
    public const string PayrollRunClaimAttach = "payroll.run.claim.attach";
    public const string PayrollRunClaimDetach = "payroll.run.claim.detach";

    // The status machine. SUBMITTED is what every later run's year-to-date
    // reads from, so who moved a run in or out of it — and when — is the
    // question an audit of a filing actually asks.
    public const string PayrollRunSubmitForApproval = "payroll.run.submit-for-approval";
    public const string PayrollRunApprove = "payroll.run.approve";
    public const string PayrollRunReleasePayslips = "payroll.run.release-payslips";
    public const string PayrollRunRejectApproval = "payroll.run.reject-approval";
    public const string PayrollRunLhdnReceipts = "payroll.run.lhdn-receipts";
    public const string PayrollRunRevertToDraft = "payroll.run.revert-to-draft";
    public const string PayrollRunDelete = "payroll.run.delete";

    // A payslip emailed to an employee — manual, admin-triggered, one row per
    // successful send (a failed send is nothing that happened, so it gets no row).
    public const string PayrollRunPayslipEmail = "payroll.run.payslip-email";

    // Chart of accounts
    public const string AccountCreate = "coa.create";
    public const string AccountUpdate = "coa.update";
    public const string AccountArchive = "coa.archive";
    public const string AccountRestore = "coa.restore";

    // Projects
    public const string ProjectCreate = "project.create";
    public const string ProjectUpdate = "project.update";
    public const string ProjectArchive = "project.archive";
    public const string ProjectRestore = "project.restore";

    // People
    public const string EmployeeCreate = "employee.create";
    public const string EmployeeUpdate = "employee.update";
    public const string EmployeeWelcomeResend = "employee.welcome.resend";
    public const string EmployeeTransferSchedule = "employee.transfer.schedule";
    public const string EmployeeTransferCancel = "employee.transfer.cancel";
    public const string EmployeeTransferExecute = "employee.transfer.execute";
    public const string EmployeeLeftCompany = "employee.left-company";
    public const string EmployeeDuplicate = "employee.duplicate";

    // Teams / approval hierarchy
    public const string TeamCreate = "team.create";
    public const string TeamUpdate = "team.update";
    public const string TeamDelete = "team.delete";
    // Membership is the part that actually decides who approves whom, so it is
    // its own event rather than a "team updated" with the detail buried.
    public const string TeamMemberSet = "team.member.set";
    public const string TeamMemberRemove = "team.member.remove";

    // Bulk-resolves requests left with no approver — it can approve real money
    // in one call, which makes it the single most audit-worthy action here.
    public const string ApprovalsReconcile = "approvals.reconcile";

    // Xero
    public const string XeroConnect = "xero.connect";
    public const string XeroDisconnect = "xero.disconnect";
    public const string XeroReconnectRequired = "xero.reconnect_required";
    public const string XeroSyncAccounts = "xero.accounts.sync";
    public const string XeroProjectTrackingSet = "xero.project-tracking.set";
    // Superadmin: the Xero apps, and which one an owner's companies use.
    public const string XeroAppSave = "xero.app.save";
    public const string XeroAppDelete = "xero.app.delete";
    public const string XeroAppChoiceSet = "xero.app.choice";

    // Auth. Successful sign-ins are recorded as well as failed ones: "has this
    // supervisor been in this week" is a question the log gets asked, and a feed
    // of only failures cannot answer it.
    public const string AuthLogin = "auth.login";
    public const string AuthLoginFailed = "auth.login.failed";
    public const string AuthPasswordChange = "auth.password.change";

    // An admin setting someone ELSE'S password, as opposed to the self-service
    // change above. Worth its own action: the two answer different questions
    // in an audit ("did they change their own?" vs "who let them back in?").
    public const string UserPasswordAdminSet = "user.password.admin-set";

    // HR letters (Documents). Who issued a warning or termination letter, and
    // who removed one from an employee's file, is an audit question.
    public const string DocumentsLetterGenerate = "documents.letter.generate";
    public const string DocumentsLetterDelete = "documents.letter.delete";

    // Approvals are deliberately NOT audited here. Claims, leave, attendance and
    // overtime each show their own decisions on their own tab, with more context
    // than a one-line audit row could carry — duplicating them into this feed
    // would bury the configuration changes it exists for and give two places to
    // read the same fact from.
    //
    // The one exception is CANCELLING leave. Taking back leave that was granted
    // returns days and can change pay, and it happens after the approval the
    // leave tab shows — so every step of it is recorded here as well as on the
    // leave's own trail.
    public const string LeaveCancelRequest = "leave.cancel.request";
    public const string LeaveCancelApprove = "leave.cancel.approve";
    public const string LeaveCancelReject = "leave.cancel.reject";
    public const string LeaveCancelWithdraw = "leave.cancel.withdraw";
    // The leave itself is now cancelled — by the chain, by nobody being above
    // the employee, by the employee withdrawing a pending request, or by an admin.
    public const string LeaveCancelled = "leave.cancelled";
    public const string LeaveAdminCancel = "leave.admin-cancel";
    public const string LeaveAdminEdit = "leave.admin-edit";
    // An admin adding days of an EARNED leave type directly, or taking back
    // days granted before. Approved requests for days are not audited here,
    // for the same reason as other approvals.
    public const string LeaveCreditGrant = "leave.credit.grant";
    public const string LeaveCreditRevoke = "leave.credit.revoke";

    // Short sentences for the UI. The row keeps the code for forensics; this is
    // only what an admin reads.
    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        [LeaveCancelRequest] = "Leave cancellation requested",
        [LeaveCancelApprove] = "Leave cancellation approved (step)",
        [LeaveCancelReject] = "Leave cancellation rejected",
        [LeaveCancelWithdraw] = "Leave cancellation request withdrawn",
        [LeaveCancelled] = "Leave cancelled",
        [LeaveAdminCancel] = "Leave cancelled by admin",
        [LeaveAdminEdit] = "Leave changed by admin",
        [LeaveCreditGrant] = "Leave days added by admin",
        [LeaveCreditRevoke] = "Leave days taken back by admin",
        [SettingsOrgUpdate] = "Organisation settings updated",
        [SettingsOrgLogoUpdate] = "Company logo uploaded",
        [SettingsOrgLogoRemove] = "Company logo removed",
        [SettingsOrgSignatureAdd] = "Signature added",
        [SettingsOrgSignatureUpdate] = "Signature updated",
        [SettingsOrgSignatureRemove] = "Signature removed",
        [SettingsClaimsUpdate] = "Claim settings updated",
        [SettingsNotificationsUpdate] = "Notification settings updated",
        [AccountCreate] = "Account created",
        [AccountUpdate] = "Account updated",
        [AccountArchive] = "Account archived",
        [AccountRestore] = "Account restored",
        [ProjectCreate] = "Project created",
        [ProjectUpdate] = "Project updated",
        [ProjectArchive] = "Project archived",
        [ProjectRestore] = "Project restored",
        [EmployeeCreate] = "Employee added",
        [EmployeeUpdate] = "Employee updated",
        [EmployeeWelcomeResend] = "Welcome email resent",
        [EmployeeTransferSchedule] = "Employee transfer scheduled",
        [EmployeeTransferCancel] = "Employee transfer cancelled",
        [EmployeeTransferExecute] = "Employee transferred",
        [EmployeeLeftCompany] = "Former employee removed company from their account",
        [EmployeeDuplicate] = "Employee added to another company",
        [TeamCreate] = "Team created",
        [TeamUpdate] = "Team updated",
        [TeamDelete] = "Team deleted",
        [TeamMemberSet] = "Team member added or moved",
        [TeamMemberRemove] = "Team member removed",
        [ApprovalsReconcile] = "Unreachable approvals resolved",
        [XeroConnect] = "Xero connected",
        [XeroDisconnect] = "Xero disconnected",
        [XeroReconnectRequired] = "Xero reconnect required",
        [XeroSyncAccounts] = "Xero accounts synced",
        [XeroProjectTrackingSet] = "Project tracking category set",
        [XeroAppSave] = "Xero app saved",
        [XeroAppDelete] = "Xero app deleted",
        [XeroAppChoiceSet] = "Xero app changed",
        [SupportLoginUnblock] = "Sign-in unblocked by support",
        [PayrollPayslipPasswordReveal] = "Payslip password shown to an admin",
        [PayrollPayslipPasswordReset] = "Payslip password reset by an admin",
        [PayrollPayslipPasswordHistoryReveal] = "Previous payslip password shown to an admin",
        [PayrollVaultEnable] = "Payroll Vault turned on",
        [PayrollVaultUnlock] = "Payroll Vault unlocked",
        [PayrollVaultAccessGive] = "Payroll Vault access given",
        [PayrollVaultAccessRemove] = "Payroll Vault access removed",
        [PayrollVaultAccessReset] = "Payroll Vault access reset after a password change",
        [PayrollVaultRecover] = "Payroll Vault opened with the recovery kit",
        [PayrollVaultTurnOff] = "Payroll Vault being turned off",
        [PayrollVaultTurnedOff] = "Payroll Vault turned off",
        [PayslipPasswordChange] = "Payslip password changed",
        [AuthLogin] = "Signed in",
        [AuthLoginFailed] = "Failed sign-in",
        [AuthPasswordChange] = "Password changed",
        [UserPasswordAdminSet] = "Password set by an admin",
        [DocumentsLetterGenerate] = "Letter generated",
        [DocumentsLetterDelete] = "Letter deleted",
    };

    // Exact match first, then a generic prettifier — an action wired up without
    // a label still reads, just less polished, rather than showing a raw code.
    public static string Humanize(string action)
    {
        if (Labels.TryGetValue(action, out var label)) return label;

        var words = action.Replace('.', ' ').Trim();
        return words.Length == 0
            ? action
            : char.ToUpperInvariant(words[0]) + words[1..];
    }
}

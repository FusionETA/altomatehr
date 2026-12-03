using AltomateHR.Api.Common;
using System.Security.Cryptography;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Email;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Organizations;
using BC = BCrypt.Net.BCrypt;

using AltomateHR.Api.Modules.Activity;
using AltomateHR.Api.Modules.Activity.Entities;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Audit.Entities;
namespace AltomateHR.Api.Modules.Auth;

// Orchestration: validate credentials (against hashed passwords), resolve which org
// the account is acting in (via its memberships), mint tokens, store/rotate/revoke
// refresh tokens. The token carries the ACTIVE org + the role for that org.
public class AuthService : IAuthService
{
    private readonly IDirectoryService _directory;
    private readonly ITokenService _tokens;
    private readonly IRefreshTokenRepository _refreshRepo;
    private readonly IUserRepository _userRepo;
    private readonly IPasswordResetOtpRepository _otpRepo;
    private readonly IEmailSender _email;
    private readonly ILogger<AuthService> _logger;
    private readonly int _refreshDays;
    private readonly IAuditService _audit;
    private readonly IOrganizationRepository _organizations;
    private readonly ISuperadminRegistry? _superadmins;
    private readonly TeamChat.ITeamChatAlerts? _teamChat;
    private readonly IOrganizationStatus? _status;
    private readonly ILoginGuard? _guard;
    private readonly IActivityService? _activity;
    private readonly ICurrentUser? _currentUser;

    private readonly IReadOnlyList<IPasswordSignInHook> _signInHooks;

    public AuthService(
        ITokenService tokens,
        IRefreshTokenRepository refreshRepo,
        IUserRepository userRepo,
        IDirectoryService directory,
        IPasswordResetOtpRepository otpRepo,
        IEmailSender email,
        ILogger<AuthService> logger,
        IConfiguration config,
        IAuditService audit,
        IOrganizationRepository organizations,
        ISuperadminRegistry? superadmins = null,
        TeamChat.ITeamChatAlerts? teamChat = null,
        IOrganizationStatus? status = null,
        ILoginGuard? guard = null,
        IActivityService? activity = null,
        ICurrentUser? currentUser = null,
        IEnumerable<IPasswordSignInHook>? signInHooks = null)
    {
        _signInHooks = signInHooks?.ToList() ?? [];
        _guard = guard;
        _activity = activity;
        _currentUser = currentUser;
        _superadmins = superadmins;
        _teamChat = teamChat;
        _status = status;
        _tokens = tokens;
        _refreshRepo = refreshRepo;
        _userRepo = userRepo;
        _directory = directory;
        _otpRepo = otpRepo;
        _email = email;
        _logger = logger;
        _refreshDays = int.Parse(config["Jwt:RefreshTokenDays"] ?? "7");
        _audit = audit;
        _organizations = organizations;
    }

    public async Task<User?> VerifyPasswordAsync(string email, string password, string? clientIp = null)
    {
        var now = DateTime.UtcNow;

        // Whose account first: the lock is on the account the email matched,
        // so no other spelling the database treats as the same email (case,
        // accents, invisible characters) gets a fresh count.
        var user = await _userRepo.GetByEmailAsync(email);

        // Locked out: refused before the password is looked at, right or not —
        // otherwise the lock would still answer "that one was right".
        LoginAttempt? attempt = null;
        if (_guard is not null)
        {
            attempt = _guard.Begin(
                user is null ? LoginGuard.EmailKey(email) : LoginGuard.UserKey(user.Id), email, clientIp, now);
            if (attempt.Block is { } block) throw new LoginBlockedException(block, now);
        }

        try
        {
            return await CheckPasswordAsync(user, email, password, clientIp, attempt);
        }
        finally
        {
            // Something threw before the password was judged: let the attempt
            // go rather than leave it counted. A no-op once Fail or Succeed ran.
            if (attempt is not null) _guard!.Abandon(attempt);
        }
    }

    private async Task<User?> CheckPasswordAsync(
        User? user, string email, string password, string? clientIp, LoginAttempt? attempt)
    {
        // Verify against the stored hash — BCrypt (native) OR legacy scrypt (migrated
        // from the monolith). Exception-safe: a bad hash fails the login, never 500s.
        if (user is null || !PasswordHasher.Verify(password, user.PasswordHash))
        {
            // Counted first, before anything below can throw. Counted for
            // unknown emails too, so a lock says nothing about which addresses
            // exist.
            var outcome = attempt is null ? LoginFailureOutcome.Nothing : _guard!.Fail(attempt, DateTime.UtcNow);

            // Recorded against the org this account actually belongs to, since
            // there is no session yet to infer one from. An unknown email has no
            // org at all and is dropped — logging it would let anyone write rows
            // into a tenant's audit log by guessing addresses.
            var owner = user is null
                ? null
                : (await _directory.GetMembershipsByUserAsync(user.Id)).FirstOrDefault();

            if (owner is not null)
            {
                await _audit.WriteAsync(new AuditEvent(
                    AuditActions.AuthLoginFailed,
                    user!.Email,
                    Status: AuditStatuses.Failed,
                    ErrorReason: "Incorrect password",
                    TargetType: "User",
                    TargetId: user.Id,
                    OrganizationId: owner.OrganizationId,
                    ActorEmail: user.Email,
                    ActorName: user.Email));
            }

            // The team's alert chat hears of each lock and block — not of every typo.
            if (_teamChat is not null)
            {
                if (outcome.AccountLockedFor is { } locked)
                    await _teamChat.AccountLockedAsync(email.Trim(), user?.Id, owner?.OrganizationId, locked, clientIp);
                if (outcome.IpBlockedFor is { } blocked && clientIp is not null)
                    await _teamChat.IpBlockedAsync(clientIp, blocked, outcome.IpBlockedAgainToday, outcome.EmailsTriedFromIp);
            }

            return null;
        }

        if (attempt is not null) _guard!.Succeed(attempt);

        // Transparent upgrade: a legacy scrypt password that just verified is re-hashed
        // to BCrypt, so this account's NEXT login uses the native format and the old
        // hash quietly ages out.
        if (PasswordHasher.IsLegacyScrypt(user.PasswordHash))
        {
            user.PasswordHash = PasswordHasher.HashBcrypt(password);
            await _userRepo.UpdateAsync(user);
        }

        return user;
    }

    public async Task<AuthResult?> LoginAsync(string email, string password, string? clientIp = null)
    {
        var user = await VerifyPasswordAsync(email, password, clientIp);
        if (user is null) return null;

        // Log the account into its home org — the company they work at NOW (see
        // PickHomeAsync). Role comes from that membership.
        var active = await PickHomeAsync(user.Id);
        if (active is null)
        {
            // Every company they're in is deactivated: say so.
            if ((await _directory.GetMembershipsByUserAsync(user.Id)).Any(m => m.HiddenByEmployeeAt is null))
                throw new CompanyDeactivatedException();
            return null;   // valid credentials, but not a member of any org yet
        }


        // Recorded with the role, because the question this answers is usually
        // "has anyone but the admins been in" — and the org comes from the
        // membership rather than a session, which does not exist yet.
        await _audit.WriteAsync(new AuditEvent(
            AuditActions.AuthLogin,
            user.Email,
            TargetType: "User",
            TargetId: user.Id,
            Metadata: new { active.Role, user.Email },
            OrganizationId: active.OrganizationId,
            ActorEmail: user.Email,
            ActorName: user.Email));

        var result = await IssueTokensAsync(
            user.Id, user.Email, active.Role, active.OrganizationId, startSessionVia: SessionVia.Password);

        // The password exists here and nowhere later: let the Payroll Vault
        // open this person's keys for the new session.
        foreach (var hook in _signInHooks)
            await hook.SignedInAsync(user.Id, active.OrganizationId, result.SessionId, password);

        if (_teamChat is not null) await _teamChat.SignedInAsync(user.Id, active.Role, active.OrganizationId, "password");
        return WithCarrier(result);
    }

    // ─── Support mode ───────────────────────────────────────────────────
    //
    // A Fusioneta superadmin (SUPERADMIN_EMAILS) can act as an Admin inside ANY
    // org for support, without a membership there — as in the previous system.
    // The token carries a "support" claim, so their actions are audited in the
    // customer's log as "System (Support)", with the real person in the
    // internal support log (AuditService).

    public async Task<AuthResult?> EnterSupportAsync(string userId, string organizationId, bool sso = false)
    {
        var user = await _userRepo.GetByIdAsync(userId);
        if (user is null || _superadmins?.IsSuperadmin(user.Email) != true) return null;

        var org = await _organizations.GetByIdAsync(organizationId);
        if (org is null) return null;

        var result = await IssueTokensAsync(
            userId, user.Email, OrgRoles.Admin, org.Id, support: true, sso: sso, sessionId: _currentUser?.SessionId);

        // Written into the CUSTOMER's log — masked, like every support action —
        // so a company can see that support was in, and when.
        await _audit.WriteAsync(new AuditEvent(
            AuditActions.SupportEnter,
            "Fusioneta support opened this organization",
            TargetType: "Organization",
            TargetId: org.Id,
            OrganizationId: org.Id,
            Support: new SupportActor(user.Id, user.Email)));

        return result;
    }

    // Back to the superadmin's own org (their first membership), as a normal
    // session. Null when they belong to none — the caller signs them out.
    public Task<AuthResult?> ExitSupportAsync(string userId, bool sso = false) =>
        ExitSupportAsync(userId, sso, _currentUser?.SessionId);

    // sessionId: the activity session to carry back out — the caller's own on
    // an explicit exit, the refresh token's when a refresh ends support access.
    private async Task<AuthResult?> ExitSupportAsync(string userId, bool sso, string? sessionId)
    {
        var user = await _userRepo.GetByIdAsync(userId);
        if (user is null) return null;

        var home = await PickHomeAsync(userId);
        if (home is null) return null;

        return await IssueTokensAsync(userId, user.Email, home.Role, home.OrganizationId, sso: sso, sessionId: sessionId);
    }

    public async Task<AuthResult?> SwitchOrgAsync(
        string userId, string organizationId, bool sso = false, string? signInVia = null)
    {
        // Only if the account is actually a member of the target org — and
        // hasn't removed it from their account as a former employee.
        var membership = await _directory.GetMembershipAsync(organizationId, userId);
        if (membership is null || membership.HiddenByEmployeeAt is not null) return null;
        if (await IsDeactivatedAsync(organizationId)) return null;

        var user = await _userRepo.GetByIdAsync(userId);
        if (user is null) return null;

        // A switch inside the app stays in the same activity session; the SSO
        // hand-off, which mints through here too, is a sign-in of its own.
        return signInVia is not null
            ? await IssueTokensAsync(userId, user.Email, membership.Role, organizationId, sso: sso, startSessionVia: signInVia)
            : await IssueTokensAsync(userId, user.Email, membership.Role, organizationId, sso: sso, sessionId: _currentUser?.SessionId);
    }

    public async Task<AuthResult?> SwitchPortalAsync(
        string userId, string organizationId, string? currentRole, bool sso = false)
    {
        var membership = await _directory.GetMembershipAsync(organizationId, userId);
        if (membership is null || membership.HiddenByEmployeeAt is not null || !membership.IsEmployeeAndAdmin())
            return null;
        if (await IsDeactivatedAsync(organizationId)) return null;

        var user = await _userRepo.GetByIdAsync(userId);
        if (user is null) return null;

        var target = OrgRoles.IsAdministrative(currentRole) ? membership.EmploymentRole()! : membership.Role;
        // Same person, same sign-in: the activity session carries across.
        return await IssueTokensAsync(userId, user.Email, target, organizationId, sso: sso, sessionId: _currentUser?.SessionId);
    }

    public async Task<IReadOnlyList<UserOrgDto>> GetOrgsAsync(string userId)
    {
        // Resolve each membership's org name so the switcher can list companies
        // by name. Organizations are the tenant root (no org query filter), so a
        // cross-tenant GetByIdAsync is fine here even though the memberships came
        // from a filter-ignoring lookup.
        //
        // Current employers first, former ones (left / transferred out) after —
        // the same rule sign-in uses to choose.
        // A deactivated company isn't offered at all.
        var deactivated = await DeactivatedIdsAsync();
        var memberships = (await _directory.GetMembershipsByUserAsync(userId))
            .Where(m => m.HiddenByEmployeeAt is null && !deactivated.Contains(m.OrganizationId))
            .ToList();
        var former = await FormerOrgIdsAsync(userId, memberships);
        var orgs = new List<UserOrgDto>(memberships.Count);
        foreach (var m in OrderByHome(memberships, former))
        {
            var org = await _organizations.GetByIdAsync(m.OrganizationId);
            orgs.Add(new UserOrgDto(
                m.OrganizationId, org?.Name ?? m.OrganizationId, m.Role, former.Contains(m.OrganizationId)));
        }
        return orgs;
    }

    public async Task<AuthResult?> RefreshAsync(string refreshToken, string? carrier = null)
    {
        var result = await RefreshSessionAsync(refreshToken);
        if (result?.SessionId is { } sessionId)
        {
            // After a server restart: the browser's carrier brings back what
            // the Payroll Vault had open for this session.
            if (!string.IsNullOrEmpty(carrier))
            {
                foreach (var hook in _signInHooks) await hook.SessionResumedAsync(sessionId, carrier);
            }
            // Activity: keep what the Payroll Vault opened for this session
            // open, in every company — not only the one in use right now.
            foreach (var hook in _signInHooks) await hook.SessionActiveAsync(sessionId);
        }
        return result is null ? null : WithCarrier(result);
    }

    // The vault-session cookie for this session, if anything is open for it.
    private AuthResult WithCarrier(AuthResult result)
    {
        if (result.SessionId is not { } sessionId) return result;
        foreach (var hook in _signInHooks)
        {
            if (hook.SessionCarrierFor(sessionId) is { } carrier) return result with { SessionCarrier = carrier };
        }
        return result;
    }

    private async Task<AuthResult?> RefreshSessionAsync(string refreshToken)
    {
        var stored = await _refreshRepo.GetByTokenAsync(refreshToken);
        if (stored is null || !stored.IsActive)
            return null;

        // Rotate: revoke the used token, then issue a fresh pair for the SAME active org.
        stored.RevokedAt = DateTime.UtcNow;
        await _refreshRepo.UpdateAsync(stored);

        // A support session survives a refresh only while the email is still
        // on SUPERADMIN_EMAILS. Taken off it, they are returned to their own
        // org instead — support access ends at the next refresh, as in the
        // previous system (which re-read the list on every request).
        if (stored.IsSupport)
        {
            if (_superadmins?.IsSuperadmin(stored.Email) == true)
            {
                return await IssueTokensAsync(
                    stored.UserId, stored.Email, stored.Role, stored.OrganizationId, support: true, sso: stored.IsSso,
                    sessionId: stored.SessionId);
            }

            return await ExitSupportAsync(stored.UserId, stored.IsSso, stored.SessionId);
        }

        // A company they removed from their account no longer refreshes into
        // itself: move to their home company, or end the session.
        // Removed from this company (an admin the Owner removed), or hid it as a
        // former employee: don't refresh into it — move to their home company,
        // or end the session.
        // Or the company has been deactivated: the same, so someone in two
        // companies carries on in the other one.
        var membership = await _directory.GetMembershipAsync(stored.OrganizationId, stored.UserId);
        if (membership is null || membership.HiddenByEmployeeAt is not null
            || await IsDeactivatedAsync(stored.OrganizationId))
        {
            var home = await PickHomeAsync(stored.UserId);
            return home is null
                ? null
                : await IssueTokensAsync(
                    stored.UserId, stored.Email, home.Role, home.OrganizationId, sso: stored.IsSso, sessionId: stored.SessionId);
        }

        // The portal they were in, while it is still theirs: an Employee &
        // admin keeps whichever side they were on, but someone whose admin
        // access was removed (or who was made admin only) carries on in the
        // role they actually have now.
        // Someone in their employee portal whose staff role changed (Employee
        // → Supervisor) stays in their employee portal, in the new role.
        var role = string.Equals(stored.Role, membership.Role, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(stored.Role, membership.EmploymentRole(), StringComparison.OrdinalIgnoreCase)
            ? stored.Role
            : OrgRoles.IsOnPayroll(stored.Role) && membership.EmploymentRole() is { } staffRole
                ? staffRole
                : membership.Role;
        return await IssueTokensAsync(
            stored.UserId, stored.Email, role, stored.OrganizationId, sso: stored.IsSso, sessionId: stored.SessionId);
    }

    public async Task<LeaveOrgResult> LeaveFormerOrgAsync(
        string userId, string organizationId, string? activeOrganizationId, bool sso = false)
    {
        var membership = await _directory.GetMembershipAsync(organizationId, userId);
        if (membership is null || membership.HiddenByEmployeeAt is not null)
            return new LeaveOrgResult("You're not part of that company.");

        // Only a FORMER employer: someone still employed there would lose
        // their clock-in, claims and leave with one tap.
        var former = await FormerOrgIdsAsync(userId, [membership]);
        if (!former.Contains(organizationId))
            return new LeaveOrgResult("You still work at this company, so it can't be removed.");

        await _directory.HideMembershipForEmployeeAsync(organizationId, userId);

        // Recorded in that company's log: HR should know the person can no
        // longer read their payslips there themselves.
        var user = await _userRepo.GetByIdAsync(userId);
        await _audit.WriteAsync(new AuditEvent(
            AuditActions.EmployeeLeftCompany,
            $"{user?.Email ?? userId} removed this company from their account",
            TargetType: "User",
            TargetId: userId,
            OrganizationId: organizationId));

        if (activeOrganizationId != organizationId) return new LeaveOrgResult(null);

        var home = await PickHomeAsync(userId);
        if (home is null || user is null) return new LeaveOrgResult(null, SignOut: true);

        return new LeaveOrgResult(
            null, await IssueTokensAsync(
                userId, user.Email, home.Role, home.OrganizationId, sso: sso, sessionId: _currentUser?.SessionId));
    }

    public async Task LogoutAsync(string refreshToken)
    {
        var stored = await _refreshRepo.GetByTokenAsync(refreshToken);
        if (stored is not null && stored.RevokedAt is null)
        {
            stored.RevokedAt = DateTime.UtcNow;
            await _refreshRepo.UpdateAsync(stored);
            if (_activity is not null) await _activity.EndSessionAsync(stored.SessionId);
            foreach (var hook in _signInHooks)
                await hook.SignedOutAsync(stored.UserId, stored.OrganizationId, stored.SessionId);
        }
    }

    // How long a reset code stays valid. Short by design: the code is only six
    // digits, so its security rests on the expiry and the attempt cap.
    private static readonly TimeSpan OtpLifetime = TimeSpan.FromMinutes(10);

    public async Task ForgotPasswordAsync(string email, CancellationToken cancellationToken = default)
    {
        var user = await _userRepo.GetByEmailAsync(email);

        // Unknown address: do nothing, but let the caller return 200 anyway.
        // Any difference in behaviour here — including timing or an error —
        // would turn this endpoint into an account-existence oracle.
        if (user is null)
        {
            _logger.LogInformation("Password reset requested for an unknown address.");
            return;
        }

        // Only one live code per user: requesting a new one kills the old.
        await _otpRepo.InvalidateAllForUserAsync(user.Id);

        var code = GenerateOtp();
        var now = DateTime.UtcNow;

        await _otpRepo.AddAsync(new PasswordResetOtp
        {
            UserId = user.Id,
            Email = user.Email,
            CodeHash = BC.HashPassword(code),
            ExpiresAt = now.Add(OtpLifetime),
            CreatedAt = now,
        });

        var minutes = (int)OtpLifetime.TotalMinutes;
        var sent = await _email.SendAsync(
            user.Email,
            "Your AltomateHR password reset code",
            BuildOtpEmail(user.Name, code, minutes),
            cancellationToken: cancellationToken);

        // A send failure is logged, not surfaced — see the enumeration note above.
        if (!sent)
            _logger.LogError("Failed to send the password reset email for user {UserId}.", user.Id);
    }

    public async Task<string?> ResetPasswordAsync(string email, string otp, string newPassword)
    {
        const string invalid = "That code is invalid or has expired. Request a new one.";

        var record = await _otpRepo.GetActiveByEmailAsync(email);
        if (record is null) return invalid;

        if (!BC.Verify(otp, record.CodeHash))
        {
            // Burn an attempt so the six-digit space can't be walked.
            record.AttemptCount += 1;
            await _otpRepo.UpdateAsync(record);
            return invalid;
        }

        var user = await _userRepo.GetByIdAsync(record.UserId);
        if (user is null) return invalid;

        user.PasswordHash = BC.HashPassword(newPassword);
        await _userRepo.UpdateAsync(user);
        // A new password ends any lock the old one's guessing caused.
        _guard?.ClearAccount(LoginGuard.UserKey(user.Id));

        record.ConsumedAt = DateTime.UtcNow;
        await _otpRepo.UpdateAsync(record);

        // The password changed, so every existing session must die — otherwise a
        // stolen refresh token survives the very reset meant to lock the attacker out.
        await _refreshRepo.RevokeAllForUserAsync(user.Id);

        // Runs unauthenticated — the caller proved an OTP, not a session — so
        // the org comes from the account's own membership.
        var owner = (await _directory.GetMembershipsByUserAsync(user.Id)).FirstOrDefault();
        if (owner is not null)
        {
            await _audit.WriteAsync(new AuditEvent(
                AuditActions.AuthPasswordChange,
                $"{user.Email} — all sessions revoked",
                TargetType: "User",
                TargetId: user.Id,
                OrganizationId: owner.OrganizationId,
                ActorEmail: user.Email,
                ActorName: user.Email));
        }

        return null;
    }

    // Change your own password, proving it's you with the current one.
    //
    // Returns an error string, or null on success — same shape as
    // ResetPasswordAsync. The wrong-password message is specific here, unlike
    // the reset path: the caller is already authenticated, so telling them the
    // current password is wrong reveals nothing they don't know.
    public async Task<string?> ChangePasswordAsync(
        string userId, string currentPassword, string newPassword, bool viaSso = false)
    {
        // As the previous system did: an SSO session belongs to an account that
        // signs in through Altomate, so there is no password here to change.
        if (viaSso)
            return "This account signs in via Altomate and has no password here to change.";

        var user = await _userRepo.GetByIdAsync(userId);
        if (user is null) return "Account not found.";

        // Verify through PasswordHasher, not BC directly: accounts migrated from
        // the monolith still carry scrypt hashes, and BC.Verify would throw on
        // one instead of simply rejecting it.
        if (!PasswordHasher.Verify(currentPassword, user.PasswordHash))
            return "That's not your current password.";

        if (PasswordHasher.Verify(newPassword, user.PasswordHash))
            return "Choose a password you haven't used here before.";

        user.PasswordHash = BC.HashPassword(newPassword);
        await _userRepo.UpdateAsync(user);

        // Their Payroll Vault keys are locked with the password: re-lock them
        // with the new one, or the change would cost them their access.
        foreach (var hook in _signInHooks)
            await hook.PasswordChangedAsync(user.Id, currentPassword, newPassword);

        // Same reason as the reset path: a stolen refresh token must not survive
        // the change meant to shut it out. The caller's own session goes too —
        // the client re-authenticates, which is the honest outcome.
        await _refreshRepo.RevokeAllForUserAsync(user.Id);

        return null;
    }

    // Uniform across the full 000000-999999 range; RandomNumberGenerator avoids
    // the modulo bias a naive Random.Next would introduce.
    private static string GenerateOtp() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string BuildOtpEmail(string name, string code, int minutes)
    {
        var greeting = string.IsNullOrWhiteSpace(name)
            ? "Hello,"
            : $"Hello {System.Net.WebUtility.HtmlEncode(name)},";

        var body =
            EmailTemplate.Paragraph(greeting)
            + EmailTemplate.Paragraph("Use this code to reset your AltomateHR password:")
            + EmailTemplate.CodeBlock(code)
            + EmailTemplate.Paragraph(
                $"It expires in <strong>{minutes} minutes</strong> and can only be used once.")
            + EmailTemplate.Paragraph(
                "If you didn't request this, you can ignore this email — your password won't change.",
                muted: true);

        // The preheader carries the code, so the inbox list already shows it and
        // a reader on a phone often doesn't need to open the mail at all.
        return EmailTemplate.Wrap(
            "Reset your password",
            body,
            preheader: $"Your code is {code}. It expires in {minutes} minutes.");
    }

    // ─── Home company ───────────────────────────────────────────────────
    //
    // Someone can belong to several companies — and after a transfer, to one
    // they have LEFT (their profile there is archived, kept so they can still
    // read its payslips). Signing in must land them where they work now, not
    // wherever the database happens to list first.

    // The org to sign into: a current employer before a former one. Otherwise
    // the order is left as it was, so an owner of several companies, or someone
    // genuinely employed by two, signs in exactly where they always did.
    private async Task<Employees.Entities.OrganizationMembership?> PickHomeAsync(string userId)
    {
        // A company they removed from their account ("Leave company") is never
        // home, and nor is a deactivated one.
        var deactivated = await DeactivatedIdsAsync();
        var memberships = (await _directory.GetMembershipsByUserAsync(userId))
            .Where(m => m.HiddenByEmployeeAt is null && !deactivated.Contains(m.OrganizationId))
            .ToList();
        if (memberships.Count <= 1) return memberships.FirstOrDefault();

        var former = await FormerOrgIdsAsync(userId, memberships);
        return OrderByHome(memberships, former).First();
    }

    private async Task<IReadOnlySet<string>> DeactivatedIdsAsync() =>
        _status is null ? new HashSet<string>() : await _status.DeactivatedIdsAsync();

    private async Task<bool> IsDeactivatedAsync(string organizationId) =>
        _status is not null && await _status.IsDeactivatedAsync(organizationId);

    private static IEnumerable<Employees.Entities.OrganizationMembership> OrderByHome(
        IEnumerable<Employees.Entities.OrganizationMembership> memberships, IReadOnlySet<string> former) =>
        // OrderBy is stable: within each group the original order holds.
        memberships.OrderBy(m => former.Contains(m.OrganizationId));

    // Orgs where this person is a FORMER employee: staff (not an admin
    // account) whose profile there is archived. An admin/owner membership is
    // never former — administering a company isn't employment in it.
    private async Task<IReadOnlySet<string>> FormerOrgIdsAsync(
        string userId, IEnumerable<Employees.Entities.OrganizationMembership> memberships)
    {
        var archivedOrgs = (await _directory.GetProfilesByUserAsync(userId))
            .Where(p => p.IsArchived)
            .Select(p => p.OrganizationId)
            .ToHashSet(StringComparer.Ordinal);

        return memberships
            .Where(m => !OrgRoles.IsAdministrative(m.Role) && archivedOrgs.Contains(m.OrganizationId))
            .Select(m => m.OrganizationId)
            .ToHashSet(StringComparer.Ordinal);
    }

    // sessionId: the activity session this token continues (refresh, company
    // switch, support mode). startSessionVia: this is a sign-in — start a new
    // one. With neither (a session from before activity tracking existed), a
    // session is started as "resumed", so it is tracked from here on.
    private async Task<AuthResult> IssueTokensAsync(
        string userId, string email, string role, string organizationId, bool support = false, bool sso = false,
        string? sessionId = null, string? startSessionVia = null)
    {
        // Re-checked on every mint, refresh included: archive or restore
        // someone and their next refresh carries the change.
        var former = !support
                     && !OrgRoles.IsAdministrative(role)
                     && (await _directory.GetProfilesByUserAsync(userId))
                         .Any(p => p.OrganizationId == organizationId && p.IsArchived);

        // In a former company they are nobody's supervisor any more: the
        // middleware only stops writes, and a Supervisor role would still
        // read their old team's attendance, leave and overtime. The REFRESH
        // token keeps the real role, so a restore gives it back on refresh.
        var sessionRole = former ? OrgRoles.Employee : role;

        // The real name for the header and greeting, which used to guess one
        // from the email — "admin@…" read as a person called "Admin".
        var name = (await _userRepo.GetByIdAsync(userId))?.Name;
        var orgName = (await _organizations.GetByIdAsync(organizationId))?.Name;

        if (_activity is not null)
        {
            if (startSessionVia is not null || string.IsNullOrEmpty(sessionId))
            {
                sessionId = await _activity.StartSessionAsync(new SessionStart(
                    userId, email, name, organizationId, orgName, role, startSessionVia ?? SessionVia.Resumed));
            }
            else
            {
                await _activity.TouchSessionAsync(sessionId);
            }
        }

        var accessToken = _tokens.CreateToken(userId, email, sessionRole, organizationId, support, sso, former, sessionId);

        var refresh = new RefreshToken
        {
            Token = _tokens.CreateRefreshToken(),
            UserId = userId,
            Email = email,
            Role = role,
            OrganizationId = organizationId,
            IsSupport = support,
            IsSso = sso,
            SessionId = sessionId,
            ExpiresAt = DateTime.UtcNow.AddDays(_refreshDays),
            CreatedAt = DateTime.UtcNow,
        };
        await _refreshRepo.AddAsync(refresh);

        // Not in support mode: a superadmin acting inside a customer has no
        // employee portal there.
        var canSwitch = !support
                        && (await _directory.GetMembershipAsync(organizationId, userId))?.IsEmployeeAndAdmin() == true;
        return new AuthResult(accessToken, email, sessionRole, organizationId, refresh.Token, refresh.ExpiresAt,
            string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            IsSuperadmin: _superadmins?.IsSuperadmin(email) == true,
            SupportMode: support,
            OrganizationName: orgName,
            ViaSso: sso,
            FormerEmployee: former,
            CanSwitchPortal: canSwitch,
            SessionId: sessionId);
    }
}

using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.Employees.Entities;

// Links a User to an Organization they belong to (many-to-many) and holds the
// PER-ORG profile: their role in THIS org, plus (for staff) their policy in
// this org. Who approves for them, and who can view their data, is derived
// entirely from Teams (Modules/Teams/) — there is no separate flat supervisor
// concept here.
//
// Role is per membership, not global: a person can be a Supervisor in one org and
// a plain Employee in another — they're only a supervisor where they've been
// assigned.
//
// An Admin or Owner can ALSO work here (EmploymentRole): HR staff who run the
// company's admin portal and are paid by its payroll, with one login. See
// MembershipRoles for how the two are read.
public class OrganizationMembership : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)]
    public string UserId { get; set; } = string.Empty;

    // Employee | Supervisor | Admin | Owner — the role IN THIS org. Default Employee.
    [MaxLength(20)]
    public string Role { get; set; } = "Employee";

    // For an Admin or Owner who also WORKS here: "Employee" or "Supervisor" —
    // on payroll, in teams, with a policy, and able to switch to the employee
    // portal. Null = admin only (an outside accountant, an owner who isn't on
    // the payroll). Ignored for an Employee or Supervisor, whose employment IS
    // their Role. Read it through MembershipRoles.EmploymentRole, never raw.
    [MaxLength(20)]
    public string? EmploymentRole { get; set; }

    // ---- Per-org employment profile (the .NET home of the monolith's EmployeeProfile) ----

    // Staff / payroll number as used IN THIS org (the monolith's EmployeeProfile.employeeId).
    // Human-facing id, distinct from the User's system id. Null = not assigned yet.
    [MaxLength(40)]
    public string? EmployeeNumber { get; set; }

    // The person's job title IN THIS org (e.g. "Ops Lead"). Per-org by design.
    [MaxLength(120)]
    public string? JobTitle { get; set; }

    // What colleagues call them IN THIS org ("Mat"), set by admins. Shown
    // beside the legal name across the app (PersonName.WithNickname) and on
    // the payslip (Ayu Borneo asked, Dec 2026) — never in its place, and never
    // on statutory files, EA/LHDN forms, letters or bank files, which carry
    // the legal name only.
    [MaxLength(60)]
    public string? Nickname { get; set; }

    // Banked overtime time-off, in minutes (the monolith's otTimeBalanceMin).
    public int OtTimeBalanceMin { get; set; }

    // The policy that governs this person IN THIS org. Null = use the org default.
    [MaxLength(40)]
    public string? PolicyId { get; set; }

    // The shift that governs this person IN THIS org. Null = use their project's
    // default shift, falling back further to the org's WorkingHoursStart/End.
    [MaxLength(40)]
    public string? ShiftId { get; set; }

    // Per-admin module grant (csv of OrgModules keys) — narrows what THIS admin can access
    // below the org's plan ceiling. null = no restriction (full access, e.g. owners).
    // Empty string = locked out. Ignored for non-admins. An entry is "key" (Manage)
    // or "key:view" (View only) — see OrgModules.ParseGrant.
    [MaxLength(300)]
    public string? Modules { get; set; }

    // Which employees this ADMIN can see and act on: a csv of EmployeePolicy ids
    // — only people whose policy is one of these. null = every employee (the
    // default, and always for Owners). Empty = nobody. Ignored for non-admins.
    // An admin limited this way also can't run company-wide payroll (runs,
    // statutory files), since those must cover everyone. See IEmployeeScope.
    [MaxLength(4000)]
    public string? PolicyScope { get; set; }

    // Whether this ADMIN may change the company's configuration: organisation
    // details, work schedule and holidays, payroll settings / company info /
    // portal logins. Owners always may. Default true so existing admins keep
    // what they had. See RequireSettingsAttribute.
    public bool CanChangeSettings { get; set; } = true;

    // When this person joined THIS org — per-membership, because someone can
    // join two orgs on different dates. Distinct from CreatedAt, which is when
    // the row was written: a migrated employee who joined in 2019 would
    // otherwise look like a new hire.
    //
    // Drives first-year proration and production's forecast-availability check.
    public DateTime? JoinDate { get; set; }

    // A FORMER employee removed this company from their own account ("Leave
    // company" in the portal): it no longer appears in their company list and
    // they can't sign into it. The row stays — the company still needs it for
    // its archived staff, payroll history and statutory forms. Cleared when
    // they are restored or transferred back.
    public DateTime? HiddenByEmployeeAt { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

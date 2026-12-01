using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;

namespace AltomateHR.Api.Modules.Payroll.Entities;

// A payslip password someone USED to have (EmployeeProfile.PayslipPasswordEncrypted
// before a change or reset). A PDF can't be re-locked once it has been handed
// out, so a copy downloaded back then still needs the password of its day —
// this is where the person (or a payroll admin) finds it. Only the most recent
// few are kept (PayslipPasswordService.HistoryKept); written and read only by
// PayslipPasswordService. Encrypted with ISecretBox, like the current one.
public class PayslipPasswordHistory : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)] public string EmployeeProfileId { get; set; } = string.Empty;

    [MaxLength(512)] public string PasswordEncrypted { get; set; } = string.Empty;

    // When it was in use, UTC. UsedFrom is null for one set before the
    // change date was kept (EmployeeProfile.PayslipPasswordChangedAt).
    public DateTime? UsedFrom { get; set; }
    public DateTime UsedUntil { get; set; }
}

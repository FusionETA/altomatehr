using System.ComponentModel.DataAnnotations;
using AltomateHR.Api.Common;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Modules.Payroll.Entities;

// Money the borrower paid back OUTSIDE payroll — cash, a bank transfer.
//
// Payroll repayments are never rows here: those are derived from filed
// payslips (see PayrollLoans.Breakdown). This is only what no payslip shows,
// so the two can never count the same ringgit twice. The loan's schedule is
// shortened by the same amount when one is recorded, so payroll collects only
// what is left.
//
// Read through its loan, whose query filter also applies the limited-admin
// scope.
public class EmployeeLoanRepayment : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    [MaxLength(40)]
    public string OrganizationId { get; set; } = string.Empty;   // tenant

    [MaxLength(40)]
    public string EmployeeLoanId { get; set; } = string.Empty;

    [Precision(12, 2)]
    public decimal Amount { get; set; }

    // The day the money came in, not the day it was typed.
    public DateOnly PaidOn { get; set; }

    // How it was paid, a receipt or transfer reference.
    [MaxLength(500)]
    public string? Notes { get; set; }

    // The loan's schedule just before and just after this was recorded. If the
    // loan still has the "after" one when this is removed, it goes back to the
    // "before" one exactly.
    public string? ScheduleBeforeJson { get; set; }
    public string? ScheduleAfterJson { get; set; }

    public DateTime CreatedAt { get; set; }
}

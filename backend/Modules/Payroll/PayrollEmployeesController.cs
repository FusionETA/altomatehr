using AltomateHR.Api.Modules.ApiKeys;
using AltomateHR.Api.Common.Tabular;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.PayrollVault;

namespace AltomateHR.Api.Modules.Payroll;

// Employees' payroll details: the roster, and bulk-filling it.
//
// Read the list, or export → edit in a spreadsheet → import back. Admin-only:
// these fields decide what everyone is paid and what is filed for them.
[ApiController]
[Route("payroll/employees")]
[RequireModule(OrgModules.Payroll)]
[Authorize(Roles = "Admin,Owner")]
[RequiresUnlockedVault]
public class PayrollEmployeesController : ControllerBase
{
    private readonly IPayrollEmployeeImportService _import;
    private readonly IPayrollEmployeeDirectoryService _roster;
    private readonly IStatutoryFileService _documents;

    public PayrollEmployeesController(
        IPayrollEmployeeImportService import,
        IPayrollEmployeeDirectoryService roster,
        IStatutoryFileService documents)
    {
        _import = import;
        _roster = roster;
        _documents = documents;
    }

    // The roster, with each person's statutory gaps already worked out — the
    // same gaps a run's readiness check reports, so they can be cleared
    // before a run exists rather than when one refuses to submit.
    [RequireScope("payroll:read")]
    [SupportCanView]
    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] bool includeArchived = false) =>
        Ok(await _roster.GetAllAsync(includeArchived));

    [RequireScope("payroll:read")]
    [HttpGet("template")]
    public IActionResult Template([FromQuery] TabularFormat format = TabularFormat.Xlsx)
    {
        var result = _import.BuildTemplate(format);
        return File(result.Content, result.ContentType, result.FileName);
    }

    [RequireScope("payroll:read")]
    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] TabularFormat format = TabularFormat.Xlsx)
    {
        var result = await _import.ExportAsync(format);
        return File(result.Content, result.ContentType, result.FileName);
    }

    // Per-row success and failure, so the response is a report rather than
    // one pass/fail for the whole file — the same contract the attendance,
    // leave and claims imports use.
    [RequireScope("payroll:write")]
    [RequireFullEmployeeScope]   // a bulk import matches against every employee
    [HttpPost("import")]
    public async Task<IActionResult> Import(IFormFile? file)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new { error = "No file was uploaded." });
        }

        var format = Path.GetExtension(file.FileName).ToLowerInvariant() switch
        {
            ".csv" => TabularFormat.Csv,
            _ => TabularFormat.Xlsx,
        };

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer);

        return Ok(await _import.ImportAsync(buffer.ToArray(), format));
    }

    // ─── One employee's payslips for a year ─────────────────────────────
    //
    // From their profile: the year's approved months, then those payslips as
    // one ZIP. Gated like the run's payslip downloads — Admin/Owner, the
    // Payroll module, payroll:read, an unlocked vault (and never support in a
    // vault company: no [SupportCanView]) — and the person must be in the
    // caller's employee scope (a policy-limited admin gets 404 for anyone
    // else; the global EmployeeScopeRouteFilter checks the same route key).

    [RequireScope("payroll:read")]
    [EmployeeInScope("employeeProfileId")]
    [HttpGet("{employeeProfileId}/payslips")]
    public async Task<IActionResult> YearPayslips(string employeeProfileId, [FromQuery] int? year) =>
        Ok(await _documents.GetEmployeeYearPayslipsAsync(employeeProfileId, year));

    // No approved payslips that year → 409 with the reason, not an empty ZIP.
    [RequireScope("payroll:read")]
    [EmployeeInScope("employeeProfileId")]
    [HttpGet("{employeeProfileId}/payslips/{year:int}/download")]
    public async Task<IActionResult> DownloadYearPayslips(string employeeProfileId, int year)
    {
        var result = await _documents.RenderEmployeeYearPayslipsZipAsync(employeeProfileId, year);
        if (result.Ok) return File(result.Content!, result.ContentType!, result.FileName);
        return result.Error is null ? NotFound() : Conflict(new { error = result.Error });
    }
}

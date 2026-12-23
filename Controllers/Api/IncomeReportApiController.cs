using System.Text;
using dotnetApp.Application.Services.Reports;
using dotnetApp.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace dotnetApp.Controllers.Api;

/// <summary>The yearly income report: dividends (with withholding tax), realized gains and fees.</summary>
[ApiController]
[Route("api/reports/income")]
[Authorize]
public class IncomeReportApiController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IncomeReportService _reports;

    public IncomeReportApiController(UserManager<ApplicationUser> userManager, IncomeReportService reports)
    {
        _userManager = userManager;
        _reports = reports;
    }

    /// <param name="year">Calendar year, or the year a tax year starts in (2025 = 1 Apr 2025 – 31 Mar 2026). Defaults to the latest finished one.</param>
    /// <param name="basis">"tax" (Sri Lanka year of assessment, default) or "calendar".</param>
    /// <param name="format">"json" (default) or "csv" (download).</param>
    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] int? year, [FromQuery] string basis = "tax", [FromQuery] string format = "json", CancellationToken ct = default)
    {
        var userId = _userManager.GetUserId(User);
        if (userId == null) return Unauthorized();

        var yearBasis = basis.Equals("calendar", StringComparison.OrdinalIgnoreCase) ? IncomeYearBasis.Calendar : IncomeYearBasis.TaxYear;
        var y = year ?? DefaultYear(yearBasis);
        if (y < 2000 || y > ColomboTime.Today.Year) return BadRequest(new { message = "Pick a year from 2000 to this year." });

        var report = await _reports.BuildAsync(userId, y, yearBasis, ct);

        if (format.Equals("csv", StringComparison.OrdinalIgnoreCase))
        {
            var name = $"alertme-income-{report.Label.Replace('/', '-')}.csv";
            return File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(IncomeReportService.ToCsv(report))).ToArray(),
                "text/csv", name);
        }
        return Ok(report);
    }

    /// <summary>The most recent year that has ended (the tax year ends on 31 March).</summary>
    private static int DefaultYear(IncomeYearBasis basis)
    {
        var today = ColomboTime.Today;
        return basis == IncomeYearBasis.TaxYear
            ? (today.Month >= 4 ? today.Year - 1 : today.Year - 2)
            : today.Year - 1;
    }
}

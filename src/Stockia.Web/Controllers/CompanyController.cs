using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;

namespace Stockia.Web.Controllers;

public class CompanyForm
{
    public string Name { get; set; } = "";
    public string? TaxNumber { get; set; }
    public string BaseCurrency { get; set; } = "USD";
    public string? Error { get; set; }
}

public record CompanyListViewModel(List<Company> Companies, Dictionary<int, int> PeriodCounts);

/// <summary>CanChange (SR-5): the page shows Close and Reopen buttons, which happens only for the company the
/// user chose, when their role there is Administrator or Chief accountant.</summary>
public record CompanyPeriodsViewModel(Company Company, List<FiscalPeriod> Periods, bool CanChange = false,
    string? Error = null, int? ErrorPeriodId = null, string? Reason = null);

[Authorize]
[RequireCompanyRole(CompanyRoles.Administrator)]
public class CompanyController : Controller
{
    private readonly CompanyService _companies;
    private readonly AssignmentService _assignments;
    private readonly CompanyAccessService _access;

    public CompanyController(CompanyService companies, AssignmentService assignments, CompanyAccessService access)
    {
        _companies = companies;
        _assignments = assignments;
        _access = access;
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        if (User.GetUserId() is not int userId) return Challenge();
        return View(new CompanyListViewModel(
            await _companies.ListForUserAsync(userId),
            await _companies.PeriodCountsForUserAsync(userId)));
    }

    [HttpGet]
    public IActionResult Create() => View(new CompanyForm());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CompanyForm form)
    {
        if (User.GetUserId() is not int userId) return Challenge();
        var (company, error) = await _companies.CreateAsync(
            form.Name, form.TaxNumber, form.BaseCurrency, userId);
        if (company is null)
        {
            ModelState.Clear();
            form.Error = error;
            return View(form);
        }
        return RedirectToAction(nameof(Index));
    }

    /// <summary>SR-18: the fiscal periods of one company the signed-in user is assigned to; without an id, those of
    /// the chosen company. SR-5: the Chief accountant opens this page too (the roles below are added to the
    /// Administrator role of the controller), and sees Close and Reopen buttons for the chosen company.</summary>
    [HttpGet]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant)]
    public async Task<IActionResult> Periods(int? id)
    {
        if (User.GetUserId() is not int userId) return Challenge();
        if (id is null)
        {
            if (User.GetCompanyId() is not int chosen) return Forbid();
            return RedirectToAction(nameof(Periods), new { id = chosen });
        }
        var page = await PeriodsPage(userId, id.Value);
        return page is null ? NotFound() : View("Periods", page);
    }

    /// <summary>SR-5 / UC-13: closes a period of the chosen company (SR-33); <paramref name="id"/> is the period id.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant)]
    public async Task<IActionResult> Close(int id)
    {
        if (User.GetUserId() is not int userId || User.GetCompanyId() is not int companyId) return Forbid();
        var result = await _companies.CloseAsync(companyId, userId, id);
        return await AfterChange(userId, companyId, id, result, null);
    }

    /// <summary>SR-5 / UC-13: reopens a closed period of the chosen company. The reason is required and goes to the audit log.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant)]
    public async Task<IActionResult> Reopen(int id, string? reason)
    {
        if (User.GetUserId() is not int userId || User.GetCompanyId() is not int companyId) return Forbid();
        var result = await _companies.ReopenAsync(companyId, userId, id, reason);
        return await AfterChange(userId, companyId, id, result, reason);
    }

    private async Task<IActionResult> AfterChange(int userId, int companyId, int periodId,
        PeriodChangeResult result, string? reason)
    {
        if (result.Succeeded) return RedirectToAction(nameof(Periods), new { id = companyId });

        var page = await PeriodsPage(userId, companyId);
        if (page is null) return NotFound();
        if (!page.Periods.Any(p => p.Id == periodId)) return NotFound();   // a period of another company
        return View("Periods", page with { Error = result.Error, ErrorPeriodId = periodId, Reason = reason });
    }

    private async Task<CompanyPeriodsViewModel?> PeriodsPage(int userId, int companyId)
    {
        var company = await _companies.FindAsync(companyId);
        if (company is null || !await _assignments.IsAssignedAsync(userId, companyId)) return null;

        var canChange = companyId == User.GetCompanyId() &&
            await _access.CheckAsync(userId, companyId, CompanyService.PeriodClosers) == CompanyAccessResult.Allowed;
        return new CompanyPeriodsViewModel(company, await _companies.PeriodsOfAsync(companyId), canChange);
    }
}

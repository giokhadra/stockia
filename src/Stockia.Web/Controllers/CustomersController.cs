using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;

namespace Stockia.Web.Controllers;

public class CustomersPageViewModel
{
    public string Name { get; set; } = "";
    public string? TaxNumber { get; set; }
    public string? Phone { get; set; }
    public string? Error { get; set; }
    public List<Customer> Customers { get; set; } = new();
}

/// <summary>SR-10 / UC-5 (task 16.2): customers and their balance. Anyone assigned to the company may look; only the
/// accounting roles write (SR-33).</summary>
[Authorize]
public class CustomersController : Controller
{
    private readonly SalesInvoiceService _sales;
    public CustomersController(SalesInvoiceService sales) => _sales = sales;

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        return View(new CustomersPageViewModel { Customers = await _sales.ListCustomersAsync(companyId) });
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant, CompanyRoles.Accountant)]
    public async Task<IActionResult> Create(CustomersPageViewModel form)
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        var (customer, error) = await _sales.CreateCustomerAsync(companyId, new CustomerForm(form.Name, form.TaxNumber, form.Phone));
        if (customer is null)
        {
            ModelState.Clear();
            form.Error = error;
            form.Customers = await _sales.ListCustomersAsync(companyId);
            return View("Index", form);
        }
        return RedirectToAction(nameof(Index));
    }
}

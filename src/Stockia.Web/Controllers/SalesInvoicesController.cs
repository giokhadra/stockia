using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;

namespace Stockia.Web.Controllers;

public class SalesLineInput
{
    public int? ItemId { get; set; }
    public decimal? Quantity { get; set; }
    public decimal? UnitPrice { get; set; }
}

public class SalesInvoiceViewModel
{
    public const int LineRows = 5;
    public int? CustomerId { get; set; }
    public string? Number { get; set; }
    public DateTime? Date { get; set; }
    public DateTime? DueDate { get; set; }
    public string? Currency { get; set; }
    public string? Description { get; set; }
    public int? WarehouseId { get; set; }
    public List<SalesLineInput> Lines { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public List<Customer> Customers { get; set; } = new();
    public List<Item> Items { get; set; } = new();
    public List<Warehouse> Warehouses { get; set; } = new();
    public string NextNumber { get; set; } = "";

    public IEnumerable<SelectListItem> CustomerChoices =>
        Customers.Select(c => new SelectListItem(c.Name, c.Id.ToString(), c.Id == CustomerId));
    public IEnumerable<SelectListItem> WarehouseChoices =>
        Warehouses.Select(w => new SelectListItem(w.Name, w.Id.ToString(), w.Id == WarehouseId));
    public IEnumerable<SelectListItem> ItemChoices(int? selected) =>
        Items.Select(i => new SelectListItem($"{i.Code} - {i.Name}" + (i.IsStock ? "" : " (service)"), i.Id.ToString(), i.Id == selected));
}

/// <summary>SR-10 / UC-5 (task 16.2): sales invoices of the chosen company (SR-33). Anyone assigned may look; only
/// the accounting roles record one. Saving posts the entry and raises the customer's balance (SalesInvoiceService);
/// a sale beyond stock is kept waiting for approval (SR-15).</summary>
[Authorize]
public class SalesInvoicesController : Controller
{
    private readonly SalesInvoiceService _sales;
    private readonly ItemService _items;
    private readonly WarehouseService _warehouses;
    private readonly TimeProvider _clock;

    public SalesInvoicesController(SalesInvoiceService sales, ItemService items, WarehouseService warehouses, TimeProvider clock)
    {
        _sales = sales;
        _items = items;
        _warehouses = warehouses;
        _clock = clock;
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        return View(await _sales.ListAsync(companyId));
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id)
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        var invoice = await _sales.FindAsync(companyId, id);
        return invoice is null ? NotFound() : View(invoice);
    }

    [HttpGet]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant, CompanyRoles.Accountant)]
    public async Task<IActionResult> New(int? customerId)
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        var today = _clock.GetUtcNow().UtcDateTime.Date;
        return View(await Fill(companyId, new SalesInvoiceViewModel { CustomerId = customerId, Date = today, DueDate = today.AddDays(30) }));
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant, CompanyRoles.Accountant)]
    public async Task<IActionResult> New(SalesInvoiceViewModel form)
    {
        if (User.GetCompanyId() is not int companyId || User.GetUserId() is not int userId) return Forbid();
        var lines = (form.Lines ?? new()).Select(l => new SalesLineForm(l.ItemId, l.Quantity, l.UnitPrice)).ToList();
        var (invoice, errors) = await _sales.CreateAsync(companyId, userId, new SalesInvoiceForm(
            form.CustomerId, form.Number, form.Date, form.DueDate, form.Currency, form.Description, lines, form.WarehouseId));
        if (invoice is null)
        {
            ModelState.Clear();
            form.Errors = errors.ToList();
            return View(await Fill(companyId, form));
        }
        return RedirectToAction(nameof(Details), new { id = invoice.Id });
    }

    private async Task<SalesInvoiceViewModel> Fill(int companyId, SalesInvoiceViewModel m)
    {
        m.Customers = await _sales.ListCustomersAsync(companyId);
        m.Items = await _items.ListAsync(companyId);
        m.Warehouses = await _warehouses.ListAsync(companyId);
        if (m.WarehouseId is null && m.Warehouses.Count == 1) m.WarehouseId = m.Warehouses[0].Id;
        m.NextNumber = await _sales.NextNumberAsync(companyId);
        while (m.Lines.Count < SalesInvoiceViewModel.LineRows) m.Lines.Add(new SalesLineInput());
        return m;
    }
}

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;

namespace Stockia.Web.Controllers;

public class PaymentAllocationInput
{
    public int InvoiceId { get; set; }
    public decimal? Amount { get; set; }
}

/// <summary>Item 19 (SR-8): the supplier payment page. Choosing a supplier lists their open purchase invoices.</summary>
public class PaymentViewModel
{
    public int? SupplierId { get; set; }
    public string? Number { get; set; }
    public DateTime? Date { get; set; }
    public string? Method { get; set; } = ReceiptMethods.Bank;
    public string? Description { get; set; }
    public List<PaymentAllocationInput> Allocations { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public List<Supplier> Suppliers { get; set; } = new();
    public Supplier? Supplier { get; set; }
    public List<OpenPurchaseInvoice> Open { get; set; } = new();

    /// <summary>The amount typed for an open invoice, kept when the page comes back with errors.</summary>
    public decimal? TypedFor(int invoiceId) => Allocations.FirstOrDefault(a => a.InvoiceId == invoiceId)?.Amount;
}

/// <summary>Item 19, SR-8 / UC-4: supplier payments of the chosen company (SR-33), full or partial, allocated to open
/// purchase invoices. Anyone assigned may look; only the accounting roles record a payment. Saving posts the entry
/// automatically (Dr 401 payable, Cr 531 cash or 512 bank).</summary>
[Authorize]
public class PaymentsController : Controller
{
    private readonly PaymentService _payments;
    private readonly PurchaseInvoiceService _purchases;
    private readonly TimeProvider _clock;

    public PaymentsController(PaymentService payments, PurchaseInvoiceService purchases, TimeProvider clock)
    {
        _payments = payments;
        _purchases = purchases;
        _clock = clock;
    }

    [HttpGet]
    public async Task<IActionResult> Index()
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        return View(await _payments.ListAsync(companyId));
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id)
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        var payment = await _payments.FindAsync(companyId, id);
        if (payment is null) return NotFound();
        ViewData["Due"] = await _payments.AmountsDueAsync(companyId,
            payment.Allocations.Select(a => a.Invoice).OfType<PurchaseInvoice>().ToList());
        return View(payment);
    }

    [HttpGet]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant, CompanyRoles.Accountant)]
    public async Task<IActionResult> New(int? supplierId)
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();
        return View(await Fill(companyId, new PaymentViewModel
        {
            SupplierId = supplierId,
            Date = _clock.GetUtcNow().UtcDateTime.Date
        }));
    }

    [HttpPost, ValidateAntiForgeryToken]
    [RequireCompanyRole(CompanyRoles.Administrator, CompanyRoles.ChiefAccountant, CompanyRoles.Accountant)]
    public async Task<IActionResult> New(PaymentViewModel form)
    {
        if (User.GetCompanyId() is not int companyId || User.GetUserId() is not int userId) return Forbid();
        var (payment, errors) = await _payments.CreateAsync(companyId, userId, new PaymentForm(
            form.SupplierId, form.Number, form.Date, form.Method, form.Description,
            (form.Allocations ?? new()).Select(a => new PaymentAllocationForm(a.InvoiceId, a.Amount)).ToList()));
        if (payment is null)
        {
            ModelState.Clear();
            form.Errors = errors.ToList();
            return View(await Fill(companyId, form));
        }
        return RedirectToAction(nameof(Details), new { id = payment.Id });
    }

    private async Task<PaymentViewModel> Fill(int companyId, PaymentViewModel m)
    {
        m.Suppliers = await _purchases.ListSuppliersAsync(companyId);
        m.Supplier = m.Suppliers.FirstOrDefault(s => s.Id == m.SupplierId);   // a supplier of another company is not offered
        m.Open = m.Supplier is null ? new() : await _payments.OpenInvoicesAsync(companyId, m.Supplier.Id);
        return m;
    }
}

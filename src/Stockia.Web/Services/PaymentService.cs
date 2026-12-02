using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;

namespace Stockia.Web.Services;

/// <summary>The amount typed against one open purchase invoice.</summary>
public record PaymentAllocationForm(int InvoiceId, decimal? Amount);

/// <summary>What the user types for a supplier payment. A blank number takes the next one (P-0001...).
/// Method is where the money went out from: Cash (531) or Bank (512).</summary>
public record PaymentForm(int? SupplierId, string? Number, DateTime? Date, string? Method, string? Description,
    IReadOnlyList<PaymentAllocationForm> Allocations);

/// <summary>A purchase invoice with what has been paid on it so far and what is still due (in the invoice currency).</summary>
public record OpenPurchaseInvoice(PurchaseInvoice Invoice, decimal Paid, decimal Open);

/// <summary>What has been paid on one invoice and what remains due.</summary>
public record AmountDue(decimal Total, decimal Paid, decimal Open);

/// <summary>Item 19, SR-8 / UC-4: supplier payments of one company, full or partial, allocated to the supplier's open
/// purchase invoices. Every method takes the companyId of the signed-in user (SR-33). Saving posts Dr Accounts payable,
/// Cr Cash or Bank (SR-4) and lowers the supplier's balance, in one go: a payment that cannot be posted is not kept.</summary>
public class PaymentService
{
    public const string NumberPrefix = "P-";

    private readonly StockiaDbContext _db;
    private readonly PostingService _posting;

    public PaymentService(StockiaDbContext db, PostingService posting)
    {
        _db = db;
        _posting = posting;
    }

    public Task<List<SupplierPayment>> ListAsync(int companyId) =>
        _db.SupplierPayments.Include(p => p.Partner)
            .Where(p => p.CompanyId == companyId)
            .OrderByDescending(p => p.Date).ThenByDescending(p => p.Id).ToListAsync();

    public Task<SupplierPayment?> FindAsync(int companyId, int id) =>
        _db.SupplierPayments.Include(p => p.Partner).Include(p => p.Allocations).ThenInclude(a => a.Invoice)
            .FirstOrDefaultAsync(p => p.CompanyId == companyId && p.Id == id);

    /// <summary>What has been paid on each of these invoices, in the invoice currency.</summary>
    private Task<Dictionary<int, decimal>> PaidAsync(int companyId, IReadOnlyCollection<int> invoiceIds) =>
        _db.SettlementAllocations.Where(a => a.CompanyId == companyId && invoiceIds.Contains(a.InvoiceId))
            .GroupBy(a => a.InvoiceId).Select(g => new { g.Key, Sum = g.Sum(a => a.Amount) })
            .ToDictionaryAsync(x => x.Key, x => x.Sum);

    /// <summary>The supplier's purchase invoices that are not fully paid, oldest first.</summary>
    public async Task<List<OpenPurchaseInvoice>> OpenInvoicesAsync(int companyId, int supplierId)
    {
        var invoices = await _db.PurchaseInvoices
            .Where(i => i.CompanyId == companyId && i.PartnerId == supplierId && i.Status == InvoiceStatuses.Posted)
            .OrderBy(i => i.Date).ThenBy(i => i.Id).ToListAsync();
        var paid = await PaidAsync(companyId, invoices.Select(i => i.Id).ToList());
        return invoices
            .Select(i => new OpenPurchaseInvoice(i, paid.GetValueOrDefault(i.Id), i.Total - paid.GetValueOrDefault(i.Id)))
            .Where(o => o.Open > 0m)
            .ToList();
    }

    /// <summary>BRD SR-8 acceptance: what is still due on one purchase invoice of the company, or null when the
    /// company has no such invoice.</summary>
    public async Task<AmountDue?> AmountDueAsync(int companyId, int invoiceId)
    {
        var invoice = await _db.PurchaseInvoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.CompanyId == companyId && i.Id == invoiceId);
        if (invoice is null) return null;
        var paid = (await PaidAsync(companyId, new[] { invoiceId })).GetValueOrDefault(invoiceId);
        return new AmountDue(invoice.Total, paid, invoice.Total - paid);
    }

    /// <summary>Paid and open amount of each of these invoices (for the purchase invoice list).</summary>
    public async Task<Dictionary<int, AmountDue>> AmountsDueAsync(int companyId, IReadOnlyCollection<PurchaseInvoice> invoices)
    {
        var paid = await PaidAsync(companyId, invoices.Select(i => i.Id).ToList());
        return invoices.ToDictionary(i => i.Id,
            i => new AmountDue(i.Total, paid.GetValueOrDefault(i.Id), i.Total - paid.GetValueOrDefault(i.Id)));
    }

    public async Task<string> NextNumberAsync(int companyId)
    {
        var numbers = await _db.SupplierPayments.Where(p => p.CompanyId == companyId && p.Number.StartsWith(NumberPrefix))
            .Select(p => p.Number).ToListAsync();
        var last = numbers.Select(n => int.TryParse(n[NumberPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0)
            .DefaultIfEmpty(0).Max();
        return NumberPrefix + (last + 1).ToString("0000", CultureInfo.InvariantCulture);
    }

    public async Task<(SupplierPayment? Payment, IReadOnlyList<string> Errors)> CreateAsync(int companyId, int userId, PaymentForm form)
    {
        var errors = new List<string>();

        var supplier = form.SupplierId is int sid
            ? await _db.Suppliers.FirstOrDefaultAsync(s => s.CompanyId == companyId && s.Id == sid)
            : null;
        if (supplier is null) return (null, new[] { "Choose a supplier of this company." });

        var number = string.IsNullOrWhiteSpace(form.Number) ? await NextNumberAsync(companyId) : form.Number.Trim();
        if (number.Length > 50) errors.Add("The payment number can have at most 50 characters.");
        else if (await _db.SupplierPayments.AnyAsync(p => p.CompanyId == companyId && p.Number == number))
            errors.Add($"Payment {number} already exists in this company.");
        if (form.Date is null) errors.Add("The date is required.");
        var method = ReceiptMethods.All.FirstOrDefault(m => string.Equals(m, form.Method?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (method is null) errors.Add("The method is Cash or Bank.");
        var description = string.IsNullOrWhiteSpace(form.Description) ? null : form.Description.Trim();
        if (description is { Length: > 500 }) errors.Add("The description can have at most 500 characters.");

        var open = (await OpenInvoicesAsync(companyId, supplier.Id)).ToDictionary(o => o.Invoice.Id);
        var payment = new SupplierPayment
        {
            CompanyId = companyId, PartnerId = supplier.Id, Number = number,
            Date = form.Date?.Date ?? default, Method = method ?? "", Description = description
        };

        var n = 0;
        foreach (var a in form.Allocations)
        {
            n++;
            if (a.Amount is null || a.Amount == 0m) continue;          // a blank row pays nothing
            var amount = Money.Round(a.Amount.Value);
            if (amount < 0m) { errors.Add($"Line {n}: the amount cannot be negative."); continue; }
            if (!open.TryGetValue(a.InvoiceId, out var o))
            {
                errors.Add($"Line {n}: not an open invoice of this supplier.");
                continue;
            }
            if (payment.Allocations.Any(x => x.InvoiceId == a.InvoiceId))
            {
                errors.Add($"Line {n}: {o.Invoice.Number} appears twice.");
                continue;
            }
            // SR-8: never more than what is still due on the invoice
            if (amount > o.Open)
            {
                errors.Add($"{o.Invoice.Number}: only {o.Open.ToString("0.00", CultureInfo.InvariantCulture)} is still due " +
                           $"({amount.ToString("0.00", CultureInfo.InvariantCulture)} typed).");
                continue;
            }
            payment.Allocations.Add(new SettlementAllocation
            {
                CompanyId = companyId, InvoiceId = o.Invoice.Id, Invoice = o.Invoice, Amount = amount,
                BaseAmount = BaseShare(o, amount)
            });
        }
        if (payment.Allocations.Count == 0 && errors.Count == 0)
            errors.Add("Enter an amount for at least one invoice.");
        var currencies = payment.Allocations.Select(x => x.Invoice!.Currency).Distinct().ToList();
        if (currencies.Count > 1) errors.Add("All invoices of one payment must be in the same currency.");
        if (errors.Count > 0) return (null, errors);

        payment.Currency = currencies[0];
        payment.Amount = Money.Total(payment.Allocations.Select(x => x.Amount));
        payment.BaseAmount = Money.Total(payment.Allocations.Select(x => x.BaseAmount));

        _db.SupplierPayments.Add(payment);
        await _db.SaveChangesAsync();          // the payment needs its Id to be posted

        // SR-4: Dr 401 payable, Cr 531 cash or 512 bank, for the base amount it settles
        var document = new PostableDocument(DocumentTypes.Payment, payment.Id, payment.Number, payment.Date, payment.Description,
            payment.Allocations.Select(x => new DocumentLine(x.Invoice!.Number, x.BaseAmount, 0m, false)).ToList(),
            method == ReceiptMethods.Cash ? PostingAccount.Cash : PostingAccount.Bank);
        var posted = await _posting.PostAsync(companyId, userId, document);
        if (!posted.Succeeded)
        {
            _db.SupplierPayments.Remove(payment);   // nothing is kept of a payment that could not be posted
            await _db.SaveChangesAsync();
            return (null, posted.Errors);
        }

        supplier.Balance -= payment.BaseAmount;     // SR-8: what the company owes the supplier falls by the payment
        await _db.SaveChangesAsync();
        return (payment, Array.Empty<string>());
    }

    /// <summary>The base amount an allocation settles: the invoice's own rate (BaseTotal / Total); the payment that
    /// closes the invoice takes exactly what is left, so a paid invoice is settled to the cent (SR-39).</summary>
    private decimal BaseShare(OpenPurchaseInvoice o, decimal amount)
    {
        var inv = o.Invoice;
        if (inv.Total == inv.BaseTotal) return amount;
        if (amount == o.Open)
        {
            var baseSettled = _db.SettlementAllocations.Where(a => a.InvoiceId == inv.Id).Select(a => a.BaseAmount).ToList().Sum();
            return inv.BaseTotal - baseSettled;
        }
        return Money.Round(amount * inv.BaseTotal / inv.Total);
    }
}

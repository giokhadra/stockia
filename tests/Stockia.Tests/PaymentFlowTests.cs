using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>System test of item 19, SR-8 / UC-4 (d3), task 19.2, through the pages: after a partial payment, the
/// invoice shows the remaining amount due and the supplier's balance falls by the payment. Also the acceptance
/// scenario shown to Team ARCS (d4), and d5: login, the user's company and role.</summary>
public class PaymentFlowTests : IClassFixture<StockiaFactory>
{
    private readonly StockiaFactory _factory;
    private readonly AccessSeeding.Data _data;

    public PaymentFlowTests(StockiaFactory factory)
    {
        _factory = factory;
        _data = AccessSeeding.Ensure(factory, "pay");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        foreach (var role in Enum.GetValues<PostingAccount>())
            if (!db.Accounts.Any(a => a.CompanyId == _data.CompanyAId && a.Code == PostingAccountCodes.CodeOf(role)))
                db.Accounts.Add(new Account { CompanyId = _data.CompanyAId, Code = PostingAccountCodes.CodeOf(role), Name = role.ToString(), Type = "Asset" });
        if (!db.Items.Any(i => i.CompanyId == _data.CompanyAId && i.Code == "PAY-TR"))
            db.Items.Add(new Item { CompanyId = _data.CompanyAId, Code = "PAY-TR", Name = "Transport", Unit = "trip", Cost = 100m, VatRate = 11m, IsStock = false });
        db.SaveChanges();
    }

    /// <summary>A new supplier with one posted purchase invoice of 111.00 (100.00 + 11% VAT).</summary>
    private async Task<(int Supplier, PurchaseInvoice Invoice)> SupplierWithAnInvoice(int companyId = 0)
    {
        companyId = companyId == 0 ? _data.CompanyAId : companyId;
        using var scope = _factory.Services.CreateScope();
        var purchases = scope.ServiceProvider.GetRequiredService<PurchaseInvoiceService>();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        if (!db.Items.Any(i => i.CompanyId == companyId && i.Code == "PAY-TR"))
        {
            db.Items.Add(new Item { CompanyId = companyId, Code = "PAY-TR", Name = "Transport", Unit = "trip", VatRate = 11m, IsStock = false });
            foreach (var role in Enum.GetValues<PostingAccount>())
                if (!db.Accounts.Any(a => a.CompanyId == companyId && a.Code == PostingAccountCodes.CodeOf(role)))
                    db.Accounts.Add(new Account { CompanyId = companyId, Code = PostingAccountCodes.CodeOf(role), Name = role.ToString(), Type = "Asset" });
            db.SaveChanges();
        }
        var item = db.Items.Single(i => i.CompanyId == companyId && i.Code == "PAY-TR").Id;
        var (supplier, error) = await purchases.CreateSupplierAsync(companyId,
            new SupplierForm("Supplier " + Guid.NewGuid().ToString("N")[..8], null, null));
        Assert.Null(error);
        var day = new DateTime(2026, 11, 20);
        var (invoice, errors) = await purchases.CreateAsync(companyId, _data.AccountantUserId, new PurchaseInvoiceForm(
            supplier!.Id, "PAY-" + Guid.NewGuid().ToString("N")[..8], day, day.AddDays(30), null, null,
            new[] { new PurchaseLineForm(item, 1m, 100m) }));
        Assert.True(invoice is not null, string.Join("; ", errors));
        return (supplier.Id, invoice!);
    }

    private decimal SupplierBalance(int supplierId)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<StockiaDbContext>().Suppliers.AsNoTracking().Single(s => s.Id == supplierId).Balance;
    }

    private async Task<HttpClient> LoginAsync(string role)
    {
        var client = TestClient.Https(_factory);
        Assert.Equal(HttpStatusCode.Redirect, (await TestClient.LoginAsync(client, "pay-" + role, AccessSeeding.Password)).StatusCode);
        return client;
    }

    private static Task<HttpResponseMessage> PayAsync(HttpClient client, int supplierId, int invoiceId, string amount,
        string method = "Bank") =>
        TestClient.PostFormAsync(client, "/", "/Payments/New", new Dictionary<string, string>
        {
            ["SupplierId"] = supplierId.ToString(), ["Date"] = "2026-12-02", ["Method"] = method, ["Number"] = "",
            ["Description"] = "", ["Allocations[0].InvoiceId"] = invoiceId.ToString(), ["Allocations[0].Amount"] = amount
        });

    // d3: the system test of SR-8
    [Fact]
    public async Task After_a_partial_payment_the_invoice_shows_the_remaining_amount_due_and_the_suppliers_balance_falls()
    {
        var (supplier, invoice) = await SupplierWithAnInvoice();
        Assert.Equal(111.00m, SupplierBalance(supplier));
        var client = await LoginAsync("accountant");

        var page = await client.GetStringAsync($"/Payments/New?supplierId={supplier}");
        Assert.Contains(invoice.Number, page);
        Assert.Contains($"id=\"open-{invoice.Id}\">111.00<", page);

        var post = await PayAsync(client, supplier, invoice.Id, "40.00");
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        var paymentPage = await client.GetStringAsync(LoginRedirect.PathOf(post));
        Assert.Contains("P-", paymentPage);
        Assert.Contains($"id=\"still-due-{invoice.Id}\">71.00<", paymentPage);

        var invoicePage = await client.GetStringAsync($"/PurchaseInvoices/Details/{invoice.Id}");
        Assert.Contains("id=\"amount-paid\">40.00 USD<", invoicePage);
        Assert.Contains("id=\"amount-due\"><strong>71.00 USD</strong>", invoicePage);
        Assert.Contains($"id=\"due-{invoice.Id}\">71.00<", await client.GetStringAsync("/PurchaseInvoices"));

        Assert.Equal(71.00m, SupplierBalance(supplier));                    // 111.00 − 40.00
        Assert.Contains("71.00", await client.GetStringAsync($"/Payments/New?supplierId={supplier}"));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        var payment = db.SupplierPayments.Single(p => p.PartnerId == supplier);
        var entry = db.JournalEntries.Include(e => e.Lines).ThenInclude(l => l.Account)
            .Single(e => e.SourceType == DocumentTypes.Payment && e.SourceId == payment.Id);
        Assert.Equal(40.00m, entry.Lines.Single(l => l.Account!.Code == "401").Debit);
        Assert.Equal(40.00m, entry.Lines.Single(l => l.Account!.Code == "512").Credit);
    }

    // d4: the acceptance test with Team ARCS (BRD wording)
    [Fact]
    public async Task Acceptance_after_a_partial_payment_the_invoice_shows_the_remaining_amount_due()
    {
        var (supplier, invoice) = await SupplierWithAnInvoice();
        var client = await LoginAsync("chief");

        Assert.Equal(HttpStatusCode.Redirect, (await PayAsync(client, supplier, invoice.Id, "11.00", "Cash")).StatusCode);

        Assert.Contains("id=\"amount-due\"><strong>100.00 USD</strong>",
            await client.GetStringAsync($"/PurchaseInvoices/Details/{invoice.Id}"));
    }

    [Fact]
    public async Task Paying_more_than_is_still_due_is_refused_on_the_page_and_nothing_changes()
    {
        var (supplier, invoice) = await SupplierWithAnInvoice();
        var client = await LoginAsync("accountant");
        await PayAsync(client, supplier, invoice.Id, "40.00");

        var refused = await PayAsync(client, supplier, invoice.Id, "71.01");

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("only 71.00 is still due", await refused.Content.ReadAsStringAsync());
        Assert.Equal(71.00m, SupplierBalance(supplier));
    }

    [Fact]
    public async Task Paying_the_rest_closes_the_invoice()
    {
        var (supplier, invoice) = await SupplierWithAnInvoice();
        var client = await LoginAsync("accountant");
        await PayAsync(client, supplier, invoice.Id, "40.00");
        await PayAsync(client, supplier, invoice.Id, "71.00");

        Assert.Contains("id=\"amount-due\"><strong>0.00 USD</strong>", await client.GetStringAsync($"/PurchaseInvoices/Details/{invoice.Id}"));
        Assert.Contains("No open invoices for this supplier", await client.GetStringAsync($"/Payments/New?supplierId={supplier}"));
        Assert.Equal(0.00m, SupplierBalance(supplier));
    }

    // d5 / SR-33: a viewer reads but never pays
    [Fact]
    public async Task A_viewer_can_list_payments_but_cannot_record_one()
    {
        var (supplier, invoice) = await SupplierWithAnInvoice();
        var viewer = await LoginAsync("viewer");

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/Payments")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/Payments/New")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PayAsync(viewer, supplier, invoice.Id, "10.00")).StatusCode);
        Assert.Equal(111.00m, SupplierBalance(supplier));
    }

    // d5 / SR-33: another company's supplier and invoices stay out of reach
    [Fact]
    public async Task A_supplier_of_another_company_cannot_be_paid()
    {
        var (supplierOfB, invoiceOfB) = await SupplierWithAnInvoice(_data.CompanyBId);
        var client = await LoginAsync("accountant");

        var page = await client.GetStringAsync($"/Payments/New?supplierId={supplierOfB}");
        Assert.DoesNotContain(invoiceOfB.Number, page);

        var refused = await PayAsync(client, supplierOfB, invoiceOfB.Id, "10.00");
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains("Choose a supplier of this company", await refused.Content.ReadAsStringAsync());
        Assert.Equal(111.00m, SupplierBalance(supplierOfB));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/PurchaseInvoices/Details/{invoiceOfB.Id}")).StatusCode);
    }

    [Fact]
    public async Task The_payment_pages_require_login()
    {
        var anonymous = TestClient.Https(_factory);
        foreach (var path in new[] { "/Payments", "/Payments/New" })
        {
            var response = await anonymous.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/Account/Login", LoginRedirect.PathOf(response));
        }
    }
}

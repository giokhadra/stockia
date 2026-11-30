using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>System test of SR-10 (item 16 / d3), through the pages (task 16.2): a sales invoice for stock items and a
/// service, saved on the page, appears in the customer's balance and in accounts receivable; a sale beyond stock
/// waits for approval and changes no balance (SR-15); viewers read but never write (SR-33).</summary>
public class SalesInvoiceFlowTests : IClassFixture<StockiaFactory>
{
    private readonly StockiaFactory _factory;
    private readonly AccessSeeding.Data _data;
    private readonly int _flourId, _serviceId, _warehouseId;

    public SalesInvoiceFlowTests(StockiaFactory factory)
    {
        _factory = factory;
        _data = AccessSeeding.Ensure(factory, "sale");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        foreach (var role in Enum.GetValues<PostingAccount>())
        {
            var code = PostingAccountCodes.CodeOf(role);
            if (!db.Accounts.Any(a => a.CompanyId == _data.CompanyAId && a.Code == code))
                db.Accounts.Add(new Account { CompanyId = _data.CompanyAId, Code = code, Name = "Sale " + role, Type = "Asset" });
        }
        if (!db.Items.Any(i => i.CompanyId == _data.CompanyAId && i.Code == "SF"))
            db.Items.Add(new Item { CompanyId = _data.CompanyAId, Code = "SF", Name = "Flour", Unit = "bag", Cost = 10m, SalePrice = 15m, VatRate = 11m, IsStock = true });
        if (!db.Items.Any(i => i.CompanyId == _data.CompanyAId && i.Code == "SD"))
            db.Items.Add(new Item { CompanyId = _data.CompanyAId, Code = "SD", Name = "Delivery", Unit = "trip", Cost = 0m, SalePrice = 20m, VatRate = 0m, IsStock = false });
        if (!db.Warehouses.Any(w => w.CompanyId == _data.CompanyAId))
            db.Warehouses.Add(new Warehouse { CompanyId = _data.CompanyAId, Name = "Sale warehouse" });
        db.SaveChanges();
        _flourId = db.Items.Single(i => i.CompanyId == _data.CompanyAId && i.Code == "SF").Id;
        _serviceId = db.Items.Single(i => i.CompanyId == _data.CompanyAId && i.Code == "SD").Id;
        _warehouseId = db.Warehouses.First(w => w.CompanyId == _data.CompanyAId).Id;

        // 100 bags in stock, bought once for the whole class
        if (!db.Suppliers.Any(s => s.CompanyId == _data.CompanyAId && s.Name == "Sale stock supplier"))
        {
            var purchases = scope.ServiceProvider.GetRequiredService<PurchaseInvoiceService>();
            var (supplier, _) = purchases.CreateSupplierAsync(_data.CompanyAId, new SupplierForm("Sale stock supplier", null, null)).GetAwaiter().GetResult();
            var day = new DateTime(2026, 11, 1);
            var (bought, errors) = purchases.CreateAsync(_data.CompanyAId, _data.AccountantUserId, new PurchaseInvoiceForm(
                supplier!.Id, "SALE-STOCK", day, day.AddDays(30), null, null,
                new[] { new PurchaseLineForm(_flourId, 100m, 10m) }, _warehouseId)).GetAwaiter().GetResult();
            Assert.True(bought is not null, string.Join("; ", errors));
        }
    }

    private async Task<HttpClient> LoginAsync(string role)
    {
        var client = TestClient.Https(_factory);
        Assert.Equal(HttpStatusCode.Redirect, (await TestClient.LoginAsync(client, "sale-" + role, AccessSeeding.Password)).StatusCode);
        return client;
    }

    private static string Unique(string p) => p + " " + Guid.NewGuid().ToString("N")[..8];

    private async Task<int> CustomerAsync(HttpClient client, string name)
    {
        var r = await TestClient.PostFormAsync(client, "/Customers", "/Customers/Create", new Dictionary<string, string> { ["Name"] = name });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<StockiaDbContext>()
            .Customers.Single(c => c.CompanyId == _data.CompanyAId && c.Name == name).Id;
    }

    private Dictionary<string, string> Form(int customerId, string flourQty) => new()
    {
        ["CustomerId"] = customerId.ToString(), ["Number"] = "", ["Date"] = "2026-11-30", ["DueDate"] = "2026-12-30",
        ["WarehouseId"] = _warehouseId.ToString(),
        ["Lines[0].ItemId"] = _flourId.ToString(), ["Lines[0].Quantity"] = flourQty, ["Lines[0].UnitPrice"] = "",
        ["Lines[1].ItemId"] = _serviceId.ToString(), ["Lines[1].Quantity"] = "1", ["Lines[1].UnitPrice"] = "",
    };

    [Fact]
    public async Task A_sales_invoice_for_goods_and_a_service_appears_in_the_customers_balance_and_in_accounts_receivable()
    {
        var client = await LoginAsync("accountant");
        var name = Unique("Customer");
        var customerId = await CustomerAsync(client, name);

        var post = await TestClient.PostFormAsync(client, "/SalesInvoices/New", Form(customerId, "10"));
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);

        // 10 × 15.00 + 11% VAT = 166.50, plus delivery 20.00 (no VAT) = 186.50
        var details = await client.GetStringAsync(LoginRedirect.PathOf(post));
        Assert.Contains("186.50", details);
        Assert.Contains("Posted", details);

        var customers = await client.GetStringAsync("/Customers");
        Assert.Contains(name, customers);
        Assert.Contains("186.50", customers);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        var invoice = db.SalesInvoices.Single(i => i.CompanyId == _data.CompanyAId && i.PartnerId == customerId);
        var receivable = db.Accounts.Single(a => a.CompanyId == _data.CompanyAId && a.Code == PostingAccountCodes.CodeOf(PostingAccount.Receivable)).Id;
        var entry = db.JournalEntries.Include(e => e.Lines)
            .Single(e => e.SourceType == DocumentTypes.SalesInvoice && e.SourceId == invoice.Id);
        Assert.Equal(186.50m, entry.Lines.Where(l => l.AccountId == receivable).Sum(l => l.Debit));
        Assert.StartsWith(SalesInvoiceService.NumberPrefix, invoice.Number);    // the blank number was filled in
    }

    [Fact]
    public async Task A_sale_beyond_stock_is_saved_waiting_for_approval_and_changes_no_balance()
    {
        var client = await LoginAsync("accountant");
        var name = Unique("Customer");
        var customerId = await CustomerAsync(client, name);

        var post = await TestClient.PostFormAsync(client, "/SalesInvoices/New", Form(customerId, "100000"));
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Contains("Waiting for approval", await client.GetStringAsync(LoginRedirect.PathOf(post)));

        using var scope = _factory.Services.CreateScope();
        Assert.Equal(0m, scope.ServiceProvider.GetRequiredService<StockiaDbContext>().Partners.Single(p => p.Id == customerId).Balance);
    }

    [Fact]
    public async Task A_wrong_invoice_comes_back_with_the_reason_and_what_was_typed()
    {
        var client = await LoginAsync("accountant");
        var form = Form(await CustomerAsync(client, Unique("Customer")), "10");
        form["DueDate"] = "2026-11-01";

        var response = await TestClient.PostFormAsync(client, "/SalesInvoices/New", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("due date cannot be before", page);
        Assert.Contains("value=\"2026-11-30\"", page);
    }

    [Fact]
    public async Task A_viewer_sees_customers_and_sales_invoices_but_cannot_write()
    {
        var client = await LoginAsync("viewer");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Customers")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/SalesInvoices")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/SalesInvoices/New")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await TestClient.PostFormAsync(client, "/Customers", "/Customers/Create",
            new Dictionary<string, string> { ["Name"] = Unique("Viewer customer") })).StatusCode);
    }
}

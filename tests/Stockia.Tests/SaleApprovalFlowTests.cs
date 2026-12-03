using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>System test of SR-15 (item 17.2, d3), through the pages. BRD acceptance: "Selling 12 units with 10 in
/// stock shows a warning and needs confirmation by an authorized role." The accountant sees the warning and cannot
/// approve; a chief accountant approves (posted, stock below zero) or rejects (nothing moves); another company's
/// sale is not found (d5).</summary>
public class SaleApprovalFlowTests : IClassFixture<StockiaFactory>
{
    private readonly StockiaFactory _factory;
    private readonly AccessSeeding.Data _data;
    private readonly int _warehouseId, _customerId;

    public SaleApprovalFlowTests(StockiaFactory factory)
    {
        _factory = factory;
        _data = AccessSeeding.Ensure(factory, "approve");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        foreach (var role in Enum.GetValues<PostingAccount>())
        {
            var code = PostingAccountCodes.CodeOf(role);
            if (!db.Accounts.Any(a => a.CompanyId == _data.CompanyAId && a.Code == code))
                db.Accounts.Add(new Account { CompanyId = _data.CompanyAId, Code = code, Name = "Approve " + role, Type = "Asset" });
        }
        if (!db.Warehouses.Any(w => w.CompanyId == _data.CompanyAId))
            db.Warehouses.Add(new Warehouse { CompanyId = _data.CompanyAId, Name = "Approve warehouse" });
        if (!db.Customers.Any(c => c.CompanyId == _data.CompanyAId && c.Name == "Approve customer"))
            db.Customers.Add(new Customer { CompanyId = _data.CompanyAId, Name = "Approve customer" });
        db.SaveChanges();
        _warehouseId = db.Warehouses.First(w => w.CompanyId == _data.CompanyAId).Id;
        _customerId = db.Customers.Single(c => c.CompanyId == _data.CompanyAId && c.Name == "Approve customer").Id;
    }

    /// <summary>A new stock item with 10 bags in the warehouse, so the tests never share stock.</summary>
    private int ItemWithTenInStock()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        var item = new Item { CompanyId = _data.CompanyAId, Code = "AP" + Guid.NewGuid().ToString("N")[..6], Name = "Flour",
            Unit = "bag", SalePrice = 15m, VatRate = 11m, IsStock = true };
        db.Items.Add(item);
        db.SaveChanges();
        db.StockMovements.Add(new StockMovement { CompanyId = _data.CompanyAId, ItemId = item.Id, WarehouseId = _warehouseId,
            Date = new DateTime(2026, 11, 1), Type = StockMovementTypes.In, Quantity = 10m, Value = 100m });
        db.SaveChanges();
        return item.Id;
    }

    private async Task<HttpClient> LoginAsync(string role)
    {
        var client = TestClient.Https(_factory);
        Assert.Equal(HttpStatusCode.Redirect, (await TestClient.LoginAsync(client, "approve-" + role, AccessSeeding.Password)).StatusCode);
        return client;
    }

    /// <summary>The accountant sells 12 bags on the page; returns the path and id of the saved invoice.</summary>
    private async Task<(string Path, int Id)> SellTwelveAsync(HttpClient accountant, int itemId)
    {
        var saved = await TestClient.PostFormAsync(accountant, "/SalesInvoices/New", "/SalesInvoices/New", new Dictionary<string, string>
        {
            ["CustomerId"] = _customerId.ToString(), ["Number"] = "", ["Date"] = "2026-12-03", ["DueDate"] = "2027-01-02",
            ["WarehouseId"] = _warehouseId.ToString(),
            ["Lines[0].ItemId"] = itemId.ToString(), ["Lines[0].Quantity"] = "12", ["Lines[0].UnitPrice"] = ""
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var path = LoginRedirect.PathOf(saved);
        Assert.StartsWith("/SalesInvoices/Details/", path);
        return (path, int.Parse(path.Split('/').Last()));
    }

    private async Task<(string Status, decimal Stock, bool Posted)> StateAsync(int invoiceId, int itemId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        var status = (await db.SalesInvoices.SingleAsync(i => i.Id == invoiceId)).Status;
        var stock = await scope.ServiceProvider.GetRequiredService<StockService>().QuantityAsync(_data.CompanyAId, itemId, _warehouseId);
        var posted = await db.JournalEntries.AnyAsync(e => e.SourceType == DocumentTypes.SalesInvoice && e.SourceId == invoiceId);
        return (status, stock, posted);
    }

    // BRD SR-15 acceptance, first half: the warning
    [Fact]
    public async Task Selling_12_with_10_in_stock_shows_a_warning_and_the_accountant_cannot_approve_it()
    {
        var itemId = ItemWithTenInStock();
        var accountant = await LoginAsync("accountant");
        var (path, id) = await SellTwelveAsync(accountant, itemId);

        var page = await accountant.GetStringAsync(path);
        Assert.Contains("Waiting for approval", page);
        Assert.Contains("id=\"stock-warning\"", page);
        Assert.Contains("<td>12.00</td><td>10.00</td><td>2.00</td>", page);
        Assert.DoesNotContain("id=\"approve-sale\"", page);      // no buttons for the accountant

        // and the actions refuse them too, not only the page (SR-33)
        Assert.Equal(HttpStatusCode.Forbidden, (await TestClient.PostFormAsync(accountant, "/Accounts", $"/SalesInvoices/Approve/{id}", new())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await TestClient.PostFormAsync(accountant, "/Accounts", $"/SalesInvoices/Reject/{id}", new())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountant.GetAsync("/SalesInvoices/Approvals")).StatusCode);

        Assert.Equal((InvoiceStatuses.PendingApproval, 10m, false), await StateAsync(id, itemId));
    }

    // BRD SR-15 acceptance, second half: "needs confirmation by an authorized role"
    [Fact]
    public async Task A_chief_accountant_finds_the_sale_approves_it_and_the_stock_falls_below_zero()
    {
        var itemId = ItemWithTenInStock();
        var (path, id) = await SellTwelveAsync(await LoginAsync("accountant"), itemId);
        var chief = await LoginAsync("chief");

        Assert.Contains(path, await chief.GetStringAsync("/SalesInvoices/Approvals"));
        Assert.Contains("id=\"approve-sale\"", await chief.GetStringAsync(path));

        var approved = await TestClient.PostFormAsync(chief, path, $"/SalesInvoices/Approve/{id}", new());

        Assert.Equal(HttpStatusCode.Redirect, approved.StatusCode);
        Assert.Equal((InvoiceStatuses.Posted, -2m, true), await StateAsync(id, itemId));
        var page = await chief.GetStringAsync(path);
        Assert.Contains("id=\"decided\">Approved on", page);
        Assert.DoesNotContain("id=\"approve-sale\"", page);
        Assert.DoesNotContain(path, await chief.GetStringAsync("/SalesInvoices/Approvals"));
    }

    [Fact]
    public async Task A_rejected_sale_is_kept_as_a_record_and_nothing_is_posted_or_moved()
    {
        var itemId = ItemWithTenInStock();
        var (path, id) = await SellTwelveAsync(await LoginAsync("accountant"), itemId);
        var admin = await LoginAsync("admin");                   // an administrator may decide too

        var rejected = await TestClient.PostFormAsync(admin, path, $"/SalesInvoices/Reject/{id}", new());

        Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
        Assert.Equal((InvoiceStatuses.Rejected, 10m, false), await StateAsync(id, itemId));
        Assert.Contains("id=\"decided\">Rejected on", await admin.GetStringAsync(path));
    }

    [Fact]
    public async Task A_sale_already_decided_cannot_be_decided_again()
    {
        var itemId = ItemWithTenInStock();
        var (path, id) = await SellTwelveAsync(await LoginAsync("accountant"), itemId);
        var chief = await LoginAsync("chief");
        await TestClient.PostFormAsync(chief, path, $"/SalesInvoices/Approve/{id}", new());

        var again = await TestClient.PostFormAsync(chief, "/Accounts", $"/SalesInvoices/Reject/{id}", new());

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Contains("is not waiting for approval", await again.Content.ReadAsStringAsync());
        Assert.Equal(InvoiceStatuses.Posted, (await StateAsync(id, itemId)).Status);
    }

    // SR-33 / d5: a chief accountant of A cannot decide a sale of B
    [Fact]
    public async Task A_sale_of_another_company_is_not_found()
    {
        int idOfB;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
            var customer = new Customer { CompanyId = _data.CompanyBId, Name = "B customer " + Guid.NewGuid().ToString("N")[..6] };
            db.Customers.Add(customer);
            db.SaveChanges();
            var invoice = new SalesInvoice
            {
                CompanyId = _data.CompanyBId, PartnerId = customer.Id, Number = "B-" + Guid.NewGuid().ToString("N")[..6],
                Currency = "USD", Date = new DateTime(2026, 12, 3), DueDate = new DateTime(2027, 1, 2),
                Status = InvoiceStatuses.PendingApproval
            };
            db.SalesInvoices.Add(invoice);
            db.SaveChanges();
            idOfB = invoice.Id;
        }
        var chief = await LoginAsync("chief");                   // chief accountant of company A

        Assert.Equal(HttpStatusCode.NotFound, (await TestClient.PostFormAsync(chief, "/Accounts", $"/SalesInvoices/Approve/{idOfB}", new())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await chief.GetAsync($"/SalesInvoices/Details/{idOfB}")).StatusCode);

        using var check = _factory.Services.CreateScope();
        Assert.Equal(InvoiceStatuses.PendingApproval,
            (await check.ServiceProvider.GetRequiredService<StockiaDbContext>().SalesInvoices.SingleAsync(i => i.Id == idOfB)).Status);
    }
}
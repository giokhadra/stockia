using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>System test of SR-16 / UC-11 (d3), task 18.2, through the pages: a new purchase or sale is reflected on
/// the stock page as soon as it is saved, per warehouse, with its value at weighted average cost. Also the acceptance
/// scenario shown to Team ARCS (d4) and d5: login, the user's company, any assigned role may read.</summary>
public class StockPageFlowTests : IClassFixture<StockiaFactory>
{
    private readonly StockiaFactory _factory;
    private readonly AccessSeeding.Data _data;
    private readonly int _supplierId, _customerId, _main, _annex, _warehouseOfB;

    public StockPageFlowTests(StockiaFactory factory)
    {
        _factory = factory;
        _data = AccessSeeding.Ensure(factory, "stockpage");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        foreach (var role in Enum.GetValues<PostingAccount>())
        {
            var code = PostingAccountCodes.CodeOf(role);
            if (!db.Accounts.Any(a => a.CompanyId == _data.CompanyAId && a.Code == code))
                db.Accounts.Add(new Account { CompanyId = _data.CompanyAId, Code = code, Name = "Stock page " + role, Type = "Asset" });
        }
        if (!db.Suppliers.Any(p => p.CompanyId == _data.CompanyAId && p.Name == "Beirut Mills"))
            db.Suppliers.Add(new Supplier { CompanyId = _data.CompanyAId, Name = "Beirut Mills" });
        if (!db.Customers.Any(p => p.CompanyId == _data.CompanyAId && p.Name == "Byblos Bakery"))
            db.Customers.Add(new Customer { CompanyId = _data.CompanyAId, Name = "Byblos Bakery" });
        foreach (var (companyId, name) in new[] { (_data.CompanyAId, "Main warehouse"), (_data.CompanyAId, "Annex"), (_data.CompanyBId, "B depot") })
            if (!db.Warehouses.Any(w => w.CompanyId == companyId && w.Name == name))
                db.Warehouses.Add(new Warehouse { CompanyId = companyId, Name = name });
        db.SaveChanges();

        _supplierId = db.Suppliers.Single(p => p.CompanyId == _data.CompanyAId && p.Name == "Beirut Mills").Id;
        _customerId = db.Customers.Single(p => p.CompanyId == _data.CompanyAId && p.Name == "Byblos Bakery").Id;
        _main = db.Warehouses.Single(w => w.CompanyId == _data.CompanyAId && w.Name == "Main warehouse").Id;
        _annex = db.Warehouses.Single(w => w.CompanyId == _data.CompanyAId && w.Name == "Annex").Id;
        _warehouseOfB = db.Warehouses.Single(w => w.CompanyId == _data.CompanyBId && w.Name == "B depot").Id;
    }

    /// <summary>A new stock item for each test, so the tests never add to each other's stock.</summary>
    private (int Id, string Code) NewItem(string name = "Flour")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
        var item = new Item
        {
            CompanyId = _data.CompanyAId, Code = "SP" + Guid.NewGuid().ToString("N")[..6], Name = name, Unit = "bag",
            SalePrice = 15m, VatRate = 11m, IsStock = true
        };
        db.Items.Add(item);
        db.SaveChanges();
        return (item.Id, item.Code);
    }

    private async Task<HttpClient> LoginAsync(string role)
    {
        var client = TestClient.Https(_factory);
        var response = await TestClient.LoginAsync(client, "stockpage-" + role, AccessSeeding.Password);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return client;
    }

    private async Task BuyAsync(HttpClient client, int itemId, int warehouseId, string quantity, string unitPrice)
    {
        var saved = await TestClient.PostFormAsync(client, "/PurchaseInvoices/New", new Dictionary<string, string>
        {
            ["SupplierId"] = _supplierId.ToString(), ["Number"] = "SP-" + Guid.NewGuid().ToString("N")[..8],
            ["Date"] = "2026-11-24", ["DueDate"] = "2026-12-24", ["WarehouseId"] = warehouseId.ToString(),
            ["Lines[0].ItemId"] = itemId.ToString(), ["Lines[0].Quantity"] = quantity, ["Lines[0].UnitPrice"] = unitPrice
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
    }

    private async Task SellAsync(HttpClient client, int itemId, int warehouseId, string quantity)
    {
        var saved = await TestClient.PostFormAsync(client, "/SalesInvoices/New", new Dictionary<string, string>
        {
            ["CustomerId"] = _customerId.ToString(), ["Number"] = "", ["Date"] = "2026-11-26", ["DueDate"] = "2026-12-26",
            ["WarehouseId"] = warehouseId.ToString(),
            ["Lines[0].ItemId"] = itemId.ToString(), ["Lines[0].Quantity"] = quantity, ["Lines[0].UnitPrice"] = ""
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
    }

    private static void AssertLine(string html, int warehouseId, int itemId, string quantity, string average, string value)
    {
        Assert.Contains($"id=\"qty-{warehouseId}-{itemId}\">{quantity}<", html);
        Assert.Contains($"id=\"avg-{warehouseId}-{itemId}\">{average}<", html);
        Assert.Contains($"id=\"value-{warehouseId}-{itemId}\">{value}<", html);
    }

    // d3: the system test of SR-16
    [Fact]
    public async Task Each_purchase_and_sale_shows_on_the_stock_page_as_soon_as_it_is_saved_per_warehouse()
    {
        var (flour, code) = NewItem();
        var client = await LoginAsync("accountant");

        await BuyAsync(client, flour, _main, "10", "5.00");
        AssertLine(await client.GetStringAsync("/Stock"), _main, flour, "10.00", "5.00", "50.00");

        await BuyAsync(client, flour, _main, "10", "7.00");
        AssertLine(await client.GetStringAsync("/Stock"), _main, flour, "20.00", "6.00", "120.00");

        await SellAsync(client, flour, _main, "5");
        var page = await client.GetStringAsync("/Stock");
        AssertLine(page, _main, flour, "15.00", "6.00", "90.00");
        Assert.Contains(code, page);
        Assert.DoesNotContain($"qty-{_annex}-{flour}\"", page);          // the annex holds none of it

        await BuyAsync(client, flour, _annex, "4", "8.00");
        page = await client.GetStringAsync("/Stock");
        AssertLine(page, _main, flour, "15.00", "6.00", "90.00");        // the main warehouse is unchanged
        AssertLine(page, _annex, flour, "4.00", "8.00", "32.00");
    }

    // d4: the acceptance test with Team ARCS (BRD wording)
    [Fact]
    public async Task Acceptance_a_new_purchase_or_sale_is_reflected_on_the_stock_screen_as_soon_as_it_is_saved()
    {
        var (sugar, _) = NewItem("Sugar");
        var client = await LoginAsync("chief");
        Assert.DoesNotContain($"qty-{_main}-{sugar}\"", await client.GetStringAsync("/Stock"));

        await BuyAsync(client, sugar, _main, "50", "2.00");
        AssertLine(await client.GetStringAsync("/Stock"), _main, sugar, "50.00", "2.00", "100.00");

        await SellAsync(client, sugar, _main, "20");
        AssertLine(await client.GetStringAsync("/Stock"), _main, sugar, "30.00", "2.00", "60.00");
    }

    [Fact]
    public async Task Choosing_a_warehouse_shows_only_that_warehouse()
    {
        var (flour, _) = NewItem();
        var client = await LoginAsync("accountant");
        await BuyAsync(client, flour, _main, "3", "1.00");
        await BuyAsync(client, flour, _annex, "2", "1.50");

        var annex = await client.GetStringAsync($"/Stock?warehouseId={_annex}");

        AssertLine(annex, _annex, flour, "2.00", "1.50", "3.00");
        Assert.DoesNotContain($"qty-{_main}-{flour}\"", annex);
        Assert.DoesNotContain("id=\"total-all\"", annex);
    }

    [Fact]
    public async Task The_total_of_a_warehouse_is_the_sum_of_its_lines_to_the_cent()
    {
        var client = await LoginAsync("accountant");
        await BuyAsync(client, NewItem().Id, _main, "3", "3.33");
        await BuyAsync(client, NewItem().Id, _main, "7", "1.11");
        var page = await client.GetStringAsync($"/Stock?warehouseId={_main}");

        using var scope = _factory.Services.CreateScope();
        var levels = await scope.ServiceProvider.GetRequiredService<StockService>().LevelsAsync(_data.CompanyAId, _main);
        var expected = levels.Sum(l => l.Value).ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains($"id=\"total-{_main}\">{expected}<", page);
    }

    // d5: any role assigned to the company may read the stock
    [Fact]
    public async Task A_viewer_can_read_the_stock_page()
    {
        var (flour, _) = NewItem();
        await BuyAsync(await LoginAsync("accountant"), flour, _main, "6", "2.50");

        var viewer = await LoginAsync("viewer");
        AssertLine(await viewer.GetStringAsync("/Stock"), _main, flour, "6.00", "2.50", "15.00");
    }

    // d5 / SR-33: another company's warehouse and stock stay hidden
    [Fact]
    public async Task Another_companys_warehouse_is_not_found_and_its_stock_is_not_listed()
    {
        int itemOfB;   // seeded straight into company B
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StockiaDbContext>();
            var item = new Item { CompanyId = _data.CompanyBId, Code = "BX", Name = "B-secret-item", Unit = "box", IsStock = true };
            db.Items.Add(item);
            db.SaveChanges();
            db.StockMovements.Add(new StockMovement
            {
                CompanyId = _data.CompanyBId, ItemId = item.Id, WarehouseId = _warehouseOfB, Date = new DateTime(2026, 11, 24),
                Type = StockMovementTypes.In, Quantity = 7m, Value = 70m
            });
            db.SaveChanges();
            itemOfB = item.Id;
        }
        var client = await LoginAsync("accountant");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/Stock?warehouseId={_warehouseOfB}")).StatusCode);
        var page = await client.GetStringAsync("/Stock");
        Assert.DoesNotContain("B-secret-item", page);
        Assert.DoesNotContain("B depot", page);
        Assert.DoesNotContain($"id=\"qty-{_warehouseOfB}-{itemOfB}\"", page);
    }

    [Fact]
    public async Task The_stock_page_requires_login()
    {
        var response = await TestClient.Https(_factory).GetAsync("/Stock");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Account/Login", LoginRedirect.PathOf(response));
    }
}

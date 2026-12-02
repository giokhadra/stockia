using Microsoft.EntityFrameworkCore;
using Stockia.Web.Data;
using Stockia.Web.Domain;
using Stockia.Web.Security;
using Stockia.Web.Services;
using Xunit;

namespace Stockia.Tests;

/// <summary>Item 18, SR-16 / UC-11, task 18.1 (d2, written first): the stock query gives the quantity and the value,
/// at weighted average cost, of each item per warehouse. Purchases and sales go through the real services, so the
/// stock page shows exactly what a saved invoice did.</summary>
public class StockLevelTests
{
    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
    }

    private record Setup(StockiaDbContext Db, StockService Stock, PurchaseInvoiceService Purchases, SalesInvoiceService Sales,
        int A, int B, int User, int SupplierId, int CustomerId, int FlourId, int SugarId, int DeliveryId,
        int Main, int Annex, int WarehouseOfB, int FlourOfB);

    private static readonly DateTime Nov24 = new(2026, 11, 24);
    private static int _number;

    private static async Task<Setup> Build()
    {
        var db = new StockiaDbContext(new DbContextOptionsBuilder<StockiaDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var a = new Company { Name = "Cedar Foods SARL", BaseCurrency = "USD" };
        var b = new Company { Name = "Byblos Pharma SAL", BaseCurrency = "USD" };
        db.Companies.AddRange(a, b);
        foreach (var name in CompanyRoles.Readers) db.Roles.Add(new Role { Name = name });
        await db.SaveChangesAsync();

        var user = new AppUser { CompanyId = a.Id, Username = "joy", PasswordHash = "x", DisplayName = "Joy" };
        db.AppUsers.Add(user);
        await db.SaveChangesAsync();
        db.Assignments.Add(new Assignment
        {
            UserId = user.Id, CompanyId = a.Id, RoleId = db.Roles.Single(r => r.Name == CompanyRoles.Accountant).Id
        });

        foreach (var role in Enum.GetValues<PostingAccount>())
            db.Accounts.Add(new Account { CompanyId = a.Id, Code = PostingAccountCodes.CodeOf(role), Name = role.ToString(), Type = "Asset" });
        var flour = new Item { CompanyId = a.Id, Code = "FL", Name = "Flour", Unit = "bag", SalePrice = 15m, VatRate = 11m, IsStock = true };
        var sugar = new Item { CompanyId = a.Id, Code = "SU", Name = "Sugar", Unit = "kg", SalePrice = 3m, VatRate = 11m, IsStock = true };
        var delivery = new Item { CompanyId = a.Id, Code = "DL", Name = "Delivery", Unit = "trip", SalePrice = 20m, VatRate = 0m, IsStock = false };
        var flourOfB = new Item { CompanyId = b.Id, Code = "FL", Name = "Flour of B", Unit = "bag", IsStock = true };
        var main = new Warehouse { CompanyId = a.Id, Name = "Main warehouse" };
        var annex = new Warehouse { CompanyId = a.Id, Name = "Annex" };
        var warehouseOfB = new Warehouse { CompanyId = b.Id, Name = "B warehouse" };
        db.AddRange(flour, sugar, delivery, flourOfB, main, annex, warehouseOfB);
        await db.SaveChangesAsync();

        var rates = new ExchangeRateService(db);
        var posting = new PostingService(new JournalService(new EfJournalRepository(db), rates), new EfPostedDocuments(db),
            new IPostingRule[] { new SalesInvoiceRule(), new PurchaseInvoiceRule() }, new AuditService(db, new TestClock()));
        var purchases = new PurchaseInvoiceService(db, posting, rates);
        var sales = new SalesInvoiceService(db, posting, rates);
        var (supplier, e1) = await purchases.CreateSupplierAsync(a.Id, new SupplierForm("Beirut Mills", null, null));
        var (customer, e2) = await sales.CreateCustomerAsync(a.Id, new CustomerForm("Byblos Bakery", null, null));
        Assert.Null(e1);
        Assert.Null(e2);

        return new Setup(db, new StockService(db), purchases, sales, a.Id, b.Id, user.Id, supplier!.Id, customer!.Id,
            flour.Id, sugar.Id, delivery.Id, main.Id, annex.Id, warehouseOfB.Id, flourOfB.Id);
    }

    private static async Task BuyAsync(Setup s, int warehouseId, params PurchaseLineForm[] lines)
    {
        var (invoice, errors) = await s.Purchases.CreateAsync(s.A, s.User, new PurchaseInvoiceForm(
            s.SupplierId, "PI-" + Interlocked.Increment(ref _number), Nov24, Nov24.AddDays(30), null, null, lines, warehouseId));
        Assert.True(invoice is not null, string.Join("; ", errors));
    }

    private static async Task SellAsync(Setup s, int warehouseId, params SalesLineForm[] lines)
    {
        var (invoice, errors) = await s.Sales.CreateAsync(s.A, s.User, new SalesInvoiceForm(
            s.CustomerId, null, Nov24.AddDays(2), Nov24.AddDays(32), null, null, lines, warehouseId));
        Assert.True(invoice is not null, string.Join("; ", errors));
        Assert.Equal(InvoiceStatuses.Posted, invoice!.Status);
    }

    private static StockLevel Level(IEnumerable<StockLevel> levels, int itemId, int warehouseId) =>
        levels.Single(l => l.ItemId == itemId && l.WarehouseId == warehouseId);

    // ---- quantity per item and warehouse = what came in minus what went out ----

    [Fact]
    public async Task Quantity_per_item_and_warehouse_is_what_came_in_minus_what_went_out()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 30m, 10m), new PurchaseLineForm(s.SugarId, 50m, 2m));
        await BuyAsync(s, s.Annex, new PurchaseLineForm(s.FlourId, 8m, 10m));
        await SellAsync(s, s.Main, new SalesLineForm(s.FlourId, 12m, null), new SalesLineForm(s.SugarId, 20m, null));
        await SellAsync(s, s.Annex, new SalesLineForm(s.FlourId, 3m, null));

        var levels = await s.Stock.LevelsAsync(s.A);

        Assert.Equal(18m, Level(levels, s.FlourId, s.Main).Quantity);    // 30 in − 12 out
        Assert.Equal(30m, Level(levels, s.SugarId, s.Main).Quantity);    // 50 in − 20 out
        Assert.Equal(5m, Level(levels, s.FlourId, s.Annex).Quantity);    //  8 in −  3 out
        Assert.DoesNotContain(levels, l => l.ItemId == s.SugarId && l.WarehouseId == s.Annex);
        Assert.Equal(3, levels.Count);
    }

    // ---- value at weighted average cost ----

    [Fact]
    public async Task Buy_10_at_5_and_10_at_7_then_sell_5_leaves_15_worth_90()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 10m, 5.00m));
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 10m, 7.00m));
        await SellAsync(s, s.Main, new SalesLineForm(s.FlourId, 5m, null));

        var flour = Level(await s.Stock.LevelsAsync(s.A), s.FlourId, s.Main);

        Assert.Equal(15m, flour.Quantity);
        Assert.Equal(90.00m, flour.Value);
        Assert.Equal(6.00m, flour.AverageCost);
    }

    [Fact]
    public async Task The_value_is_the_sum_of_the_movements_and_is_not_rebuilt_from_a_rounded_average()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 3m, 3.33m), new PurchaseLineForm(s.FlourId, 1m, 0.02m));

        var flour = Level(await s.Stock.LevelsAsync(s.A), s.FlourId, s.Main);

        Assert.Equal(4m, flour.Quantity);
        Assert.Equal(10.01m, flour.Value);            // 9.99 + 0.02, to the cent
        Assert.Equal(2.50m, flour.AverageCost);       // 10.01 / 4 = 2.5025, shown as 2.50
    }

    [Fact]
    public async Task Selling_everything_leaves_no_quantity_and_no_value_and_the_line_disappears()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 10m, 5.00m));
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 2m, 0.01m));   // 12 bags worth 50.02
        await SellAsync(s, s.Main, new SalesLineForm(s.FlourId, 12m, null));

        Assert.DoesNotContain(await s.Stock.LevelsAsync(s.A), l => l.ItemId == s.FlourId);
        Assert.Equal(0m, await s.Stock.ValueAsync(s.A, s.FlourId, s.Main));
    }

    // ---- per warehouse, own company only, stock items only ----

    [Fact]
    public async Task One_warehouse_can_be_asked_for_alone()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 10m, 5m));
        await BuyAsync(s, s.Annex, new PurchaseLineForm(s.SugarId, 4m, 2m));

        var annex = await s.Stock.LevelsAsync(s.A, s.Annex);

        var only = Assert.Single(annex);
        Assert.Equal(s.SugarId, only.ItemId);
        Assert.Equal("Annex", only.Warehouse);
        Assert.Equal("Sugar", only.Item);
        Assert.Equal("SU", only.ItemCode);
        Assert.Equal("kg", only.Unit);
    }

    [Fact]
    public async Task Another_companys_stock_and_warehouses_are_never_listed()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 10m, 5m));
        s.Db.StockMovements.Add(new StockMovement
        {
            CompanyId = s.B, ItemId = s.FlourOfB, WarehouseId = s.WarehouseOfB, Date = Nov24,
            Type = StockMovementTypes.In, Quantity = 99m, Value = 999m
        });
        await s.Db.SaveChangesAsync();

        Assert.All(await s.Stock.LevelsAsync(s.A), l => Assert.NotEqual(s.WarehouseOfB, l.WarehouseId));
        Assert.Empty(await s.Stock.LevelsAsync(s.A, s.WarehouseOfB));
    }

    [Fact]
    public async Task A_service_is_never_in_stock()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 10m, 5m), new PurchaseLineForm(s.DeliveryId, 1m, 20m));

        Assert.DoesNotContain(await s.Stock.LevelsAsync(s.A), l => l.ItemId == s.DeliveryId);
    }

    // ---- d6: totals match to 0.01 ----

    [Fact]
    public async Task The_total_of_a_warehouse_is_the_sum_of_its_lines_to_the_cent()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.FlourId, 3m, 3.33m), new PurchaseLineForm(s.SugarId, 7m, 1.11m));
        await BuyAsync(s, s.Annex, new PurchaseLineForm(s.FlourId, 1m, 0.01m));

        var levels = await s.Stock.LevelsAsync(s.A);

        Assert.Equal(9.99m + 7.77m, StockService.TotalValue(levels.Where(l => l.WarehouseId == s.Main)));
        Assert.Equal(17.77m, StockService.TotalValue(levels));
        Assert.Equal(levels.Sum(l => l.Value), StockService.TotalValue(levels));
    }

    [Fact]
    public async Task Lines_are_ordered_by_warehouse_then_item_code()
    {
        var s = await Build();
        await BuyAsync(s, s.Main, new PurchaseLineForm(s.SugarId, 1m, 1m), new PurchaseLineForm(s.FlourId, 1m, 1m));
        await BuyAsync(s, s.Annex, new PurchaseLineForm(s.FlourId, 1m, 1m));

        var levels = await s.Stock.LevelsAsync(s.A);

        Assert.Equal(new[] { ("Annex", "FL"), ("Main warehouse", "FL"), ("Main warehouse", "SU") },
            levels.Select(l => (l.Warehouse, l.ItemCode)).ToArray());
    }
}

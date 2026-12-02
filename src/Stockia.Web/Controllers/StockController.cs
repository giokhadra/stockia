using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Stockia.Web.Domain;
using Stockia.Web.Services;

namespace Stockia.Web.Controllers;

/// <summary>Item 18 (SR-16): the stock page. WarehouseId is the warehouse chosen in the filter (null: all of them).</summary>
public class StockPageViewModel
{
    public int? WarehouseId { get; set; }
    public List<Warehouse> Warehouses { get; set; } = new();
    public List<StockLevel> Levels { get; set; } = new();

    public IEnumerable<SelectListItem> WarehouseChoices =>
        new[] { new SelectListItem("All warehouses", "") }
            .Concat(Warehouses.Select(w => new SelectListItem(w.Name, w.Id.ToString(), w.Id == WarehouseId)));
}

/// <summary>Item 18, SR-16 / UC-11: the quantity and value, at weighted average cost, of each stock item per warehouse
/// of the chosen company (SR-33). Read-only, so every role assigned to the company may open it.</summary>
[Authorize]
public class StockController : Controller
{
    private readonly StockService _stock;
    private readonly WarehouseService _warehouses;

    public StockController(StockService stock, WarehouseService warehouses)
    {
        _stock = stock;
        _warehouses = warehouses;
    }

    [HttpGet]
    public async Task<IActionResult> Index(int? warehouseId)
    {
        if (User.GetCompanyId() is not int companyId) return Forbid();

        var warehouses = await _warehouses.ListAsync(companyId);
        // a warehouse of another company (or one that does not exist) is not found (d5)
        if (warehouseId is int chosen && warehouses.All(w => w.Id != chosen)) return NotFound();

        return View(new StockPageViewModel
        {
            WarehouseId = warehouseId,
            Warehouses = warehouses,
            Levels = await _stock.LevelsAsync(companyId, warehouseId)
        });
    }
}

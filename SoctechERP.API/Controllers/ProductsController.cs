using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;

[Route("api/[controller]")]
[ApiController]
public class ProductsController : ControllerBase
{
    private readonly AppDbContext _context;

    public ProductsController(AppDbContext context)
    {
        _context = context;
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<Product>>> GetProducts()
    {
        return await _context.Products.ToListAsync();
    }

    // ESTE ES EL MÉTODO QUE NECESITAS PARA CREAR
    [HttpPost]
    public async Task<ActionResult<Product>> PostProduct(Product product)
    {
        // Validar duplicados de SKU/Código
        if (await _context.Products.AnyAsync(p => p.Sku == product.Sku))
        {
            return BadRequest("Ya existe un producto con ese SKU / Código.");
        }

        // El stock inicial ingresa al depósito principal para que el total coincida con los depósitos.
        var initialStock = product.Stock;
        if (initialStock < 0) return BadRequest("El stock inicial no puede ser negativo.");

        var ledger = new StockLedger(_context);
        Warehouse? warehouse = null;
        if (initialStock > 0)
        {
            warehouse = await ledger.ResolveWarehouseAsync(null);
            if (warehouse == null) return BadRequest("No hay un depósito principal para cargar el stock inicial.");
        }

        product.Id = Guid.NewGuid();
        product.Stock = 0;

        using var transaction = await _context.Database.BeginTransactionAsync();
        _context.Products.Add(product);
        await _context.SaveChangesAsync();

        if (warehouse != null)
        {
            await ledger.AddAsync(product.Id, warehouse.Id, initialStock);
            _context.StockMovements.Add(new StockMovement
            {
                ProductId = product.Id,
                BranchId = warehouse.BranchId,
                TargetWarehouseId = warehouse.Id,
                MovementType = StockMovementType.InitialBalance,
                Quantity = initialStock,
                UnitCost = product.CostPrice,
                Date = DateTime.UtcNow,
                Description = "Saldo inicial"
            });
            await _context.SaveChangesAsync();
            product.Stock = initialStock;
        }

        await transaction.CommitAsync();

        return CreatedAtAction("GetProducts", new { id = product.Id }, product);
    }
}
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using System.ComponentModel.DataAnnotations;

// Sin Stock: el stock inicial siempre es 0 y solo cambia con movimientos (recepciones, despachos, etc.)
public class CreateProductDto
{
    [Required]
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public string? Description { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal CostPrice { get; set; }
    public bool IsActive { get; set; } = true;
    public bool RequiresConsumptionControl { get; set; } = true;
}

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
    public async Task<ActionResult<Product>> PostProduct(CreateProductDto dto)
    {
        // Validar duplicados de SKU/Código
        if (await _context.Products.AnyAsync(p => p.Sku == dto.Sku))
        {
            return BadRequest("Ya existe un producto con ese SKU / Código.");
        }

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = dto.Name,
            Sku = dto.Sku,
            Description = dto.Description,
            UnitPrice = dto.UnitPrice,
            CostPrice = dto.CostPrice,
            Stock = 0,
            IsActive = dto.IsActive,
            RequiresConsumptionControl = dto.RequiresConsumptionControl
        };

        _context.Products.Add(product);
        await _context.SaveChangesAsync();

        return CreatedAtAction("GetProducts", new { id = product.Id }, product);
    }
}
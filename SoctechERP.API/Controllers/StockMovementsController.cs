using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Controllers
{
    public class StockMovementDto
    {
        public Guid ProductId { get; set; }
        public Guid BranchId { get; set; }
        public Guid? SourceWarehouseId { get; set; }
        public Guid? TargetWarehouseId { get; set; }
        
        // Campos nuevos para ERP de Costos
        public Guid? ProjectId { get; set; }
        public Guid? ProjectPhaseId { get; set; }

        public string MovementType { get; set; } = string.Empty;
        public decimal Quantity { get; set; }
        public decimal UnitCost { get; set; }
        public DateTime Date { get; set; }
        public string Description { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
    }

    [Route("api/[controller]")]
    [ApiController]
    public class StockMovementsController : ControllerBase
    {
        private readonly AppDbContext _context;

        public StockMovementsController(AppDbContext context)
        {
            _context = context;
        }

        [HttpPost]
        public async Task<ActionResult<StockMovement>> PostStockMovement(StockMovementDto dto)
        {
            // 1. Parsing robusto del Enum (Admite "Purchase", "Consumption", etc.)
            StockMovementType movementType;
            if (Enum.TryParse(dto.MovementType, true, out StockMovementType parsed) && Enum.IsDefined(parsed))
            {
                movementType = parsed;
            }
            else if (string.Equals(dto.MovementType, "Consumption", StringComparison.OrdinalIgnoreCase))
            {
                movementType = StockMovementType.ProjectConsumption;
            }
            else
            {
                return BadRequest($"Tipo de movimiento '{dto.MovementType}' no reconocido.");
            }

            bool movesStock = movementType is StockMovementType.PurchaseReception
                                           or StockMovementType.StockTransfer
                                           or StockMovementType.ProjectConsumption;
            if (movesStock && dto.Quantity <= 0)
                return BadRequest("La cantidad debe ser mayor a cero.");

            if (movementType == StockMovementType.ProjectConsumption && !dto.SourceWarehouseId.HasValue)
                return BadRequest("Un consumo de obra requiere un depósito de origen.");

            var product = await _context.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == dto.ProductId);
            if (product == null) return BadRequest("Producto no encontrado.");

            // Only inbound valuations may carry a caller-supplied price; anything leaving or moving
            // inside the company is valued at the product's current cost, which project costing sums.
            decimal unitCost;
            if (movementType is StockMovementType.PurchaseReception or StockMovementType.InitialBalance)
            {
                if (dto.UnitCost < 0) return BadRequest("El costo unitario no puede ser negativo.");
                unitCost = dto.UnitCost;
            }
            else
            {
                unitCost = product.CostPrice;
            }

            var movement = new StockMovement
            {
                Id = Guid.NewGuid(),
                ProductId = dto.ProductId,
                BranchId = dto.BranchId,
                SourceWarehouseId = dto.SourceWarehouseId,
                TargetWarehouseId = dto.TargetWarehouseId,
                ProjectId = dto.ProjectId,          // Imputación de Obra
                ProjectPhaseId = dto.ProjectPhaseId, // Imputación de Fase
                MovementType = movementType,
                Quantity = dto.Quantity,
                UnitCost = unitCost,
                Date = dto.Date.ToUniversalTime(),
                Description = dto.Description,
                Reference = dto.Reference
            };

            using var transaction = await _context.Database.BeginTransactionAsync();
            try 
            {
                // A. RECEPCIÓN (Suma)
                if (movementType == StockMovementType.PurchaseReception && movement.TargetWarehouseId.HasValue)
                {
                    await AddStockAsync(movement.ProductId, movement.TargetWarehouseId.Value, movement.Quantity);
                }
                // B. TRANSFERENCIA (Resta Origen -> Suma Destino)
                else if (movementType == StockMovementType.StockTransfer && movement.SourceWarehouseId.HasValue && movement.TargetWarehouseId.HasValue)
                {
                    await RemoveStockAsync(movement.ProductId, movement.SourceWarehouseId.Value, movement.Quantity);
                    await AddStockAsync(movement.ProductId, movement.TargetWarehouseId.Value, movement.Quantity);
                }
                // C. CONSUMO DE OBRA (Resta Origen -> Gasto) <--- ¡ESTO FALTABA!
                else if (movementType == StockMovementType.ProjectConsumption)
                {
                    await RemoveStockAsync(movement.ProductId, movement.SourceWarehouseId!.Value, movement.Quantity);
                }
                
                _context.StockMovements.Add(movement);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new { message = "Movimiento registrado correctamente", id = movement.Id });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return BadRequest(new { error = ex.Message });
            }
        }

        private async Task AddStockAsync(Guid productId, Guid warehouseId, decimal qty)
        {
            var stock = await _context.ProductStocks.FirstOrDefaultAsync(ps => ps.ProductId == productId && ps.WarehouseId == warehouseId);
            if (stock == null) {
                stock = new ProductStock { ProductId = productId, WarehouseId = warehouseId, Quantity = 0 };
                _context.ProductStocks.Add(stock);
            }
            stock.Quantity += qty;
        }

        // Single conditional UPDATE so concurrent requests cannot both pass the availability check.
        private async Task RemoveStockAsync(Guid productId, Guid warehouseId, decimal qty)
        {
            var updated = await _context.ProductStocks
                .Where(ps => ps.ProductId == productId && ps.WarehouseId == warehouseId && ps.Quantity >= qty)
                .ExecuteUpdateAsync(s => s.SetProperty(ps => ps.Quantity, ps => ps.Quantity - qty));

            if (updated != 1)
            {
                var available = await _context.ProductStocks
                    .Where(ps => ps.ProductId == productId && ps.WarehouseId == warehouseId)
                    .Select(ps => (decimal?)ps.Quantity)
                    .FirstOrDefaultAsync();
                throw new Exception($"Stock insuficiente. Disponible: {available ?? 0}");
            }
        }
    }
}
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums; // <--- NECESARIO
using SoctechERP.API.Services;

namespace SoctechERP.API.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class PurchaseOrdersController : ControllerBase
    {
        private readonly AppDbContext _context;

        public PurchaseOrdersController(AppDbContext context)
        {
            _context = context;
        }

        // GET: Listar órdenes
        [HttpGet]
        public async Task<ActionResult<IEnumerable<PurchaseOrder>>> GetOrders()
        {
            return await _context.PurchaseOrders
                                 .Include(o => o.Items)
                                 .OrderByDescending(o => o.Date)
                                 .ToListAsync();
        }

        // GET: Obtener una orden
        [HttpGet("{id}")]
        public async Task<ActionResult<PurchaseOrder>> GetOrder(Guid id)
        {
            var order = await _context.PurchaseOrders.Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == id);
            if (order == null) return NotFound();
            return order;
        }

        // POST: Crear orden
        [HttpPost]
        public async Task<ActionResult<PurchaseOrder>> PostOrder(PurchaseOrder order)
        {
            order.OrderNumber = "OC-" + DateTime.Now.ToString("yyMMdd-HHmm");
            order.Status = "Pending";
            order.Date = DateTime.UtcNow;
            _context.PurchaseOrders.Add(order);
            await _context.SaveChangesAsync();
            return CreatedAtAction(nameof(GetOrder), new { id = order.Id }, order);
        }

        // PUT: RECIBIR MERCADERÍA
        // Sin warehouseId la mercadería ingresa al depósito principal (IsMain).
        [HttpPut("{id}/receive")]
        public async Task<IActionResult> ReceiveOrder(Guid id, [FromQuery] Guid? warehouseId = null)
        {
            var order = await _context.PurchaseOrders
                                      .Include(o => o.Items)
                                      .FirstOrDefaultAsync(o => o.Id == id);
            
            if (order == null) return NotFound("Orden no encontrada.");

            // Validar estado
            if (order.Status == "Received" || order.Status == "Finished") 
                return BadRequest($"Esta orden ya fue procesada (Estado: {order.Status}).");

            if (order.Items == null || !order.Items.Any()) return BadRequest("La orden no tiene ítems.");

            var ledger = new StockLedger(_context);
            var warehouse = await ledger.ResolveWarehouseAsync(warehouseId);
            if (warehouse == null) return BadRequest("Depósito de destino no encontrado. Indique warehouseId.");

            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // Transición de estado condicional: una segunda recepción concurrente no vuelve a sumar stock
                var claimed = await _context.PurchaseOrders
                    .Where(o => o.Id == id && o.Status != "Received" && o.Status != "Finished")
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Received"));
                if (claimed == 0) throw new InvalidOperationException("Esta orden ya fue procesada.");

                foreach (var item in order.Items)
                {
                    var quantity = (decimal)item.Quantity;
                    if (quantity == 0) continue;

                    // 1. Movimiento de Stock
                    var movement = new StockMovement
                    {
                        ProductId = item.ProductId,
                        BranchId = warehouse.BranchId,
                        TargetWarehouseId = warehouse.Id,
                        ProjectId = order.ProjectId, // Imputamos a la obra si existe
                        Quantity = quantity, 
                        
                        // CORRECCIÓN: Usamos Enum
                        MovementType = StockMovementType.PurchaseReception,
                        
                        UnitCost = item.UnitPrice,
                        Date = DateTime.UtcNow,
                        Description = $"Recepción OC: {order.OrderNumber}"
                    };
                    _context.StockMovements.Add(movement);

                    // 2. Stock del depósito + total del producto
                    await ledger.AddAsync(item.ProductId, warehouse.Id, quantity);
                    if (item.UnitPrice > 0)
                    {
                        await _context.Products
                            .Where(p => p.Id == item.ProductId)
                            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CostPrice, item.UnitPrice));
                    }
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return BadRequest(ex.Message);
            }

            return Ok(new { message = "Orden recibida y Stock actualizado correctamente", orderId = order.Id });
        }
    }
}
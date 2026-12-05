using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums; // <--- NECESARIO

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
        [HttpPut("{id}/receive")]
        public async Task<IActionResult> ReceiveOrder(Guid id)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();

            // La transición de estado es la única puerta: si otra solicitud ya recibió
            // (o está recibiendo) esta orden, la fila no cambia y no se toca el stock.
            var claimed = await _context.PurchaseOrders
                                        .Where(o => o.Id == id && o.Status != "Received" && o.Status != "Finished")
                                        .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "Received"));

            if (claimed == 0)
            {
                await transaction.RollbackAsync();
                var current = await _context.PurchaseOrders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id);
                if (current == null) return NotFound("Orden no encontrada.");
                return BadRequest($"Esta orden ya fue procesada (Estado: {current.Status}).");
            }

            var order = await _context.PurchaseOrders
                                      .AsNoTracking()
                                      .Include(o => o.Items)
                                      .FirstAsync(o => o.Id == id);

            if (order.Items == null || !order.Items.Any())
            {
                await transaction.RollbackAsync();
                return BadRequest("La orden no tiene ítems.");
            }

            foreach (var item in order.Items)
            {
                // 1. Movimiento de Stock
                var movement = new StockMovement
                {
                    ProductId = item.ProductId,
                    ProjectId = order.ProjectId, // Imputamos a la obra si existe
                    Quantity = (decimal)item.Quantity, 
                    
                    // CORRECCIÓN: Usamos Enum
                    MovementType = StockMovementType.PurchaseReception,
                    
                    UnitCost = item.UnitPrice,
                    Date = DateTime.UtcNow,
                    Description = $"Recepción OC: {order.OrderNumber}"
                };
                _context.StockMovements.Add(movement);

                // 2. Actualizar Stock Físico (Legacy) sobre el valor vigente en la base
                var qty = (decimal)item.Quantity;
                var unitPrice = item.UnitPrice;
                await _context.Products
                    .Where(p => p.Id == item.ProductId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.Stock, p => p.Stock + qty)
                        .SetProperty(p => p.CostPrice, p => unitPrice > 0 ? unitPrice : p.CostPrice));
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok(new { message = "Orden recibida y Stock actualizado correctamente", orderId = order.Id });
        }
    }
}
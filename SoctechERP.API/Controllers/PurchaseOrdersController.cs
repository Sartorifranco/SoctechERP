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
            var order = await _context.PurchaseOrders
                                      .Include(o => o.Items)
                                      .FirstOrDefaultAsync(o => o.Id == id);
            
            if (order == null) return NotFound("Orden no encontrada.");

            // Validar estado
            if (order.Status == "Received" || order.Status == "Finished") 
                return BadRequest($"Esta orden ya fue procesada (Estado: {order.Status}).");

            if (order.Items == null || !order.Items.Any()) return BadRequest("La orden no tiene ítems.");

            var lines = new List<(PurchaseOrderItem Item, decimal Quantity)>();
            foreach (var item in order.Items)
            {
                decimal quantity;
                try { quantity = (decimal)item.Quantity; }
                catch (OverflowException) { return BadRequest("La cantidad de cada ítem debe ser un número válido."); }

                if (quantity <= 0) return BadRequest("La cantidad de cada ítem debe ser mayor a cero.");
                lines.Add((item, quantity));
            }

            order.Status = "Received";

            foreach (var (item, quantity) in lines)
            {
                // 1. Movimiento de Stock
                var movement = new StockMovement
                {
                    ProductId = item.ProductId,
                    ProjectId = order.ProjectId, // Imputamos a la obra si existe
                    Quantity = quantity, 
                    
                    // CORRECCIÓN: Usamos Enum
                    MovementType = StockMovementType.PurchaseReception,
                    
                    UnitCost = item.UnitPrice,
                    Date = DateTime.UtcNow,
                    Description = $"Recepción OC: {order.OrderNumber}"
                };
                _context.StockMovements.Add(movement);

                // 2. Actualizar Stock Físico (Legacy)
                var product = await _context.Products.FindAsync(item.ProductId);
                if (product != null)
                {
                    product.Stock += quantity;
                    if (item.UnitPrice > 0) product.CostPrice = item.UnitPrice; 
                }
            }

            await _context.SaveChangesAsync();
            return Ok(new { message = "Orden recibida y Stock actualizado correctamente", orderId = order.Id });
        }
    }
}
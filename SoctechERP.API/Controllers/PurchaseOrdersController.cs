using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums; // <--- NECESARIO

namespace SoctechERP.API.Controllers
{
    [Authorize]
    [Route("api/[controller]")]
    [ApiController]
    public class PurchaseOrdersController : ControllerBase
    {
        private const string PendingStatus = "Pending";
        private const string ReceivedStatus = "Received";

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
            order.Status = PendingStatus;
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
            if (order.Status != PendingStatus)
                return BadRequest($"Esta orden ya fue procesada (Estado: {order.Status}).");

            if (order.Items == null || !order.Items.Any()) return BadRequest("La orden no tiene ítems.");

            // Validamos TODAS las líneas antes de tocar stock o costos: una línea inválida rechaza la recepción completa.
            var receivedQuantities = new Dictionary<PurchaseOrderItem, decimal>();
            foreach (var item in order.Items)
            {
                if (!TryGetReceivableQuantity(item.Quantity, out var quantity))
                    return BadRequest($"Cantidad inválida para el producto {item.ProductId}: debe ser mayor a cero.");

                receivedQuantities[item] = quantity;
            }

            var products = new Dictionary<Guid, Product>();
            foreach (var productId in order.Items.Select(i => i.ProductId).Distinct())
            {
                var product = await _context.Products.FindAsync(productId);
                if (product == null) return BadRequest($"Producto no encontrado ID: {productId}");
                products[productId] = product;
            }

            // Proveedores no relacionales (InMemory) no soportan transacciones.
            await using var transaction = _context.Database.IsRelational()
                ? await _context.Database.BeginTransactionAsync()
                : null;

            // 1. Reclamar la orden: Status es token de concurrencia, así que este guardado solo
            // prospera si la orden sigue "Pending". Se guarda sola, antes de tocar stock o costos.
            order.Status = ReceivedStatus;
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Conflict("Esta orden ya fue procesada por otra recepción.");
            }

            foreach (var item in order.Items)
            {
                var quantity = receivedQuantities[item];
                var product = products[item.ProductId];

                // 1. Movimiento de Stock
                var movement = new StockMovement
                {
                    ProductId = item.ProductId,
                    ProjectId = order.ProjectId, // Imputamos a la obra si existe
                    Quantity = quantity,
                    
                    // CORRECCIÓN: Usamos Enum
                    MovementType = StockMovementType.PurchaseReception,
                    
                    UnitCost = item.UnitPrice > 0 ? item.UnitPrice : product.CostPrice,
                    Date = DateTime.UtcNow,
                    Description = $"Recepción OC: {order.OrderNumber}"
                };
                _context.StockMovements.Add(movement);

                // 2. Actualizar Stock Físico (Legacy) + Precio Promedio Ponderado
                if (item.UnitPrice > 0)
                {
                    product.CostPrice = product.Stock > 0
                        ? ((product.Stock * product.CostPrice) + (quantity * item.UnitPrice)) / (product.Stock + quantity)
                        : item.UnitPrice;
                }
                product.Stock += quantity;
            }

            await _context.SaveChangesAsync();
            if (transaction != null) await transaction.CommitAsync();

            return Ok(new { message = "Orden recibida y Stock actualizado correctamente", orderId = order.Id });
        }

        private static bool TryGetReceivableQuantity(double value, out decimal quantity)
        {
            quantity = 0;
            if (!double.IsFinite(value) || value <= 0 || value >= (double)decimal.MaxValue) return false;

            quantity = (decimal)value;
            return quantity > 0;
        }
    }
}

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
    public class DispatchController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly ConsumptionApprovalService _approvalService;

        public DispatchController(AppDbContext context, ConsumptionApprovalService approvalService)
        {
            _context = context;
            _approvalService = approvalService;
        }

        // GET: api/Dispatch
        [HttpGet]
        public async Task<ActionResult<IEnumerable<Dispatch>>> GetDispatches()
        {
            return await _context.Dispatches
                                 .Include(d => d.Items)
                                 .OrderByDescending(d => d.Date)
                                 .ToListAsync();
        }

        // POST: api/Dispatch
        [HttpPost]
        public async Task<ActionResult<Dispatch>> PostDispatch(Dispatch dispatch)
        {
            // 1. Validar que vengan ítems
            if (dispatch.Items == null || !dispatch.Items.Any())
                return BadRequest("Debes seleccionar al menos un producto.");

            // 2. Validar Obra
            var project = await _context.Projects.FindAsync(dispatch.ProjectId);
            if (project == null) return BadRequest("La obra seleccionada no existe.");

            var approverId = await _approvalService.ResolveApproverAsync(User);

            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                // 3. Buscar Productos y validar Seguridad ABC antes de tocar stock
                var products = new Dictionary<Guid, Product>();
                foreach (var productId in dispatch.Items.Select(i => i.ProductId).Distinct())
                {
                    var product = await _context.Products.FindAsync(productId);
                    if (product == null) throw new Exception($"Producto no encontrado ID: {productId}");

                    if (product.RequiresConsumptionControl && approverId == null)
                        throw new Exception(ConsumptionApprovalService.MissingApprovalMessage(product.Name));

                    products[productId] = product;
                }

                // Completar datos del encabezado
                dispatch.Id = Guid.NewGuid();
                dispatch.DispatchNumber = "REM-" + DateTime.Now.ToString("yyMMdd-HHmm");
                dispatch.Date = DateTime.UtcNow;
                dispatch.ProjectName = project.Name;

                foreach (var item in dispatch.Items)
                {
                    var product = products[item.ProductId];

                    // 4. Validar Stock
                    if (product.Stock < (decimal)item.Quantity)
                        throw new Exception($"Stock insuficiente para '{product.Name}'. Disponible: {product.Stock}");

                    // 5. Restar Stock
                    product.Stock -= (decimal)item.Quantity;

                    // 6. Validar nombre de la Fase
                    string phaseName = !string.IsNullOrEmpty(item.ProjectPhaseName) 
                                       ? item.ProjectPhaseName 
                                       : "General";

                    // 7. Generar Movimiento (StockMovement)
                    var movement = new StockMovement
                    {
                        Id = Guid.NewGuid(),
                        ProductId = item.ProductId,
                        ProjectId = dispatch.ProjectId,
                        
                        // Cantidad negativa = Salida
                        Quantity = -1 * (decimal)item.Quantity, 
                        
                        // CORRECCIÓN: Usamos el Enum
                        MovementType = StockMovementType.ProjectConsumption,
                        
                        UnitCost = product.CostPrice, // <--- Importante guardar el costo histórico
                        Date = DateTime.UtcNow,
                        Description = $"Salida a {project.Name} ({phaseName}) - {dispatch.Note}"
                    };
                    
                    _context.StockMovements.Add(movement);

                    // Vincular IDs internos del ítem
                    item.DispatchId = dispatch.Id;
                    item.ProductName = product.Name;
                }

                _context.Dispatches.Add(dispatch);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return Ok(new { message = "Salida registrada correctamente", dispatchId = dispatch.Id, dispatchNumber = dispatch.DispatchNumber });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                return BadRequest(new { error = ex.Message });
            }
        }
    }
}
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

        public DispatchController(AppDbContext context)
        {
            _context = context;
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
        // Sin warehouseId la salida se descuenta del depósito principal (IsMain).
        [HttpPost]
        public async Task<ActionResult<Dispatch>> PostDispatch(Dispatch dispatch, [FromQuery] Guid? warehouseId = null)
        {
            // 1. Validar que vengan ítems
            if (dispatch.Items == null || !dispatch.Items.Any())
                return BadRequest("Debes seleccionar al menos un producto.");

            // 2. Validar Obra
            var project = await _context.Projects.FindAsync(dispatch.ProjectId);
            if (project == null) return BadRequest("La obra seleccionada no existe.");

            var ledger = new StockLedger(_context);
            var warehouse = await ledger.ResolveWarehouseAsync(warehouseId);
            if (warehouse == null) return BadRequest("Depósito de origen no encontrado. Indique warehouseId.");

            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                // Completar datos del encabezado
                dispatch.Id = Guid.NewGuid();
                dispatch.DispatchNumber = "REM-" + DateTime.Now.ToString("yyMMdd-HHmm");
                dispatch.Date = DateTime.UtcNow;
                dispatch.ProjectName = project.Name;

                foreach (var item in dispatch.Items)
                {
                    // 3. Buscar Producto
                    var product = await _context.Products.FindAsync(item.ProductId);
                    if (product == null) throw new Exception($"Producto no encontrado ID: {item.ProductId}");

                    // 4. Restar Stock del depósito y del total (falla si alguno no alcanza)
                    await ledger.RemoveAsync(item.ProductId, warehouse.Id, (decimal)item.Quantity, product.Name);

                    // 5. Validar nombre de la Fase
                    string phaseName = !string.IsNullOrEmpty(item.ProjectPhaseName) 
                                       ? item.ProjectPhaseName 
                                       : "General";

                    // 6. Generar Movimiento (StockMovement)
                    var movement = new StockMovement
                    {
                        Id = Guid.NewGuid(),
                        BranchId = warehouse.BranchId,
                        SourceWarehouseId = warehouse.Id,
                        ProductId = item.ProductId,
                        ProjectId = dispatch.ProjectId,
                        ProjectPhaseId = item.ProjectPhaseId,
                        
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
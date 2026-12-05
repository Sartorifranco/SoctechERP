using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace SoctechERP.API.Services
{
    public class LogisticsService
    {
        private readonly AppDbContext _context;

        public LogisticsService(AppDbContext context)
        {
            _context = context;
        }

        // --- 1. ENTRADA (RECEPCIÓN) + CÁLCULO PPP ---
        public async Task ConfirmReceiptAsync(Guid receiptId)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                var receipt = await _context.GoodsReceipts
                                    .Include(r => r.Items)
                                    .FirstOrDefaultAsync(r => r.Id == receiptId);

                if (receipt == null) throw new Exception("Remito no encontrado");
                if (receipt.Status == ReceiptStatus.Confirmed) throw new Exception("Remito ya procesado");

                var claimed = await _context.GoodsReceipts
                    .Where(r => r.Id == receiptId && r.Status != ReceiptStatus.Confirmed)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReceiptStatus.Confirmed));
                if (claimed != 1) throw new Exception("Remito ya procesado");

                var po = await _context.PurchaseOrders
                                .Include(p => p.Items)
                                .FirstOrDefaultAsync(p => p.Id == receipt.PurchaseOrderId);

                foreach (var item in receipt.Items)
                {
                    if (item.QuantityReceived > 0)
                    {
                        var poItem = po?.Items.FirstOrDefault(i => i.ProductId == item.ProductId);
                        decimal incomingCost = poItem?.UnitPrice ?? 0;

                        // A. Generar Movimiento Físico
                        var movement = new StockMovement
                        {
                            Id = Guid.NewGuid(),
                            CompanyId = receipt.CompanyId,
                            BranchId = receipt.TargetBranchId,
                            SourceWarehouseId = null,
                            TargetWarehouseId = receipt.TargetWarehouseId,
                            ProductId = item.ProductId,
                            Date = receipt.ReceptionDate,
                            Quantity = item.QuantityReceived,
                            UnitCost = incomingCost,
                            MovementType = StockMovementType.PurchaseReception,
                            Reference = receipt.RemitoNumber,
                            Description = $"Ingreso OC-{po?.OrderNumber}",
                            RelatedGoodsReceiptId = receipt.Id,
                            ProjectId = po?.ProjectId
                        };
                        _context.StockMovements.Add(movement);

                        // B. ACTUALIZACIÓN FINANCIERA (PPP)
                        // Recalculamos el Precio Promedio Ponderado del producto en un único UPDATE
                        // Fórmula: ((StockActual * CostoActual) + (Entra * CostoEntra)) / (StockActual + Entra)
                        decimal incoming = item.QuantityReceived;
                        await _context.Products
                            .Where(p => p.Id == item.ProductId)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(p => p.CostPrice, p => p.Stock + incoming > 0
                                    ? (p.Stock * p.CostPrice + incoming * incomingCost) / (p.Stock + incoming)
                                    : p.CostPrice)
                                .SetProperty(p => p.Stock, p => p.Stock + incoming));
                    }
                }

                receipt.Status = ReceiptStatus.Confirmed;
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        // --- 2. SALIDA (VALE DE CONSUMO) ---
        public async Task<StockWithdrawal> ProcessWithdrawalAsync(StockWithdrawal withdrawal)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                // Validación de integridad
                if (!withdrawal.Items.Any()) throw new Exception("El vale está vacío.");

                // Generamos número si no viene (Simulado)
                if (string.IsNullOrEmpty(withdrawal.WithdrawalNumber))
                    withdrawal.WithdrawalNumber = $"VALE-{DateTime.UtcNow.Ticks.ToString()[^6..]}";

                // Obtenemos la Sucursal dueña del Depósito
                var warehouse = await _context.Warehouses.FindAsync(withdrawal.WarehouseId);
                Guid branchId = warehouse?.BranchId ?? Guid.Empty;

                foreach (var item in withdrawal.Items)
                {
                    // 1. Bloquear producto, validar y restar stock (se revierte si algo falla)
                    var product = await _context.IssueProductStockAsync(item.ProductId, item.Quantity);

                    // 2. Validar Seguridad ABC (Híbrido)
                    if (product.RequiresConsumptionControl && withdrawal.ApprovedByUserId == null)
                        throw new Exception($"El producto {product.Name} requiere autorización de Supervisor (Clase A).");

                    // 3. Generar Movimiento de Salida (Gasto)
                    // Usamos el CostPrice actual (que es el PPP calculado en la entrada)
                    decimal costAtExit = product.CostPrice;

                    var movement = new StockMovement
                    {
                        Id = Guid.NewGuid(),
                        BranchId = branchId,
                        SourceWarehouseId = withdrawal.WarehouseId,
                        TargetWarehouseId = null, // Se consume
                        
                        ProductId = item.ProductId,
                        ProjectId = withdrawal.ProjectId,      // Imputación
                        ProjectPhaseId = withdrawal.ProjectPhaseId, 

                        MovementType = StockMovementType.ProjectConsumption,
                        Quantity = item.Quantity * -1, // Negativo
                        UnitCost = costAtExit,
                        
                        Date = withdrawal.WithdrawalDate,
                        Reference = withdrawal.WithdrawalNumber,
                        Description = $"Consumo Obra: {withdrawal.Description}"
                    };

                    _context.StockMovements.Add(movement);

                    // 4. Actualizar Item del Vale (Snapshot financiero)
                    item.UnitCostSnapshot = costAtExit;
                    item.TotalCost = costAtExit * item.Quantity;
                    item.ProductName = product.Name; 

                    // 5. Actualizar Costo Real de la Fase (Dashboard)
                    var itemCost = item.TotalCost;
                    await _context.ProjectPhases
                        .Where(p => p.Id == withdrawal.ProjectPhaseId)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.ActualMaterialCost, p => p.ActualMaterialCost + itemCost));
                }

                _context.StockWithdrawals.Add(withdrawal);
                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                return withdrawal;
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }
    }
}
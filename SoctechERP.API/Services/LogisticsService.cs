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
        public async Task ConfirmReceiptAsync(Guid receiptId, Guid userId)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                await EnsureCanReceiveAsync(userId);

                // Tomamos el remito en un solo paso (Draft -> Confirmed) para que dos
                // confirmaciones simultáneas no puedan impactar el mismo remito.
                var claimed = await _context.GoodsReceipts
                    .Where(r => r.Id == receiptId && r.Status == ReceiptStatus.Draft)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, ReceiptStatus.Confirmed));
                if (claimed == 0) throw new InvalidOperationException("Remito no encontrado o ya procesado");

                // Las cantidades se leen una única vez y se usan exactamente esas.
                var receipt = await _context.GoodsReceipts
                                    .Include(r => r.Items)
                                    .SingleAsync(r => r.Id == receiptId);

                var po = await LockOpenPurchaseOrderAsync(receipt.PurchaseOrderId);

                await PostReceiptAsync(receipt, po);

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        // Recepción completa de una OC: ingresa sólo lo que queda pendiente de recibir.
        public async Task<GoodsReceipt> ReceivePurchaseOrderAsync(Guid purchaseOrderId, Guid userId)
        {
            using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                await EnsureCanReceiveAsync(userId);

                var po = await LockOpenPurchaseOrderAsync(purchaseOrderId);
                var ordered = ReceivableLines(po);
                var received = await ConfirmedQuantitiesAsync(po.Id, excludeReceiptId: null);

                var receipt = new GoodsReceipt
                {
                    Id = Guid.NewGuid(),
                    PurchaseOrderId = po.Id,
                    ProviderId = po.ProviderId,
                    RemitoNumber = po.OrderNumber,
                    ReceptionDate = DateTime.UtcNow,
                    ReceivedByUserId = userId,
                    Status = ReceiptStatus.Confirmed
                };

                foreach (var (productId, line) in ordered)
                {
                    var open = line.Quantity - received.GetValueOrDefault(productId);
                    if (open <= 0) continue;

                    receipt.Items.Add(new GoodsReceiptItem
                    {
                        Id = Guid.NewGuid(),
                        GoodsReceiptId = receipt.Id,
                        ProductId = productId,
                        QuantityOrdered = line.Quantity,
                        QuantityReceived = open
                    });
                }

                if (receipt.Items.Count == 0) throw new InvalidOperationException("La orden no tiene cantidades pendientes de recibir.");

                _context.GoodsReceipts.Add(receipt);
                await PostReceiptAsync(receipt, po);

                await _context.PurchaseOrders
                    .Where(p => p.Id == po.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "Received"));

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();
                return receipt;
            }
            catch
            {
                await transaction.RollbackAsync();
                throw;
            }
        }

        private async Task EnsureCanReceiveAsync(Guid userId)
        {
            var role = await _context.Users
                .Where(u => u.Id == userId)
                .Select(u => u.Role)
                .SingleOrDefaultAsync();
            if (role == null) throw new UnauthorizedAccessException("Usuario no autorizado para recibir mercadería.");
            if (role == "SuperAdmin") return;

            var hasStockIn = await _context.UserPermissions
                .Where(p => p.UserId == userId && p.IsEnabled)
                .Join(_context.SystemModules, p => p.ModuleId, m => m.Id, (p, m) => m.Code)
                .AnyAsync(code => code == "STOCK_IN");
            if (!hasStockIn) throw new UnauthorizedAccessException("Usuario no autorizado para recibir mercadería.");
        }

        // Bloquea la fila de la OC hasta el commit, así las recepciones concurrentes
        // contra la misma orden ven las cantidades ya confirmadas por las otras.
        private async Task<PurchaseOrder> LockOpenPurchaseOrderAsync(Guid purchaseOrderId)
        {
            var locked = await _context.PurchaseOrders
                .Where(p => p.Id == purchaseOrderId && p.Status != "Received" && p.Status != "Finished")
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, p => p.Status));
            if (locked == 0) throw new InvalidOperationException("Orden de compra inexistente o ya cerrada.");

            return await _context.PurchaseOrders
                .AsNoTracking()
                .Include(p => p.Items)
                .SingleAsync(p => p.Id == purchaseOrderId);
        }

        private sealed record ReceivableLine(decimal Quantity, decimal UnitPrice);

        // Sólo se puede recibir lo que la OC pide con cantidad y precio positivos.
        private static Dictionary<Guid, ReceivableLine> ReceivableLines(PurchaseOrder po) =>
            po.Items
                .Where(i => i.Quantity > 0 && i.UnitPrice > 0)
                .GroupBy(i => i.ProductId)
                .ToDictionary(
                    g => g.Key,
                    g =>
                    {
                        var quantity = g.Sum(i => (decimal)i.Quantity);
                        var value = g.Sum(i => (decimal)i.Quantity * i.UnitPrice);
                        return new ReceivableLine(quantity, value / quantity);
                    });

        private async Task<Dictionary<Guid, decimal>> ConfirmedQuantitiesAsync(Guid purchaseOrderId, Guid? excludeReceiptId)
        {
            var receipts = _context.GoodsReceipts
                .Where(r => r.PurchaseOrderId == purchaseOrderId && r.Status == ReceiptStatus.Confirmed);
            if (excludeReceiptId is Guid excluded)
                receipts = receipts.Where(r => r.Id != excluded);

            var lines = await _context.GoodsReceiptItems
                .AsNoTracking()
                .Join(receipts, i => i.GoodsReceiptId, r => r.Id, (i, r) => new { i.ProductId, i.QuantityReceived })
                .ToListAsync();

            return lines
                .Where(l => l.QuantityReceived > 0)
                .GroupBy(l => l.ProductId)
                .ToDictionary(g => g.Key, g => g.Sum(l => l.QuantityReceived));
        }

        private async Task PostReceiptAsync(GoodsReceipt receipt, PurchaseOrder po)
        {
            var ordered = ReceivableLines(po);
            var received = await ConfirmedQuantitiesAsync(po.Id, receipt.Id);

            foreach (var item in receipt.Items)
            {
                if (item.QuantityReceived < 0) throw new InvalidOperationException("La cantidad recibida no puede ser negativa.");
                if (item.QuantityReceived == 0) continue;

                if (!ordered.TryGetValue(item.ProductId, out var line))
                    throw new InvalidOperationException($"El producto {item.ProductId} no figura en la OC-{po.OrderNumber} con cantidad y precio válidos.");

                var total = received.GetValueOrDefault(item.ProductId) + item.QuantityReceived;
                if (total > line.Quantity)
                    throw new InvalidOperationException($"La cantidad recibida del producto {item.ProductId} supera lo pendiente en la OC-{po.OrderNumber}.");
                received[item.ProductId] = total;

                var product = await _context.Products.FindAsync(item.ProductId)
                              ?? throw new InvalidOperationException($"Producto {item.ProductId} no existe");

                // A. Generar Movimiento Físico
                var movement = new StockMovement
                {
                    Id = Guid.NewGuid(),
                    CompanyId = receipt.CompanyId,
                    BranchId = receipt.TargetBranchId,
                    SourceWarehouseId = null,
                    TargetWarehouseId = receipt.TargetWarehouseId == Guid.Empty ? null : receipt.TargetWarehouseId,
                    ProductId = item.ProductId,
                    Date = receipt.ReceptionDate,
                    Quantity = item.QuantityReceived,
                    UnitCost = line.UnitPrice,
                    MovementType = StockMovementType.PurchaseReception,
                    Reference = receipt.RemitoNumber,
                    Description = $"Ingreso OC-{po.OrderNumber}",
                    RelatedGoodsReceiptId = receipt.Id,
                    ProjectId = po.ProjectId
                };
                _context.StockMovements.Add(movement);

                // B. ACTUALIZACIÓN FINANCIERA (PPP)
                // Fórmula: ((StockActual * CostoActual) + (Entra * CostoEntra)) / (StockActual + Entra)
                decimal newQuantity = product.Stock + item.QuantityReceived;
                product.CostPrice = product.Stock > 0
                    ? (product.Stock * product.CostPrice + item.QuantityReceived * line.UnitPrice) / newQuantity
                    : line.UnitPrice;
                product.Stock = newQuantity; // Actualizamos caché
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
                    var product = await _context.Products.FindAsync(item.ProductId);
                    if (product == null) throw new Exception($"Producto {item.ProductId} no existe");

                    // 1. Validar Stock
                    if (product.Stock < item.Quantity)
                        throw new Exception($"Stock insuficiente para {product.Name}. Disponible: {product.Stock}");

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

                    // 5. Actualizar Stock Caché
                    product.Stock -= item.Quantity;
                    _context.Products.Update(product);

                    // 6. Actualizar Costo Real de la Fase (Dashboard)
                    var phase = await _context.ProjectPhases.FindAsync(withdrawal.ProjectPhaseId);
                    if (phase != null)
                    {
                        phase.ActualMaterialCost += item.TotalCost;
                        _context.ProjectPhases.Update(phase);
                    }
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
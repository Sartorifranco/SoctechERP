using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;

namespace SoctechERP.API.Services
{
    // Every change to Product.Stock must go through here so the per-warehouse balance
    // (ProductStocks) moves with it. Callers must run inside a database transaction:
    // the updates are executed immediately and are only atomic together with that transaction.
    // Writes are conditional single-statement updates so concurrent requests cannot both
    // pass the availability check; rows are always locked ProductStocks first, then Products.
    public class StockLedger
    {
        private readonly AppDbContext _context;

        public StockLedger(AppDbContext context)
        {
            _context = context;
        }

        // Explicit warehouse when given; otherwise an active main warehouse (stable order).
        public async Task<Warehouse?> ResolveWarehouseAsync(Guid? warehouseId)
        {
            if (warehouseId.HasValue)
                return await _context.Warehouses.AsNoTracking()
                    .FirstOrDefaultAsync(w => w.Id == warehouseId.Value && w.IsActive);

            return await _context.Warehouses.AsNoTracking()
                .Where(w => w.IsMain && w.IsActive)
                .OrderBy(w => w.Id)
                .FirstOrDefaultAsync();
        }

        // Adds to the warehouse and the product total. When weightedUnitCost is given,
        // CostPrice is recalculated as a weighted average against the pre-receipt total.
        public async Task AddAsync(Guid productId, Guid warehouseId, decimal quantity, decimal? weightedUnitCost = null)
        {
            EnsurePositive(quantity);
            await EnsureProductExistsAsync(productId);

            await _context.Database.ExecuteSqlInterpolatedAsync($@"
                INSERT INTO ""ProductStocks"" (""Id"", ""ProductId"", ""WarehouseId"", ""Quantity"")
                VALUES ({Guid.NewGuid()}, {productId}, {warehouseId}, {quantity})
                ON CONFLICT (""ProductId"", ""WarehouseId"")
                DO UPDATE SET ""Quantity"" = ""ProductStocks"".""Quantity"" + EXCLUDED.""Quantity""");

            int rows;
            if (weightedUnitCost.HasValue)
            {
                var incomingCost = weightedUnitCost.Value;
                rows = await _context.Products
                    .Where(p => p.Id == productId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.CostPrice, p => p.Stock + quantity > 0
                            ? (p.Stock * p.CostPrice + quantity * incomingCost) / (p.Stock + quantity)
                            : p.CostPrice)
                        .SetProperty(p => p.Stock, p => p.Stock + quantity));
            }
            else
            {
                rows = await _context.Products
                    .Where(p => p.Id == productId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, p => p.Stock + quantity));
            }

            if (rows == 0) throw new InvalidOperationException($"Producto {productId} no existe");
        }

        // Removes from the warehouse and the product total, refusing if either is short.
        public async Task RemoveAsync(Guid productId, Guid warehouseId, decimal quantity, string? productName = null)
        {
            EnsurePositive(quantity);
            await RemoveFromWarehouseAsync(productId, warehouseId, quantity, productName);

            var rows = await _context.Products
                .Where(p => p.Id == productId && p.Stock >= quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, p => p.Stock - quantity));

            if (rows == 0)
            {
                var available = await _context.Products.AsNoTracking()
                    .Where(p => p.Id == productId)
                    .Select(p => (decimal?)p.Stock)
                    .FirstOrDefaultAsync();
                if (available == null) throw new InvalidOperationException($"Producto {productId} no existe");
                throw new InvalidOperationException($"Stock insuficiente para {productName ?? productId.ToString()}. Disponible: {available}");
            }
        }

        // Moves between warehouses; the product total does not change.
        public async Task TransferAsync(Guid productId, Guid sourceWarehouseId, Guid targetWarehouseId, decimal quantity)
        {
            EnsurePositive(quantity);
            if (sourceWarehouseId == targetWarehouseId)
                throw new InvalidOperationException("El depósito de origen y destino deben ser distintos.");

            await RemoveFromWarehouseAsync(productId, sourceWarehouseId, quantity, null);

            await _context.Database.ExecuteSqlInterpolatedAsync($@"
                INSERT INTO ""ProductStocks"" (""Id"", ""ProductId"", ""WarehouseId"", ""Quantity"")
                VALUES ({Guid.NewGuid()}, {productId}, {targetWarehouseId}, {quantity})
                ON CONFLICT (""ProductId"", ""WarehouseId"")
                DO UPDATE SET ""Quantity"" = ""ProductStocks"".""Quantity"" + EXCLUDED.""Quantity""");
        }

        private async Task RemoveFromWarehouseAsync(Guid productId, Guid warehouseId, decimal quantity, string? productName)
        {
            var rows = await _context.ProductStocks
                .Where(s => s.ProductId == productId && s.WarehouseId == warehouseId && s.Quantity >= quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Quantity, x => x.Quantity - quantity));

            if (rows == 0)
            {
                var available = await _context.ProductStocks.AsNoTracking()
                    .Where(s => s.ProductId == productId && s.WarehouseId == warehouseId)
                    .Select(s => (decimal?)s.Quantity)
                    .FirstOrDefaultAsync() ?? 0m;
                throw new InvalidOperationException(
                    $"Stock insuficiente en el depósito para {productName ?? productId.ToString()}. Disponible: {available}");
            }
        }

        private async Task EnsureProductExistsAsync(Guid productId)
        {
            if (!await _context.Products.AnyAsync(p => p.Id == productId))
                throw new InvalidOperationException($"Producto {productId} no existe");
        }

        private static void EnsurePositive(decimal quantity)
        {
            if (quantity <= 0) throw new InvalidOperationException("La cantidad debe ser mayor a cero.");
        }
    }
}

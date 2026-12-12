using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;

namespace SoctechERP.API.Services
{
    /// <summary>
    /// Single source of truth for on-hand quantities. Per-warehouse rows in ProductStocks are
    /// the balance; Product.Stock is kept equal to their sum. A product with no warehouse rows
    /// yet is tracked only by Product.Stock until its first warehouse receipt.
    /// Every caller must run inside a database transaction: the product row stays locked
    /// until that transaction ends, so concurrent issues of the same product are serialized.
    /// </summary>
    public class StockLedger
    {
        private readonly AppDbContext _context;
        private readonly HashSet<Guid> _locked = new();

        public StockLedger(AppDbContext context)
        {
            _context = context;
        }

        public async Task LockProductsAsync(IEnumerable<Guid> productIds)
        {
            if (_context.Database.CurrentTransaction == null)
                throw new InvalidOperationException("Los movimientos de stock requieren una transacción.");

            foreach (var id in productIds.Distinct().OrderBy(i => i))
            {
                if (_locked.Contains(id)) continue;

                var affected = await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE \"Products\" SET \"Stock\" = \"Stock\" WHERE \"Id\" = {id}");
                if (affected == 0) throw new InvalidOperationException($"Producto no encontrado ID: {id}");

                _locked.Add(id);
            }
        }

        public async Task<Product> LoadLockedProductAsync(Guid productId)
        {
            await LockProductsAsync(new[] { productId });

            var product = await _context.Products.FindAsync(productId)
                          ?? throw new InvalidOperationException($"Producto no encontrado ID: {productId}");
            if (_context.Entry(product).State == EntityState.Unchanged)
                await _context.Entry(product).ReloadAsync();
            return product;
        }

        public async Task<Product> ReceiveAsync(Guid productId, Guid warehouseId, decimal quantity)
        {
            RequirePositive(quantity);
            var product = await LoadLockedProductAsync(productId);
            var rows = await RowsAsync(productId);

            var row = GetOrCreateRow(rows, productId, warehouseId);
            row.Quantity += quantity;

            product.Stock = rows.Sum(r => r.Quantity);
            return product;
        }

        public async Task<Product> TransferAsync(Guid productId, Guid sourceWarehouseId, Guid targetWarehouseId, decimal quantity)
        {
            RequirePositive(quantity);
            if (sourceWarehouseId == targetWarehouseId)
                throw new InvalidOperationException("El depósito de origen y destino deben ser distintos.");

            var product = await LoadLockedProductAsync(productId);
            var rows = await RowsAsync(productId);

            var source = rows.FirstOrDefault(r => r.WarehouseId == sourceWarehouseId);
            if (source == null || source.Quantity < quantity)
                throw new InvalidOperationException($"Stock insuficiente. Disponible: {source?.Quantity ?? 0}");

            source.Quantity -= quantity;
            GetOrCreateRow(rows, productId, targetWarehouseId).Quantity += quantity;

            product.Stock = rows.Sum(r => r.Quantity);
            return product;
        }

        /// <summary>
        /// Takes stock out for good. With a warehouse, only that warehouse's balance can cover it;
        /// without one, it is drawn from the product's warehouse balances.
        /// </summary>
        public async Task<Product> IssueAsync(Guid productId, Guid? warehouseId, decimal quantity)
        {
            RequirePositive(quantity);
            var product = await LoadLockedProductAsync(productId);
            var rows = await RowsAsync(productId);

            if (rows.Count == 0)
            {
                if (product.Stock < quantity)
                    throw new InvalidOperationException($"Stock insuficiente para '{product.Name}'. Disponible: {product.Stock}");
                product.Stock -= quantity;
                return product;
            }

            if (warehouseId.HasValue)
            {
                var row = rows.FirstOrDefault(r => r.WarehouseId == warehouseId.Value);
                if (row == null || row.Quantity < quantity)
                    throw new InvalidOperationException($"Stock insuficiente para '{product.Name}'. Disponible: {row?.Quantity ?? 0}");
                row.Quantity -= quantity;
            }
            else
            {
                var available = rows.Where(r => r.Quantity > 0).Sum(r => r.Quantity);
                if (available < quantity)
                    throw new InvalidOperationException($"Stock insuficiente para '{product.Name}'. Disponible: {available}");

                var remaining = quantity;
                foreach (var row in rows.Where(r => r.Quantity > 0).OrderByDescending(r => r.Quantity))
                {
                    var take = Math.Min(row.Quantity, remaining);
                    row.Quantity -= take;
                    remaining -= take;
                    if (remaining == 0) break;
                }
            }

            product.Stock = rows.Sum(r => r.Quantity);
            return product;
        }

        private async Task<List<ProductStock>> RowsAsync(Guid productId)
        {
            var rows = await _context.ProductStocks
                .Where(ps => ps.ProductId == productId)
                .ToListAsync();

            foreach (var row in rows.Where(r => _context.Entry(r).State == EntityState.Unchanged))
                await _context.Entry(row).ReloadAsync();

            rows.AddRange(_context.ProductStocks.Local
                .Where(ps => ps.ProductId == productId && _context.Entry(ps).State == EntityState.Added && !rows.Contains(ps)));
            return rows;
        }

        private ProductStock GetOrCreateRow(List<ProductStock> rows, Guid productId, Guid warehouseId)
        {
            var row = rows.FirstOrDefault(r => r.WarehouseId == warehouseId);
            if (row != null) return row;

            row = new ProductStock { ProductId = productId, WarehouseId = warehouseId, Quantity = 0 };
            _context.ProductStocks.Add(row);
            rows.Add(row);
            return row;
        }

        private static void RequirePositive(decimal quantity)
        {
            if (quantity <= 0) throw new InvalidOperationException("La cantidad debe ser mayor a cero.");
        }
    }
}

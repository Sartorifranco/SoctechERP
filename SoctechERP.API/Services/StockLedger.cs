using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Data;
using SoctechERP.API.Models;

namespace SoctechERP.API.Services
{
    // Stock balances must only change through these helpers so that concurrent issues and
    // receipts cannot overwrite each other. Issues lock the balance row (FOR UPDATE) for the
    // rest of the caller's transaction and decrement it with a conditional UPDATE, so a second
    // issue waits for the first to commit and is then checked against the committed quantity.
    public static class StockLedger
    {
        public static async Task<Product> IssueProductStockAsync(this AppDbContext context, Guid productId, decimal quantity)
        {
            RequireTransaction(context);
            RequirePositive(quantity);

            var product = (await context.Products
                .FromSqlInterpolated($@"SELECT * FROM ""Products"" WHERE ""Id"" = {productId} FOR UPDATE")
                .AsNoTracking()
                .ToListAsync())
                .SingleOrDefault();

            if (product == null) throw new Exception($"Producto no encontrado ID: {productId}");
            if (product.Stock < quantity)
                throw new Exception($"Stock insuficiente para '{product.Name}'. Disponible: {product.Stock}");

            var updated = await context.Products
                .Where(p => p.Id == productId && p.Stock >= quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Stock, p => p.Stock - quantity));

            if (updated != 1)
                throw new Exception($"Stock insuficiente para '{product.Name}'. Disponible: {product.Stock}");

            product.Stock -= quantity;
            return product;
        }

        public static async Task IssueWarehouseStockAsync(this AppDbContext context, Guid productId, Guid warehouseId, decimal quantity)
        {
            RequireTransaction(context);
            RequirePositive(quantity);

            var stock = (await context.ProductStocks
                .FromSqlInterpolated($@"SELECT * FROM ""ProductStocks"" WHERE ""ProductId"" = {productId} AND ""WarehouseId"" = {warehouseId} FOR UPDATE")
                .AsNoTracking()
                .ToListAsync())
                .SingleOrDefault();

            if (stock == null || stock.Quantity < quantity)
                throw new Exception($"Stock insuficiente. Disponible: {stock?.Quantity ?? 0}");

            var updated = await context.ProductStocks
                .Where(ps => ps.ProductId == productId && ps.WarehouseId == warehouseId && ps.Quantity >= quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(ps => ps.Quantity, ps => ps.Quantity - quantity));

            if (updated != 1)
                throw new Exception($"Stock insuficiente. Disponible: {stock.Quantity}");
        }

        public static async Task ReceiveWarehouseStockAsync(this AppDbContext context, Guid productId, Guid warehouseId, decimal quantity)
        {
            RequirePositive(quantity);

            await context.Database.ExecuteSqlInterpolatedAsync($@"
                INSERT INTO ""ProductStocks"" (""Id"", ""ProductId"", ""WarehouseId"", ""Quantity"")
                VALUES ({Guid.NewGuid()}, {productId}, {warehouseId}, {quantity})
                ON CONFLICT (""ProductId"", ""WarehouseId"")
                DO UPDATE SET ""Quantity"" = ""ProductStocks"".""Quantity"" + EXCLUDED.""Quantity""");
        }

        private static void RequireTransaction(AppDbContext context)
        {
            if (context.Database.CurrentTransaction == null)
                throw new InvalidOperationException("Stock issues must run inside a database transaction.");
        }

        private static void RequirePositive(decimal quantity)
        {
            if (quantity <= 0)
                throw new Exception("La cantidad debe ser mayor a cero.");
        }
    }
}

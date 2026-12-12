using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;

namespace SoctechERP.API.Tests;

/// <summary>
/// One on-hand quantity must not be stored as two project consumptions.
/// PurchaseOrdersController.ReceiveOrder is not covered: the order has no warehouse,
/// so that method never credits the warehouse ledger these tests debit.
/// A concurrent double dispatch was not asserted. SQLite commits the first issue
/// before the second balance read returns, so the second check already sees zero.
/// </summary>
public class SplitStockLedgerTests
{
    private const decimal Quantity = 100m;
    private const decimal UnitCost = 25m;
    private const decimal OneIssueCost = Quantity * UnitCost;

    [Fact]
    public async Task WarehouseConsumption_ThenDispatch_DoesNotIssueTheSameQuantityTwice()
    {
        using var fx = new LedgerFixture();
        var world = await fx.SeedOnHandInWarehouseAsync();
        using (var db = fx.Open())
        {
            var movements = new StockMovementsController(db);
            var receipt = (await movements.PostStockMovement(Receipt(world, Quantity))).Result;
            Assert.IsType<OkObjectResult>(receipt);
        }

        await using (var db = fx.Open())
        {
            Assert.Equal(Quantity, await WarehouseQuantityAsync(db, world));
            Assert.Equal(Quantity, (await db.Products.SingleAsync()).Stock);
        }

        using (var db = fx.Open())
        {
            var movements = new StockMovementsController(db);
            var consumed = (await movements.PostStockMovement(Consumption(world, Quantity))).Result;
            Assert.IsType<OkObjectResult>(consumed);
        }

        IActionResult dispatched;
        using (var db = fx.Open())
        {
            dispatched = (await new DispatchController(db).PostDispatch(DispatchOf(world, Quantity))).Result!;
        }

        await fx.AssertSingleIssueAsync(world.ProjectId);
        Assert.IsType<BadRequestObjectResult>(dispatched);
    }

    [Fact]
    public async Task WarehouseConsumption_ThenWithdrawal_DoesNotIssueTheSameQuantityTwice()
    {
        using var fx = new LedgerFixture();
        var world = await fx.SeedOnHandInWarehouseAsync();
        using (var db = fx.Open())
        {
            Assert.IsType<OkObjectResult>((await new StockMovementsController(db).PostStockMovement(Receipt(world, Quantity))).Result);
            Assert.IsType<OkObjectResult>((await new StockMovementsController(db).PostStockMovement(Consumption(world, Quantity))).Result);
        }

        IActionResult withdrawn;
        using (var db = fx.Open())
        {
            withdrawn = await new InventoryController(new LogisticsService(db), db).CreateWithdrawal(WithdrawalOf(world, Quantity));
        }

        await fx.AssertSingleIssueAsync(world.ProjectId);
        Assert.IsType<BadRequestObjectResult>(withdrawn);
        await using var check = fx.Open();
        Assert.Equal(0m, (await check.ProjectPhases.SingleAsync()).ActualMaterialCost);
    }

    [Fact]
    public async Task Dispatch_ThenWarehouseConsumption_DoesNotIssueTheSameQuantityTwice()
    {
        using var fx = new LedgerFixture();
        var world = await fx.SeedOnHandInWarehouseAsync();
        using (var db = fx.Open())
        {
            Assert.IsType<OkObjectResult>((await new StockMovementsController(db).PostStockMovement(Receipt(world, Quantity))).Result);
            Assert.IsType<OkObjectResult>((await new DispatchController(db).PostDispatch(DispatchOf(world, Quantity))).Result);
        }

        IActionResult consumed;
        using (var db = fx.Open())
        {
            consumed = (await new StockMovementsController(db).PostStockMovement(Consumption(world, Quantity))).Result!;
        }

        await fx.AssertSingleIssueAsync(world.ProjectId);
        Assert.IsType<BadRequestObjectResult>(consumed);
    }

    [Fact]
    public async Task Withdrawal_ThenWarehouseConsumption_DoesNotIssueTheSameQuantityTwice()
    {
        using var fx = new LedgerFixture();
        var world = await fx.SeedOnHandInWarehouseAsync();
        using (var db = fx.Open())
        {
            Assert.IsType<OkObjectResult>((await new StockMovementsController(db).PostStockMovement(Receipt(world, Quantity))).Result);
            Assert.IsType<OkObjectResult>(await new InventoryController(new LogisticsService(db), db).CreateWithdrawal(WithdrawalOf(world, Quantity)));
        }

        IActionResult consumed;
        using (var db = fx.Open())
        {
            consumed = (await new StockMovementsController(db).PostStockMovement(Consumption(world, Quantity))).Result!;
        }

        await fx.AssertSingleIssueAsync(world.ProjectId);
        Assert.IsType<BadRequestObjectResult>(consumed);
        await using var check = fx.Open();
        Assert.Equal(OneIssueCost, (await check.ProjectPhases.SingleAsync()).ActualMaterialCost);
    }

    [Fact]
    public async Task Transfer_ThenConsumptionAndDispatch_DoesNotIssueTheSameQuantityTwice()
    {
        using var fx = new LedgerFixture();
        var world = await fx.SeedOnHandInWarehouseAsync();
        var destination = Guid.NewGuid();
        await using (var db = fx.Open())
        {
            db.Warehouses.Add(new Warehouse
            {
                Id = destination,
                Name = "Obra",
                Location = "Sitio",
                BranchId = world.BranchId,
                IsActive = true
            });
            await db.SaveChangesAsync();
        }

        using (var db = fx.Open())
        {
            var movements = new StockMovementsController(db);
            Assert.IsType<OkObjectResult>((await movements.PostStockMovement(Receipt(world, Quantity))).Result);
            Assert.IsType<OkObjectResult>((await movements.PostStockMovement(new StockMovementDto
            {
                ProductId = world.ProductId,
                BranchId = world.BranchId,
                SourceWarehouseId = world.WarehouseId,
                TargetWarehouseId = destination,
                MovementType = "StockTransfer",
                Quantity = Quantity,
                UnitCost = UnitCost,
                Date = DateTime.UtcNow,
                Description = "Move to site",
                Reference = "TR-1"
            })).Result);
            var fromDestination = Consumption(world, Quantity);
            fromDestination.SourceWarehouseId = destination;
            Assert.IsType<OkObjectResult>((await movements.PostStockMovement(fromDestination)).Result);
        }

        IActionResult dispatched;
        using (var db = fx.Open())
        {
            dispatched = (await new DispatchController(db).PostDispatch(DispatchOf(world, Quantity))).Result!;
        }

        await fx.AssertSingleIssueAsync(world.ProjectId);
        Assert.IsType<BadRequestObjectResult>(dispatched);
    }

    [Fact]
    public async Task ConfirmedGoodsReceipt_CannotBeIssuedFromBothLedgers()
    {
        using var fx = new LedgerFixture();
        var world = await fx.SeedOnHandInWarehouseAsync(productStock: 0m);
        var receiptId = Guid.NewGuid();
        await using (var db = fx.Open())
        {
            db.GoodsReceipts.Add(new GoodsReceipt
            {
                Id = receiptId,
                RemitoNumber = "R-100",
                PurchaseOrderId = Guid.NewGuid(),
                TargetWarehouseId = world.WarehouseId,
                TargetBranchId = world.BranchId,
                Status = ReceiptStatus.Draft,
                ReceptionDate = DateTime.UtcNow,
                Items = new List<GoodsReceiptItem>
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        GoodsReceiptId = receiptId,
                        ProductId = world.ProductId,
                        ProductName = "Cement",
                        QuantityReceived = Quantity
                    }
                }
            });
            await db.SaveChangesAsync();
        }

        using (var db = fx.Open())
        {
            await new LogisticsService(db).ConfirmReceiptAsync(receiptId);
        }

        decimal warehouseAfterReceipt;
        await using (var db = fx.Open())
        {
            warehouseAfterReceipt = await WarehouseQuantityAsync(db, world);
            Assert.Equal(Quantity, (await db.Products.SingleAsync()).Stock);
        }

        IActionResult consumed;
        using (var db = fx.Open())
        {
            consumed = (await new StockMovementsController(db).PostStockMovement(Consumption(world, Quantity))).Result!;
        }

        IActionResult dispatched;
        using (var db = fx.Open())
        {
            dispatched = (await new DispatchController(db).PostDispatch(DispatchOf(world, Quantity))).Result!;
        }

        Assert.Equal(Quantity, warehouseAfterReceipt);
        Assert.True(Accepted(consumed) + Accepted(dispatched) <= 1);
        await fx.AssertSingleIssueAsync(world.ProjectId);
    }

    private sealed class LedgerFixture : IDisposable
    {
        private readonly string _databasePath;

        public LedgerFixture()
        {
            _databasePath = Path.Combine(Path.GetTempPath(), $"soctech-ledger-{Guid.NewGuid():N}.db");
            using var db = Open();
            db.Database.EnsureCreated();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        }

        public AppDbContext Open()
        {
            var builder = new DbContextOptionsBuilder<AppDbContext>();
            builder.UseSqlite($"Data Source={_databasePath};Pooling=False");
            return new AppDbContext(builder.Options);
        }

        public async Task<World> SeedOnHandInWarehouseAsync(decimal productStock = Quantity)
        {
            var world = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await using var db = Open();
            db.Branches.Add(new Branch { Id = world.BranchId, Name = "Casa Central", Location = "Cordoba", IsActive = true });
            db.Warehouses.Add(new Warehouse
            {
                Id = world.WarehouseId,
                Name = "Deposito",
                Location = "Nave",
                BranchId = world.BranchId,
                IsActive = true
            });
            db.Products.Add(new Product
            {
                Id = world.ProductId,
                Name = "Cement",
                Sku = "CEM-" + world.ProductId.ToString("N")[..8],
                Stock = productStock,
                CostPrice = UnitCost,
                UnitPrice = 40m,
                IsActive = true,
                RequiresConsumptionControl = true
            });
            db.Projects.Add(new Project { Id = world.ProjectId, Name = "Obra Norte", IsActive = true, CreatedAt = DateTime.UtcNow });
            db.ProjectPhases.Add(new ProjectPhase
            {
                Id = world.PhaseId,
                ProjectId = world.ProjectId,
                Name = "Estructura",
                ActualMaterialCost = 0m
            });
            await db.SaveChangesAsync();
            return world;
        }

        public async Task AssertSingleIssueAsync(Guid projectId)
        {
            await using var db = Open();
            var consumptions = await db.StockMovements
                .Where(m => m.ProjectId == projectId && m.MovementType == StockMovementType.ProjectConsumption)
                .ToListAsync();
            var counted = consumptions.Sum(m => Math.Abs(m.Quantity) * m.UnitCost);
            Assert.Equal(OneIssueCost, counted);
            Assert.Equal(Quantity, consumptions.Sum(m => Math.Abs(m.Quantity)));

            var report = await new ReportsController(db).GetProjectCosts(projectId);
            var reportBody = Assert.IsType<OkObjectResult>(report);
            Assert.Equal(OneIssueCost, ReadDecimal(reportBody.Value, "TotalSpent"));
        }

        public void Dispose()
        {
            try { File.Delete(_databasePath); } catch { /* temp file */ }
            try { File.Delete(_databasePath + "-journal"); } catch { /* temp file */ }
            try { File.Delete(_databasePath + "-wal"); } catch { /* temp file */ }
            try { File.Delete(_databasePath + "-shm"); } catch { /* temp file */ }
        }
    }

    private static async Task<decimal> WarehouseQuantityAsync(AppDbContext db, World world)
    {
        var row = await db.ProductStocks.SingleOrDefaultAsync(s => s.ProductId == world.ProductId && s.WarehouseId == world.WarehouseId);
        return row?.Quantity ?? 0m;
    }

    private static int Accepted(IActionResult result) => result is OkObjectResult ? 1 : 0;

    private static decimal ReadDecimal(object? value, string name)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return doc.RootElement.GetProperty(name).GetDecimal();
    }

    private static StockMovementDto Receipt(World world, decimal quantity) => new()
    {
        ProductId = world.ProductId,
        BranchId = world.BranchId,
        TargetWarehouseId = world.WarehouseId,
        MovementType = "PurchaseReception",
        Quantity = quantity,
        UnitCost = UnitCost,
        Date = DateTime.UtcNow,
        Description = "Receipt",
        Reference = "OC-1"
    };

    private static StockMovementDto Consumption(World world, decimal quantity) => new()
    {
        ProductId = world.ProductId,
        BranchId = world.BranchId,
        SourceWarehouseId = world.WarehouseId,
        ProjectId = world.ProjectId,
        ProjectPhaseId = world.PhaseId,
        MovementType = "ProjectConsumption",
        Quantity = quantity,
        UnitCost = UnitCost,
        Date = DateTime.UtcNow,
        Description = "Consumption",
        Reference = "VALE-1"
    };

    private static Dispatch DispatchOf(World world, decimal quantity) => new()
    {
        ProjectId = world.ProjectId,
        Note = "Salida",
        Items = new List<DispatchItem>
        {
            new()
            {
                ProductId = world.ProductId,
                Quantity = (double)quantity,
                ProjectPhaseId = world.PhaseId,
                ProjectPhaseName = "Estructura"
            }
        }
    };

    private static StockWithdrawal WithdrawalOf(World world, decimal quantity) => new()
    {
        ProjectId = world.ProjectId,
        ProjectPhaseId = world.PhaseId,
        WarehouseId = world.WarehouseId,
        RequestedByUserId = Guid.NewGuid(),
        ApprovedByUserId = Guid.NewGuid(),
        WithdrawalNumber = "VALE-100",
        Description = "Consumo",
        WithdrawalDate = DateTime.UtcNow,
        Items = new List<StockWithdrawalItem>
        {
            new() { ProductId = world.ProductId, Quantity = quantity, ProductName = "Cement" }
        }
    };

    private sealed record World(Guid ProductId, Guid BranchId, Guid WarehouseId, Guid ProjectId, Guid PhaseId);
}

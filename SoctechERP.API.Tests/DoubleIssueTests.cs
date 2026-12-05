using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Services;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for the non-atomic issue paths. Each test overlaps the sufficiency read
/// of two issues that each fit in the opening balance, then requires that only
/// one issue is stored and that the stored balance matches the movement ledger.
/// Re-reading the balance between the check and the write still fails these tests.
/// </summary>
public class DoubleIssueTests
{
    private const decimal Opening = 10m;
    private const decimal Request = 6m;

    [Fact]
    public async Task Concurrent_dispatches_store_one_issue_and_match_the_movement_ledger()
    {
        await using var database = await RaceDatabase.CreateAsync();
        var productId = Guid.NewGuid();
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();

        await using (var seed = database.Open())
        {
            seed.Projects.AddRange(
                new Project { Id = jobA, Name = "Job A", Address = "A" },
                new Project { Id = jobB, Name = "Job B", Address = "B" });
            seed.Products.Add(new Product
            {
                Id = productId,
                Name = "Cement",
                Sku = "CEM-" + productId.ToString("N")[..8],
                Stock = Opening,
                CostPrice = 5m,
                RequiresConsumptionControl = true
            });
            await seed.SaveChangesAsync();
        }

        var (left, right, barrier) = database.OpenRacers("Products");
        await using (left)
        await using (right)
        {
            var first = new DispatchController(left);
            var second = new DispatchController(right);
            await Task.WhenAll(
                first.PostDispatch(DispatchFor(jobA, productId)),
                second.PostDispatch(DispatchFor(jobB, productId)));
        }

        await using var verify = database.Open();
        var dispatches = await verify.Dispatches.Include(d => d.Items).ToListAsync();
        var movements = await verify.StockMovements.Where(m => m.ProductId == productId).ToListAsync();
        var stock = await verify.Products.Where(p => p.Id == productId).Select(p => p.Stock).SingleAsync();
        var issued = dispatches.SelectMany(d => d.Items).Sum(i => (decimal)i.Quantity);

        AssertSingleIssue(
            barrier,
            documents: dispatches.Count,
            issued,
            onHand: stock,
            movementSum: movements.Sum(m => m.Quantity),
            ledgerStartsAt: Opening);

        await using var followUpContext = database.Open();
        var followUp = await new DispatchController(followUpContext).PostDispatch(DispatchFor(jobA, productId));
        Assert.IsType<BadRequestObjectResult>(followUp);

        await using var after = database.Open();
        var documentsAfterRefusal = await after.Dispatches.CountAsync();
        var stockAfterRefusal = await after.Products.Where(p => p.Id == productId).Select(p => p.Stock).SingleAsync();
        Assert.Equal(1, documentsAfterRefusal);
        Assert.Equal(Opening - Request, stockAfterRefusal);
    }

    [Fact]
    public async Task Concurrent_vouchers_store_one_issue_and_charge_one_job()
    {
        await using var database = await RaceDatabase.CreateAsync();
        var productId = Guid.NewGuid();
        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        var phaseA = Guid.NewGuid();
        var phaseB = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var approver = Guid.NewGuid();
        const decimal unitCost = 5m;

        await using (var seed = database.Open())
        {
            var branch = new Branch { Id = Guid.NewGuid(), Name = "Yard", Location = "Yard", IsActive = true };
            seed.Branches.Add(branch);
            seed.Warehouses.Add(new Warehouse
            {
                Id = warehouseId,
                Name = "Cage",
                Location = "Cage",
                BranchId = branch.Id,
                IsActive = true
            });
            seed.Projects.AddRange(
                new Project { Id = jobA, Name = "Job A", Address = "A" },
                new Project { Id = jobB, Name = "Job B", Address = "B" });
            seed.ProjectPhases.AddRange(
                new ProjectPhase { Id = phaseA, ProjectId = jobA, Name = "Slab A" },
                new ProjectPhase { Id = phaseB, ProjectId = jobB, Name = "Slab B" });
            seed.Products.Add(new Product
            {
                Id = productId,
                Name = "Rebar",
                Sku = "REB-" + productId.ToString("N")[..8],
                Stock = Opening,
                CostPrice = unitCost,
                RequiresConsumptionControl = true
            });
            await seed.SaveChangesAsync();
        }

        var (left, right, barrier) = database.OpenRacers("Products");
        await using (left)
        await using (right)
        {
            var first = new InventoryController(new LogisticsService(left), left);
            var second = new InventoryController(new LogisticsService(right), right);
            await Task.WhenAll(
                first.CreateWithdrawal(Voucher(jobA, phaseA, warehouseId, productId, approver, "VALE-A")),
                second.CreateWithdrawal(Voucher(jobB, phaseB, warehouseId, productId, approver, "VALE-B")));
        }

        await using var verify = database.Open();
        var vouchers = await verify.StockWithdrawals.Include(v => v.Items).ToListAsync();
        var movements = await verify.StockMovements.Where(m => m.ProductId == productId).ToListAsync();
        var stock = await verify.Products.Where(p => p.Id == productId).Select(p => p.Stock).SingleAsync();
        var charged = await verify.ProjectPhases.SumAsync(p => p.ActualMaterialCost);
        var issued = vouchers.SelectMany(v => v.Items).Sum(i => i.Quantity);

        AssertSingleIssue(
            barrier,
            documents: vouchers.Count,
            issued,
            onHand: stock,
            movementSum: movements.Sum(m => m.Quantity),
            ledgerStartsAt: Opening);

        Assert.Equal(unitCost * Request, charged);
        Assert.Single(movements.Select(m => m.ProjectId).Distinct());

        await using var followUpContext = database.Open();
        var followUp = await new InventoryController(new LogisticsService(followUpContext), followUpContext)
            .CreateWithdrawal(Voucher(jobA, phaseA, warehouseId, productId, approver, "VALE-C"));
        Assert.IsType<BadRequestObjectResult>(followUp);

        await using var after = database.Open();
        Assert.Equal(1, await after.StockWithdrawals.CountAsync());
        Assert.Equal(Opening - Request, await after.Products.Where(p => p.Id == productId).Select(p => p.Stock).SingleAsync());
        Assert.Equal(unitCost * Request, await after.ProjectPhases.SumAsync(p => p.ActualMaterialCost));
    }

    [Fact]
    public async Task Concurrent_consumption_movements_store_one_issue_and_match_warehouse_quantity()
    {
        await using var database = await RaceDatabase.CreateAsync();
        var (productId, warehouseId, branchId) = await SeedWarehouseStock(database, Opening);

        var (left, right, barrier) = database.OpenRacers("ProductStocks");
        await using (left)
        await using (right)
        {
            var first = new StockMovementsController(left);
            var second = new StockMovementsController(right);
            await Task.WhenAll(
                first.PostStockMovement(Consumption(productId, branchId, warehouseId, "JOB-A")),
                second.PostStockMovement(Consumption(productId, branchId, warehouseId, "JOB-B")));
        }

        await using var verify = database.Open();
        var movements = await verify.StockMovements.Where(m => m.ProductId == productId).ToListAsync();
        var onHand = await verify.ProductStocks
            .Where(s => s.ProductId == productId && s.WarehouseId == warehouseId)
            .Select(s => s.Quantity)
            .SingleAsync();

        AssertWarehouseIssue(barrier, movements.Count, movements.Sum(m => m.Quantity), onHand);

        await using var followUpContext = database.Open();
        var followUp = await new StockMovementsController(followUpContext)
            .PostStockMovement(Consumption(productId, branchId, warehouseId, "JOB-C"));
        Assert.IsType<BadRequestObjectResult>(followUp);

        await using var after = database.Open();
        Assert.Equal(1, await after.StockMovements.CountAsync(m => m.ProductId == productId));
        Assert.Equal(Opening - Request, await after.ProductStocks
            .Where(s => s.ProductId == productId && s.WarehouseId == warehouseId)
            .Select(s => s.Quantity)
            .SingleAsync());
    }

    [Fact]
    public async Task Concurrent_transfers_remove_source_stock_only_once()
    {
        await using var database = await RaceDatabase.CreateAsync();
        var productId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        var destinationId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        await using (var seed = database.Open())
        {
            seed.Branches.Add(new Branch { Id = branchId, Name = "Yard", Location = "Yard", IsActive = true });
            seed.Warehouses.AddRange(
                new Warehouse { Id = sourceId, Name = "Source", Location = "S", BranchId = branchId, IsActive = true },
                new Warehouse { Id = destinationId, Name = "Destination", Location = "D", BranchId = branchId, IsActive = true });
            seed.Products.Add(new Product
            {
                Id = productId,
                Name = "Sand",
                Sku = "SND-" + productId.ToString("N")[..8],
                Stock = Opening
            });
            seed.ProductStocks.AddRange(
                new ProductStock { ProductId = productId, WarehouseId = sourceId, Quantity = Opening },
                new ProductStock { ProductId = productId, WarehouseId = destinationId, Quantity = 0m });
            await seed.SaveChangesAsync();
        }

        var (left, right, barrier) = database.OpenRacers("ProductStocks");
        await using (left)
        await using (right)
        {
            var first = new StockMovementsController(left);
            var second = new StockMovementsController(right);
            await Task.WhenAll(
                first.PostStockMovement(Transfer(productId, branchId, sourceId, destinationId, "T-1")),
                second.PostStockMovement(Transfer(productId, branchId, sourceId, destinationId, "T-2")));
        }

        await using var verify = database.Open();
        var movements = await verify.StockMovements.Where(m => m.ProductId == productId).ToListAsync();
        var source = await verify.ProductStocks.SingleAsync(s => s.ProductId == productId && s.WarehouseId == sourceId);
        var destination = await verify.ProductStocks.SingleAsync(s => s.ProductId == productId && s.WarehouseId == destinationId);

        AssertWarehouseIssue(barrier, movements.Count, movements.Sum(m => m.Quantity), source.Quantity);
        Assert.Equal(Request, destination.Quantity);

        await using var followUpContext = database.Open();
        var followUp = await new StockMovementsController(followUpContext)
            .PostStockMovement(Transfer(productId, branchId, sourceId, destinationId, "T-3"));
        Assert.IsType<BadRequestObjectResult>(followUp);

        await using var after = database.Open();
        var sourceAfter = await after.ProductStocks.SingleAsync(s => s.ProductId == productId && s.WarehouseId == sourceId);
        var destinationAfter = await after.ProductStocks.SingleAsync(s => s.ProductId == productId && s.WarehouseId == destinationId);
        Assert.Equal(1, await after.StockMovements.CountAsync(m => m.ProductId == productId));
        Assert.Equal(Opening - Request, sourceAfter.Quantity);
        Assert.Equal(Request, destinationAfter.Quantity);
    }

    private static void AssertWarehouseIssue(
        StockReadBarrier barrier,
        int documents,
        decimal issued,
        decimal onHand)
    {
        var detail =
            $"documents={documents}, issued={issued}, onHand={onHand}, barrierReads={barrier.Arrived}. {BarrierHint(barrier)}";
        Assert.True(documents == 1, "One warehouse balance was issued twice. " + detail);
        Assert.Equal(Request, issued);
        Assert.Equal(Opening - Request, onHand);
        Assert.Equal(Opening - issued, onHand);
    }

    private static void AssertSingleIssue(
        StockReadBarrier barrier,
        int documents,
        decimal issued,
        decimal onHand,
        decimal movementSum,
        decimal ledgerStartsAt)
    {
        var detail =
            $"documents={documents}, issued={issued}, onHand={onHand}, movementSum={movementSum}, barrierReads={barrier.Arrived}. {BarrierHint(barrier)}";

        Assert.True(documents == 1, "One on-hand balance was issued twice. " + detail);
        Assert.Equal(Request, issued);
        Assert.Equal(-Request, movementSum);
        Assert.Equal(ledgerStartsAt - Request, onHand);
        Assert.Equal(ledgerStartsAt + movementSum, onHand);
    }

    private static string BarrierHint(StockReadBarrier barrier)
    {
        var sample = string.Join(" | ", barrier.Commands.Take(6).Select(SqlOneLine));
        return "commands=" + sample;
    }

    private static string SqlOneLine(string sql)
    {
        var flat = sql.Replace('\n', ' ').Replace('\r', ' ');
        return flat.Length <= 180 ? flat : flat[..180];
    }

    private static Dispatch DispatchFor(Guid projectId, Guid productId)
    {
        return new Dispatch
        {
            ProjectId = projectId,
            Note = "issue",
            Items =
            [
                new DispatchItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = productId,
                    Quantity = (double)Request,
                    ProjectPhaseName = "General"
                }
            ]
        };
    }

    private static StockWithdrawal Voucher(
        Guid projectId,
        Guid phaseId,
        Guid warehouseId,
        Guid productId,
        Guid approver,
        string number)
    {
        return new StockWithdrawal
        {
            ProjectId = projectId,
            ProjectPhaseId = phaseId,
            WarehouseId = warehouseId,
            RequestedByUserId = Guid.NewGuid(),
            ApprovedByUserId = approver,
            Description = "consumption",
            WithdrawalNumber = number,
            Items =
            [
                new StockWithdrawalItem
                {
                    ProductId = productId,
                    Quantity = Request
                }
            ]
        };
    }

    private static async Task<(Guid ProductId, Guid WarehouseId, Guid BranchId)> SeedWarehouseStock(
        RaceDatabase database,
        decimal quantity)
    {
        var productId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        await using var seed = database.Open();
        seed.Branches.Add(new Branch { Id = branchId, Name = "Yard", Location = "Yard", IsActive = true });
        seed.Warehouses.Add(new Warehouse
        {
            Id = warehouseId,
            Name = "Cage",
            Location = "Cage",
            BranchId = branchId,
            IsActive = true
        });
        seed.Products.Add(new Product
        {
            Id = productId,
            Name = "Blocks",
            Sku = "BLK-" + productId.ToString("N")[..8],
            Stock = quantity
        });
        seed.ProductStocks.Add(new ProductStock
        {
            ProductId = productId,
            WarehouseId = warehouseId,
            Quantity = quantity
        });
        await seed.SaveChangesAsync();
        return (productId, warehouseId, branchId);
    }

    private static StockMovementDto Consumption(Guid productId, Guid branchId, Guid warehouseId, string reference)
    {
        return new StockMovementDto
        {
            ProductId = productId,
            BranchId = branchId,
            SourceWarehouseId = warehouseId,
            ProjectId = Guid.NewGuid(),
            MovementType = "ProjectConsumption",
            Quantity = Request,
            UnitCost = 5m,
            Date = DateTime.UtcNow,
            Description = "consumption",
            Reference = reference
        };
    }

    private static StockMovementDto Transfer(
        Guid productId,
        Guid branchId,
        Guid sourceId,
        Guid destinationId,
        string reference)
    {
        return new StockMovementDto
        {
            ProductId = productId,
            BranchId = branchId,
            SourceWarehouseId = sourceId,
            TargetWarehouseId = destinationId,
            MovementType = "StockTransfer",
            Quantity = Request,
            UnitCost = 5m,
            Date = DateTime.UtcNow,
            Description = "transfer",
            Reference = reference
        };
    }
}

using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for rejecting non-positive stock quantities. These tests exercise the
/// controller and service methods that apply a client quantity to on-hand stock
/// or to phase cost. They fail while a negative or zero quantity is accepted
/// and the warehouse or the phase cost changes, and they pass once those
/// quantities are refused with no persisted movement, withdrawal, or dispatch.
/// Assertions read a second context after the call returns, so a fix that
/// repeats the same signed comparison between the check and the update still
/// fails: the committed quantity is what matters.
/// </summary>
public sealed class NegativeStockQuantityTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _databasePath;
    private readonly DbContextOptions<AppDbContext> _options;

    private readonly Guid _branchId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private readonly Guid _sourceWarehouseId = Guid.Parse("DDDDDDDD-DDDD-DDDD-DDDD-DDDDDDDDDDDD");
    private readonly Guid _targetWarehouseId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private readonly Guid _productId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Guid _otherProductId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private readonly Guid _projectId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private readonly Guid _phaseId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private readonly Guid _providerId = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private const decimal SourceOnHand = 10m;
    private const decimal TargetOnHand = 4m;
    private const decimal ProductCache = 20m;
    private const decimal OtherProductCache = 50m;
    private const decimal PhaseMaterialCost = 100m;
    private const decimal UnitCost = 10m;

    public NegativeStockQuantityTests()
    {
        _databasePath = Path.Combine(Path.GetTempPath(), $"soctech-stock-{Guid.NewGuid():N}.db");
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_databasePath}")
            .Options;

        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();

        db.Warehouses.Add(new Warehouse
        {
            Id = _targetWarehouseId,
            Name = "Pañol de obra",
            Location = "Obra Norte",
            BranchId = _branchId,
            IsActive = true
        });
        db.Products.Add(new Product
        {
            Id = _productId,
            Name = "Cemento",
            Sku = "CEM-0001",
            CostPrice = UnitCost,
            Stock = ProductCache,
            IsActive = true,
            RequiresConsumptionControl = true
        });
        db.Products.Add(new Product
        {
            Id = _otherProductId,
            Name = "Arena",
            Sku = "ARN-0001",
            CostPrice = 3m,
            Stock = OtherProductCache,
            IsActive = true,
            RequiresConsumptionControl = false
        });
        db.Projects.Add(new Project
        {
            Id = _projectId,
            Name = "Obra Norte",
            Address = "Calle 1"
        });
        db.ProjectPhases.Add(new ProjectPhase
        {
            Id = _phaseId,
            ProjectId = _projectId,
            Name = "Estructura",
            Budget = 1000m,
            ActualMaterialCost = PhaseMaterialCost
        });
        db.ProductStocks.Add(new ProductStock
        {
            Id = Guid.Parse("66666666-6666-6666-6666-666666666666"),
            ProductId = _productId,
            WarehouseId = _sourceWarehouseId,
            Quantity = SourceOnHand
        });
        db.ProductStocks.Add(new ProductStock
        {
            Id = Guid.Parse("77777777-7777-7777-7777-777777777777"),
            ProductId = _productId,
            WarehouseId = _targetWarehouseId,
            Quantity = TargetOnHand
        });
        db.SaveChanges();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath))
            File.Delete(_databasePath);
    }

    [Fact]
    public async Task ProjectConsumption_NegativeQuantity_IsRejected_AndWarehouseStockStays()
    {
        var result = await PostMovement("""
            {
              "movementType": "ProjectConsumption",
              "quantity": -5,
              "unitCost": 10
            }
            """);

        await AssertWarehouseUnchanged();
        await AssertNoMovements();
        await AssertProductCachesUnchanged();
        await AssertConsumptionCost(0m);
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task ProjectConsumption_AliasWithNegativeQuantity_IsRejected_AndDoesNotBookCost()
    {
        var result = await PostMovement("""
            {
              "movementType": "Consumption",
              "quantity": -8,
              "unitCost": 25,
              "description": "consumo invertido"
            }
            """);

        await AssertWarehouseUnchanged();
        await AssertNoMovements();
        await AssertConsumptionCost(0m);
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task ProjectConsumption_NegativeQuantityAgainstEmptyOnHand_IsRejected()
    {
        await SetWarehouseQuantity(_sourceWarehouseId, 0m);

        var result = await PostMovement("""
            {
              "movementType": "ProjectConsumption",
              "quantity": -5,
              "unitCost": 10
            }
            """);

        await using var reader = NewContext();
        var onHand = await WarehouseQuantity(reader, _sourceWarehouseId);
        Assert.Equal(0m, onHand);
        await AssertNoMovements();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task ProjectConsumption_ZeroQuantity_IsRejected_WithoutAMovementRow()
    {
        var result = await PostMovement("""
            {
              "movementType": "ProjectConsumption",
              "quantity": 0,
              "unitCost": 10
            }
            """);

        await AssertWarehouseUnchanged();
        await AssertNoMovements();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task PurchaseReception_NegativeQuantity_IsRejected_AndCannotDriveStockBelowZero()
    {
        var result = await PostMovement("""
            {
              "movementType": "PurchaseReception",
              "quantity": -25,
              "unitCost": 10
            }
            """, targetWarehouse: true);

        await AssertWarehouseUnchanged();
        await AssertNoMovements();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task PurchaseReception_NegativeQuantityWithNoStockRow_DoesNotCreateNegativeStock()
    {
        var freshWarehouse = Guid.Parse("88888888-8888-8888-8888-888888888888");
        await using (var db = NewContext())
        {
            db.Warehouses.Add(new Warehouse
            {
                Id = freshWarehouse,
                Name = "Depósito vacío",
                Location = "Anexo",
                BranchId = _branchId,
                IsActive = true
            });
            await db.SaveChangesAsync();
        }

        await using var writer = NewContext();
        var controller = new StockMovementsController(writer);
        var dto = Bind<StockMovementDto>($$"""
            {
              "productId": "{{_productId}}",
              "branchId": "{{_branchId}}",
              "targetWarehouseId": "{{freshWarehouse}}",
              "movementType": "PurchaseReception",
              "quantity": -3,
              "unitCost": 10,
              "date": "2026-04-01T12:00:00Z",
              "description": "recepcion negativa",
              "reference": "R-NEG"
            }
            """);
        Assert.True(dto.Quantity < 0);

        var result = await controller.PostStockMovement(dto);

        await using var reader = NewContext();
        var created = await reader.ProductStocks.SingleOrDefaultAsync(ps => ps.WarehouseId == freshWarehouse);
        Assert.Null(created);
        await AssertNoMovements();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task PurchaseReception_ZeroQuantity_IsRejected_WithoutAMovementRow()
    {
        var result = await PostMovement("""
            {
              "movementType": "PurchaseReception",
              "quantity": 0,
              "unitCost": 10
            }
            """, targetWarehouse: true);

        await AssertWarehouseUnchanged();
        await AssertNoMovements();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task StockTransfer_NegativeQuantity_IsRejected_AndDoesNotReverseWarehouses()
    {
        var result = await PostMovement("""
            {
              "movementType": "StockTransfer",
              "quantity": -3,
              "unitCost": 10
            }
            """, sourceWarehouse: true, targetWarehouse: true);

        await AssertWarehouseUnchanged();
        await AssertNoMovements();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task StockTransfer_ZeroQuantity_IsRejected_WithoutAMovementRow()
    {
        var result = await PostMovement("""
            {
              "movementType": "StockTransfer",
              "quantity": 0,
              "unitCost": 10
            }
            """, sourceWarehouse: true, targetWarehouse: true);

        await AssertWarehouseUnchanged();
        await AssertNoMovements();
        AssertRejected(result.Result!);
    }

    [Theory]
    [InlineData("Adjustment")]
    [InlineData("InitialBalance")]
    [InlineData("StockWithdrawal")]
    public async Task RecordOnlyMovement_NonPositiveQuantity_IsRejected_WithoutARow(string movementType)
    {
        var result = await PostMovement($$"""
            {
              "movementType": "{{movementType}}",
              "quantity": -2,
              "unitCost": 10
            }
            """);

        await AssertNoMovements();
        await AssertWarehouseUnchanged();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task Withdrawal_NegativeLine_IsRejected_StockDoesNotRise_PhaseCostDoesNotFall()
    {
        var result = await PostWithdrawal("""
            {
              "quantity": -4
            }
            """, approvedByCaller: true);

        await AssertPhaseCost(PhaseMaterialCost);
        await AssertProductCachesUnchanged();
        await AssertNoWithdrawals();
        await AssertNoMovements();
        AssertRejected(result);
    }

    [Fact]
    public async Task Withdrawal_NegativeLineWithoutSupervisor_IsRejected_AndDoesNotChangeTheOtherProduct()
    {
        var result = await PostWithdrawal("""
            {
              "quantity": -4
            }
            """, approvedByCaller: false, productId: _otherProductId);

        await AssertProductCachesUnchanged();
        await AssertPhaseCost(PhaseMaterialCost);
        await AssertNoWithdrawals();
        await AssertNoMovements();
        AssertRejected(result);
    }

    [Fact]
    public async Task Withdrawal_ZeroLine_IsRejected_WithoutAVoucherOrCostChange()
    {
        var result = await PostWithdrawal("""
            {
              "quantity": 0
            }
            """, approvedByCaller: true);

        await AssertNoWithdrawals();
        await AssertNoMovements();
        await AssertProductCachesUnchanged();
        await AssertPhaseCost(PhaseMaterialCost);
        AssertRejected(result);
    }

    [Fact]
    public async Task Dispatch_NegativeQuantity_IsRejected_AndProductStockDoesNotRise()
    {
        var result = await PostDispatch("""
            {
              "quantity": -6
            }
            """);

        await AssertProductCachesUnchanged();
        await AssertNoDispatches();
        await AssertNoMovements();
        await AssertConsumptionCost(0m);
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task Dispatch_ZeroQuantity_IsRejected_WithoutAMovementRow()
    {
        var result = await PostDispatch("""
            {
              "quantity": 0
            }
            """);

        await AssertNoMovements();
        await AssertNoDispatches();
        await AssertProductCachesUnchanged();
        AssertRejected(result.Result!);
    }

    [Fact]
    public async Task PurchaseOrderReceive_NegativeLine_IsRejected_AndProductStockDoesNotFall()
    {
        var orderId = await SaveOrder("""
            {
              "quantity": -7,
              "unitPrice": 10
            }
            """);

        await using var writer = NewContext();
        var controller = new PurchaseOrdersController(writer);
        var result = await controller.ReceiveOrder(orderId);

        await using var reader = NewContext();
        var order = await reader.PurchaseOrders.SingleAsync(o => o.Id == orderId);
        Assert.Equal("Pending", order.Status);
        await AssertProductCachesUnchanged();
        await AssertNoMovements();
        AssertRejected(result);
    }

    [Fact]
    public async Task PurchaseOrderReceive_ZeroLine_IsRejected_AndOrderStaysPending()
    {
        var orderId = await SaveOrder("""
            {
              "quantity": 0,
              "unitPrice": 10
            }
            """);

        await using var writer = NewContext();
        var controller = new PurchaseOrdersController(writer);
        var result = await controller.ReceiveOrder(orderId);

        await using var reader = NewContext();
        var order = await reader.PurchaseOrders.SingleAsync(o => o.Id == orderId);
        Assert.Equal("Pending", order.Status);
        await AssertProductCachesUnchanged();
        await AssertNoMovements();
        AssertRejected(result);
    }

    [Fact]
    public async Task ProjectConsumption_PositiveQuantityWithinOnHand_DecreasesThatWarehouseOnly()
    {
        var result = await PostMovement("""
            {
              "movementType": "ProjectConsumption",
              "quantity": 4,
              "unitCost": 10
            }
            """);

        AssertAccepted(result.Result!);
        await using var reader = NewContext();
        Assert.Equal(SourceOnHand - 4m, await WarehouseQuantity(reader, _sourceWarehouseId));
        Assert.Equal(TargetOnHand, await WarehouseQuantity(reader, _targetWarehouseId));
        await AssertProductCachesUnchanged();
        await AssertConsumptionCost(40m);
    }

    [Fact]
    public async Task ProjectConsumption_PositiveQuantityAboveOnHand_IsRejected_AndStockStays()
    {
        var result = await PostMovement("""
            {
              "movementType": "ProjectConsumption",
              "quantity": 11,
              "unitCost": 10
            }
            """);

        AssertRejected(result.Result!);
        await AssertWarehouseUnchanged();
        await AssertNoMovements();
    }

    [Fact]
    public async Task PurchaseReception_PositiveQuantity_IncreasesTheTargetWarehouse()
    {
        var result = await PostMovement("""
            {
              "movementType": "PurchaseReception",
              "quantity": 6,
              "unitCost": 10
            }
            """, targetWarehouse: true);

        AssertAccepted(result.Result!);
        await using var reader = NewContext();
        Assert.Equal(SourceOnHand, await WarehouseQuantity(reader, _sourceWarehouseId));
        Assert.Equal(TargetOnHand + 6m, await WarehouseQuantity(reader, _targetWarehouseId));
    }

    [Fact]
    public async Task Withdrawal_PositiveLine_DecreasesTheRequestedProduct_AndIncreasesPhaseCost()
    {
        var result = await PostWithdrawal("""
            {
              "quantity": 4
            }
            """, approvedByCaller: true);

        AssertAccepted(result);
        await using var reader = NewContext();
        var product = await reader.Products.SingleAsync(p => p.Id == _productId);
        var other = await reader.Products.SingleAsync(p => p.Id == _otherProductId);
        Assert.Equal(ProductCache - 4m, product.Stock);
        Assert.Equal(OtherProductCache, other.Stock);
        await AssertPhaseCost(PhaseMaterialCost + (4m * UnitCost));
        var movement = await reader.StockMovements.SingleAsync();
        Assert.Equal(_productId, movement.ProductId);
        Assert.Equal(-4m, movement.Quantity);
    }

    [Fact]
    public async Task Dispatch_PositiveQuantity_DecreasesTheRequestedProductOnly()
    {
        var result = await PostDispatch("""
            {
              "quantity": 5
            }
            """);

        AssertAccepted(result.Result!);
        await using var reader = NewContext();
        var product = await reader.Products.SingleAsync(p => p.Id == _productId);
        var other = await reader.Products.SingleAsync(p => p.Id == _otherProductId);
        Assert.Equal(ProductCache - 5m, product.Stock);
        Assert.Equal(OtherProductCache, other.Stock);
        var movement = await reader.StockMovements.SingleAsync();
        Assert.Equal(_productId, movement.ProductId);
        Assert.Equal(-5m, movement.Quantity);
    }

    [Fact]
    public async Task PurchaseOrderReceive_PositiveLine_IncreasesTheOrderedProductOnly()
    {
        var orderId = await SaveOrder("""
            {
              "quantity": 3,
              "unitPrice": 12
            }
            """);

        await using var writer = NewContext();
        var controller = new PurchaseOrdersController(writer);
        var result = await controller.ReceiveOrder(orderId);

        AssertAccepted(result);
        await using var reader = NewContext();
        var product = await reader.Products.SingleAsync(p => p.Id == _productId);
        var other = await reader.Products.SingleAsync(p => p.Id == _otherProductId);
        Assert.Equal(ProductCache + 3m, product.Stock);
        Assert.Equal(OtherProductCache, other.Stock);
        var order = await reader.PurchaseOrders.SingleAsync(o => o.Id == orderId);
        Assert.Equal("Received", order.Status);
    }

    private async Task<ActionResult<StockMovement>> PostMovement(
        string quantityFragment,
        bool sourceWarehouse = true,
        bool targetWarehouse = false)
    {
        var source = sourceWarehouse ? $""" "sourceWarehouseId": "{_sourceWarehouseId}", """ : "";
        var target = targetWarehouse ? $""" "targetWarehouseId": "{_targetWarehouseId}", """ : "";
        var json = $$"""
            {
              "productId": "{{_productId}}",
              "branchId": "{{_branchId}}",
              "projectId": "{{_projectId}}",
              "projectPhaseId": "{{_phaseId}}",
              {{source}}
              {{target}}
              {{quantityFragment.Trim().TrimStart('{').TrimEnd('}')}},
              "date": "2026-04-01T12:00:00Z",
              "description": "movimiento de prueba",
              "reference": "REF-1"
            }
            """;
        var dto = Bind<StockMovementDto>(json);

        await using var writer = NewContext();
        var controller = new StockMovementsController(writer);
        return await controller.PostStockMovement(dto);
    }

    private async Task<IActionResult> PostWithdrawal(
        string quantityFragment,
        bool approvedByCaller,
        Guid? productId = null)
    {
        var lineProduct = productId ?? _productId;
        var approver = approvedByCaller
            ? """ "approvedByUserId": "99999999-9999-9999-9999-999999999999", """
            : "";
        var json = $$"""
            {
              "projectId": "{{_projectId}}",
              "projectPhaseId": "{{_phaseId}}",
              "warehouseId": "{{_sourceWarehouseId}}",
              "requestedByUserId": "99999999-9999-9999-9999-999999999999",
              {{approver}}
              "withdrawalNumber": "VALE-TEST-1",
              "description": "vale de prueba",
              "items": [
                {
                  "productId": "{{lineProduct}}",
                  "productName": "linea",
                  {{quantityFragment.Trim().TrimStart('{').TrimEnd('}')}}
                }
              ]
            }
            """;
        var withdrawal = Bind<StockWithdrawal>(json);
        Assert.NotEmpty(withdrawal.Items);

        await using var writer = NewContext();
        var controller = new InventoryController(new LogisticsService(writer), writer);
        return await controller.CreateWithdrawal(withdrawal);
    }

    private async Task<ActionResult<Dispatch>> PostDispatch(string quantityFragment)
    {
        var json = $$"""
            {
              "projectId": "{{_projectId}}",
              "note": "remito de prueba",
              "items": [
                {
                  "productId": "{{_productId}}",
                  "productName": "Cemento",
                  "projectPhaseId": "{{_phaseId}}",
                  "projectPhaseName": "Estructura",
                  {{quantityFragment.Trim().TrimStart('{').TrimEnd('}')}}
                }
              ]
            }
            """;
        var dispatch = Bind<Dispatch>(json);

        await using var writer = NewContext();
        var controller = new DispatchController(writer);
        return await controller.PostDispatch(dispatch);
    }

    private async Task<Guid> SaveOrder(string quantityFragment)
    {
        var json = $$"""
            {
              "providerId": "{{_providerId}}",
              "projectId": "{{_projectId}}",
              "items": [
                {
                  "productId": "{{_productId}}",
                  {{quantityFragment.Trim().TrimStart('{').TrimEnd('}')}}
                }
              ]
            }
            """;
        var order = Bind<PurchaseOrder>(json);
        Assert.NotEmpty(order.Items);

        await using var db = NewContext();
        db.PurchaseOrders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private static T Bind<T>(string json)
    {
        var bound = JsonSerializer.Deserialize<T>(json, JsonOptions);
        Assert.NotNull(bound);
        return bound;
    }

    private AppDbContext NewContext() => new(_options);

    private async Task SetWarehouseQuantity(Guid warehouseId, decimal quantity)
    {
        await using var db = NewContext();
        var row = await db.ProductStocks.SingleAsync(ps => ps.ProductId == _productId && ps.WarehouseId == warehouseId);
        row.Quantity = quantity;
        await db.SaveChangesAsync();
    }

    private static async Task<decimal> WarehouseQuantity(AppDbContext reader, Guid warehouseId)
    {
        return await reader.ProductStocks
            .Where(ps => ps.WarehouseId == warehouseId)
            .Select(ps => ps.Quantity)
            .SingleAsync();
    }

    private async Task AssertWarehouseUnchanged()
    {
        await using var reader = NewContext();
        Assert.Equal(SourceOnHand, await WarehouseQuantity(reader, _sourceWarehouseId));
        Assert.Equal(TargetOnHand, await WarehouseQuantity(reader, _targetWarehouseId));
    }

    private async Task AssertProductCachesUnchanged()
    {
        await using var reader = NewContext();
        var product = await reader.Products.SingleAsync(p => p.Id == _productId);
        var other = await reader.Products.SingleAsync(p => p.Id == _otherProductId);
        Assert.Equal(ProductCache, product.Stock);
        Assert.Equal(OtherProductCache, other.Stock);
    }

    private async Task AssertPhaseCost(decimal expected)
    {
        await using var reader = NewContext();
        var phase = await reader.ProjectPhases.SingleAsync(p => p.Id == _phaseId);
        Assert.Equal(expected, phase.ActualMaterialCost);
    }

    private async Task AssertNoMovements()
    {
        await using var reader = NewContext();
        Assert.Equal(0, await reader.StockMovements.CountAsync());
    }

    private async Task AssertNoWithdrawals()
    {
        await using var reader = NewContext();
        Assert.Equal(0, await reader.StockWithdrawals.CountAsync());
        Assert.Equal(0, await reader.StockWithdrawalItems.CountAsync());
    }

    private async Task AssertNoDispatches()
    {
        await using var reader = NewContext();
        Assert.Equal(0, await reader.Dispatches.CountAsync());
        Assert.Equal(0, await reader.DispatchItems.CountAsync());
    }

    private async Task AssertConsumptionCost(decimal expected)
    {
        await using var reader = NewContext();
        var rows = await reader.StockMovements
            .Where(m => m.ProjectId == _projectId && m.MovementType == StockMovementType.ProjectConsumption)
            .Select(m => new { m.Quantity, m.UnitCost })
            .ToListAsync();
        var spent = rows.Sum(m => Math.Abs(m.Quantity) * m.UnitCost);
        Assert.Equal(expected, spent);
    }

    private static void AssertRejected(IActionResult result)
    {
        var status = StatusCodeOf(result);
        Assert.Equal(StatusCodes.Status400BadRequest, status);
    }

    private static void AssertAccepted(IActionResult result)
    {
        var status = StatusCodeOf(result);
        Assert.Equal(StatusCodes.Status200OK, status);
    }

    private static int StatusCodeOf(IActionResult result) => result switch
    {
        ObjectResult objectResult => objectResult.StatusCode ?? StatusCodes.Status200OK,
        StatusCodeResult statusResult => statusResult.StatusCode,
        _ => throw new InvalidOperationException($"Unexpected action result {result.GetType().Name}")
    };
}

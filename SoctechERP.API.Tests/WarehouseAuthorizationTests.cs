using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Tests;

/// <summary>
/// Module permissions returned by login are an authorization boundary.
/// STOCK_OUT is required to take materials out of inventory.
/// STOCK_IN is required to receive materials and raise on-hand stock.
/// SuperAdmin is allowed without a permission row.
/// The caller's token decides, and the permission is read when the route runs.
///
/// Untested on purpose: InventoryController.GetStock and GoodsReceiptController.GetPendingPurchaseOrders
/// only read data. PurchaseOrdersController.ReceiveOrder also changes on-hand stock and cost, but the
/// client places that action under PURCHASE_ORDERS rather than the stock modules.
/// StockMovements types Adjustment, InitialBalance, and StockWithdrawal insert a ledger row and are not covered.
/// </summary>
[Collection("warehouse-authz")]
public class WarehouseAuthorizationTests
{
    private readonly WarehouseAuthorizationFixture _fx;

    public WarehouseAuthorizationTests(WarehouseAuthorizationFixture fixture) => _fx = fixture;

    [Fact]
    public async Task Login_for_projects_user_omits_stock_modules()
    {
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);
        Assert.NotNull(client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task Anonymous_withdraw_is_rejected_and_does_not_change_stock()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = _fx.Factory.CreateClient();

        var response = await PostWithdraw(client, seeded.project, seeded.phase, seeded.product.Id, _fx.SuperAdmin.Id);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertProduct(seeded.product.Id, 10m, 5m);
        await AssertPhaseCost(seeded.phase.Id, 0m);
        await AssertNoWithdrawalFor(seeded.product.Id);
    }

    [Fact]
    public async Task Projects_user_cannot_withdraw_even_if_body_names_a_superadmin()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await PostWithdraw(client, seeded.project, seeded.phase, seeded.product.Id, _fx.SuperAdmin.Id);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertProduct(seeded.product.Id, 10m, 5m);
        await AssertBystander(seeded.bystander.Id, 20m);
        await AssertPhaseCost(seeded.phase.Id, 0m);
        await AssertNoWithdrawalFor(seeded.product.Id);
        await AssertNoMovementFor(seeded.product.Id);
    }

    [Fact]
    public async Task Stock_in_user_cannot_withdraw()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);

        var response = await PostWithdraw(client, seeded.project, seeded.phase, seeded.product.Id, _fx.StockInUser.Id);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertProduct(seeded.product.Id, 10m, 5m);
        await AssertPhaseCost(seeded.phase.Id, 0m);
    }

    [Fact]
    public async Task Disabled_stock_out_permission_cannot_withdraw()
    {
        await SetPermission(_fx.StockOutUser.Id, _fx.StockOutModuleId, enabled: false);
        try
        {
            var seeded = await _fx.SeedWithdrawalTarget();
            using var client = await _fx.Login(_fx.StockOutUser, []);

            var response = await PostWithdraw(client, seeded.project, seeded.phase, seeded.product.Id, _fx.StockOutUser.Id);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            await AssertProduct(seeded.product.Id, 10m, 5m);
            await AssertPhaseCost(seeded.phase.Id, 0m);
        }
        finally
        {
            await SetPermission(_fx.StockOutUser.Id, _fx.StockOutModuleId, enabled: true);
        }
    }

    [Fact]
    public async Task Revoked_stock_out_permission_is_enforced_for_the_token_already_issued()
    {
        using var client = await _fx.Login(_fx.RevocableUser, ["STOCK_OUT"]);
        await SetPermission(_fx.RevocableUser.Id, _fx.StockOutModuleId, enabled: false);
        try
        {
            var seeded = await _fx.SeedWithdrawalTarget();
            var response = await PostWithdraw(client, seeded.project, seeded.phase, seeded.product.Id, _fx.RevocableUser.Id);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            await AssertProduct(seeded.product.Id, 10m, 5m);
            await AssertPhaseCost(seeded.phase.Id, 0m);
            await AssertNoWithdrawalFor(seeded.product.Id);
        }
        finally
        {
            await SetPermission(_fx.RevocableUser.Id, _fx.StockOutModuleId, enabled: true);
        }
    }

    [Fact]
    public async Task Stock_out_user_withdraws_only_the_requested_product_and_posts_phase_cost()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = await _fx.Login(_fx.StockOutUser, ["STOCK_OUT"]);

        var response = await PostWithdraw(client, seeded.project, seeded.phase, seeded.product.Id, _fx.SuperAdmin.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertProduct(seeded.product.Id, 8m, 5m);
        await AssertBystander(seeded.bystander.Id, 20m);
        await AssertPhaseCost(seeded.phase.Id, 10m);
    }

    [Fact]
    public async Task SuperAdmin_can_withdraw_without_a_permission_row()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = await _fx.Login(_fx.SuperAdmin);

        var response = await PostWithdraw(client, seeded.project, seeded.phase, seeded.product.Id, _fx.ProjectsUser.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertProduct(seeded.product.Id, 8m, 5m);
        await AssertPhaseCost(seeded.phase.Id, 10m);
    }

    [Fact]
    public async Task Projects_user_cannot_save_a_goods_receipt_draft()
    {
        var before = await CountReceipts();
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await PostDraft(client, Guid.NewGuid(), _fx.SuperAdmin.Id);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, await CountReceipts());
    }

    [Fact]
    public async Task Stock_out_user_cannot_save_a_goods_receipt_draft()
    {
        var before = await CountReceipts();
        using var client = await _fx.Login(_fx.StockOutUser, ["STOCK_OUT"]);

        var response = await PostDraft(client, Guid.NewGuid(), _fx.StockOutUser.Id);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, await CountReceipts());
    }

    [Fact]
    public async Task Stock_in_user_can_save_a_goods_receipt_draft_without_changing_stock()
    {
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Cal",
            Sku = "CAL-" + Guid.NewGuid().ToString("N")[..12],
            Stock = 10m,
            CostPrice = 5m,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        await using (var scope = _fx.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Products.Add(product);
            await db.SaveChangesAsync();
        }

        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);
        var response = await PostDraft(client, product.Id, _fx.StockInUser.Id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertProduct(product.Id, 10m, 5m);
    }

    [Fact]
    public async Task Projects_user_cannot_confirm_a_receipt_owned_by_a_superadmin()
    {
        var seeded = await _fx.SeedDraftReceipt();
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await client.PostAsync($"/api/GoodsReceipt/{seeded.receipt.Id}/confirm", content: null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertProduct(seeded.product.Id, 10m, 5m);
        await AssertBystander(seeded.bystander.Id, 8m);
        await AssertReceiptStatus(seeded.receipt.Id, ReceiptStatus.Draft);
    }

    [Fact]
    public async Task Stock_out_user_cannot_confirm_a_receipt()
    {
        var seeded = await _fx.SeedDraftReceipt();
        using var client = await _fx.Login(_fx.StockOutUser, ["STOCK_OUT"]);

        var response = await client.PostAsync($"/api/GoodsReceipt/{seeded.receipt.Id}/confirm", content: null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertProduct(seeded.product.Id, 10m, 5m);
        await AssertReceiptStatus(seeded.receipt.Id, ReceiptStatus.Draft);
    }

    [Fact]
    public async Task Stock_in_user_confirm_updates_only_the_receipt_products_and_average_cost()
    {
        var seeded = await _fx.SeedDraftReceipt();
        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);

        var response = await client.PostAsync($"/api/GoodsReceipt/{seeded.receipt.Id}/confirm", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertProduct(seeded.product.Id, 14m, 7.86m);
        await AssertBystander(seeded.bystander.Id, 8m);
        await AssertReceiptStatus(seeded.receipt.Id, ReceiptStatus.Confirmed);
        await AssertOtherReceiptStillDraft(seeded.bystander.Id);
    }

    [Fact]
    public async Task SuperAdmin_can_confirm_a_receipt()
    {
        var seeded = await _fx.SeedDraftReceipt();
        using var client = await _fx.Login(_fx.SuperAdmin);

        var response = await client.PostAsync($"/api/GoodsReceipt/{seeded.receipt.Id}/confirm", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertProduct(seeded.product.Id, 14m, 7.86m);
        await AssertReceiptStatus(seeded.receipt.Id, ReceiptStatus.Confirmed);
    }

    [Fact]
    public async Task Projects_user_cannot_attach_receipt_evidence()
    {
        var seeded = await _fx.SeedDraftReceipt();
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await client.PostAsJsonAsync($"/api/GoodsReceipt/{seeded.receipt.Id}/evidence", "https://example.test/remito.jpg");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertEvidenceUnchanged(seeded.receipt.Id);
        await AssertProduct(seeded.product.Id, 10m, 5m);
    }

    [Fact]
    public async Task Stock_in_user_can_attach_receipt_evidence()
    {
        var seeded = await _fx.SeedDraftReceipt();
        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);

        var response = await client.PostAsJsonAsync($"/api/GoodsReceipt/{seeded.receipt.Id}/evidence", "https://example.test/remito.jpg");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertEvidence(seeded.receipt.Id, "https://example.test/remito.jpg");
    }

    [Fact]
    public async Task Projects_user_cannot_post_purchase_reception_stock_movement()
    {
        var productId = await SeedWarehouseQuantity(3m);
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await PostMovement(client, "PurchaseReception", productId, _fx.WarehouseId, source: false);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 3m);
        await AssertNoMovementFor(productId);
    }

    [Fact]
    public async Task Stock_out_user_cannot_post_purchase_reception_stock_movement()
    {
        var productId = await SeedWarehouseQuantity(3m);
        using var client = await _fx.Login(_fx.StockOutUser, ["STOCK_OUT"]);

        var response = await PostMovement(client, "PurchaseReception", productId, _fx.WarehouseId, source: false);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 3m);
    }

    [Fact]
    public async Task Stock_in_user_purchase_reception_increases_only_that_warehouse_quantity()
    {
        var productId = await SeedWarehouseQuantity(3m);
        var otherWarehouse = await AddWarehouse();
        await SeedWarehouseQuantity(productId, otherWarehouse, 1m);
        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);

        var response = await PostMovement(client, "PurchaseReception", productId, _fx.WarehouseId, source: false, quantity: 4m);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 7m);
        await AssertWarehouseQuantity(productId, otherWarehouse, 1m);
    }

    [Fact]
    public async Task Projects_user_cannot_transfer_stock()
    {
        var productId = await SeedWarehouseQuantity(10m);
        var target = await AddWarehouse();
        await SeedWarehouseQuantity(productId, target, 1m);
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await PostTransfer(client, productId, _fx.WarehouseId, target, 3m);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 10m);
        await AssertWarehouseQuantity(productId, target, 1m);
    }

    [Fact]
    public async Task Stock_in_user_transfer_moves_only_the_named_warehouses()
    {
        var productId = await SeedWarehouseQuantity(10m);
        var target = await AddWarehouse();
        var untouched = await AddWarehouse();
        await SeedWarehouseQuantity(productId, target, 1m);
        await SeedWarehouseQuantity(productId, untouched, 4m);
        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);

        var response = await PostTransfer(client, productId, _fx.WarehouseId, target, 3m);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 7m);
        await AssertWarehouseQuantity(productId, target, 4m);
        await AssertWarehouseQuantity(productId, untouched, 4m);
    }

    [Fact]
    public async Task Projects_user_cannot_post_project_consumption()
    {
        var productId = await SeedWarehouseQuantity(10m);
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await PostMovement(client, "ProjectConsumption", productId, _fx.WarehouseId, source: true, quantity: 2m);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 10m);
        await AssertNoMovementFor(productId);
    }

    [Fact]
    public async Task Stock_in_user_cannot_post_project_consumption()
    {
        var productId = await SeedWarehouseQuantity(10m);
        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);

        var response = await PostMovement(client, "ProjectConsumption", productId, _fx.WarehouseId, source: true, quantity: 2m);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 10m);
    }

    [Fact]
    public async Task Stock_out_user_can_post_project_consumption()
    {
        var productId = await SeedWarehouseQuantity(10m);
        using var client = await _fx.Login(_fx.StockOutUser, ["STOCK_OUT"]);

        var response = await PostMovement(client, "ProjectConsumption", productId, _fx.WarehouseId, source: true, quantity: 2m);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertWarehouseQuantity(productId, _fx.WarehouseId, 8m);
    }

    [Fact]
    public async Task Projects_user_cannot_dispatch_stock()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = await _fx.Login(_fx.ProjectsUser, ["PROJECTS"]);

        var response = await PostDispatch(client, seeded.project.Id, seeded.product.Id, 2d);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertProduct(seeded.product.Id, 10m, 5m);
        await AssertBystander(seeded.bystander.Id, 20m);
    }

    [Fact]
    public async Task Stock_in_user_cannot_dispatch_stock()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = await _fx.Login(_fx.StockInUser, ["STOCK_IN"]);

        var response = await PostDispatch(client, seeded.project.Id, seeded.product.Id, 2d);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await AssertProduct(seeded.product.Id, 10m, 5m);
    }

    [Fact]
    public async Task Stock_out_user_dispatch_decreases_only_the_named_product()
    {
        var seeded = await _fx.SeedWithdrawalTarget();
        using var client = await _fx.Login(_fx.StockOutUser, ["STOCK_OUT"]);

        var response = await PostDispatch(client, seeded.project.Id, seeded.product.Id, 2d);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertProduct(seeded.product.Id, 8m, 5m);
        await AssertBystander(seeded.bystander.Id, 20m);
    }

    private async Task<HttpResponseMessage> PostWithdraw(HttpClient client, Project project, ProjectPhase phase, Guid productId, Guid requestedByUserId)
    {
        return await client.PostAsJsonAsync("/api/Inventory/withdraw", new
        {
            projectId = project.Id,
            projectPhaseId = phase.Id,
            warehouseId = _fx.WarehouseId,
            requestedByUserId,
            withdrawalNumber = "VALE-" + Guid.NewGuid().ToString("N")[..8],
            description = "Materiales de obra",
            items = new[]
            {
                new { productId, quantity = 2m }
            }
        });
    }

    private async Task<HttpResponseMessage> PostDraft(HttpClient client, Guid productId, Guid receivedByUserId)
    {
        return await client.PostAsJsonAsync("/api/GoodsReceipt", new
        {
            purchaseOrderId = Guid.NewGuid(),
            remitoNumber = "R-" + Guid.NewGuid().ToString("N")[..8],
            targetWarehouseId = _fx.WarehouseId,
            targetBranchId = _fx.BranchId,
            providerName = "Proveedor",
            receivedByUserId,
            items = new[]
            {
                new
                {
                    productId,
                    productName = "Material",
                    quantityOrdered = 1m,
                    quantityReceived = 1m
                }
            }
        });
    }

    private async Task<HttpResponseMessage> PostMovement(HttpClient client, string movementType, Guid productId, Guid warehouseId, bool source, decimal quantity = 2m)
    {
        return await client.PostAsJsonAsync("/api/StockMovements", new
        {
            productId,
            branchId = _fx.BranchId,
            sourceWarehouseId = source ? warehouseId : (Guid?)null,
            targetWarehouseId = source ? (Guid?)null : warehouseId,
            movementType,
            quantity,
            unitCost = 1m,
            date = DateTime.UtcNow,
            description = "movimiento",
            reference = "T-" + Guid.NewGuid().ToString("N")[..6]
        });
    }

    private async Task<HttpResponseMessage> PostTransfer(HttpClient client, Guid productId, Guid sourceId, Guid targetId, decimal quantity)
    {
        return await client.PostAsJsonAsync("/api/StockMovements", new
        {
            productId,
            branchId = _fx.BranchId,
            sourceWarehouseId = sourceId,
            targetWarehouseId = targetId,
            movementType = "StockTransfer",
            quantity,
            unitCost = 1m,
            date = DateTime.UtcNow,
            description = "transferencia",
            reference = "TR-" + Guid.NewGuid().ToString("N")[..6]
        });
    }

    private static async Task<HttpResponseMessage> PostDispatch(HttpClient client, Guid projectId, Guid productId, double quantity)
    {
        return await client.PostAsJsonAsync("/api/Dispatch", new
        {
            projectId,
            note = "salida",
            items = new[]
            {
                new { productId, quantity, productName = "Cemento" }
            }
        });
    }

    private async Task SetPermission(Guid userId, Guid moduleId, bool enabled)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.UserPermissions.SingleOrDefaultAsync(p => p.UserId == userId && p.ModuleId == moduleId);
        if (row == null)
        {
            db.UserPermissions.Add(new UserPermission
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                ModuleId = moduleId,
                IsEnabled = enabled
            });
        }
        else
        {
            row.IsEnabled = enabled;
        }

        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedWarehouseQuantity(decimal quantity)
    {
        var productId = Guid.NewGuid();
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Products.Add(new Product
        {
            Id = productId,
            Name = "Bulk",
            Sku = "BLK-" + Guid.NewGuid().ToString("N")[..12],
            Stock = 0,
            CostPrice = 1m,
            IsActive = true,
            RequiresConsumptionControl = false
        });
        db.ProductStocks.Add(new ProductStock
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            WarehouseId = _fx.WarehouseId,
            Quantity = quantity
        });
        await db.SaveChangesAsync();
        return productId;
    }

    private async Task SeedWarehouseQuantity(Guid productId, Guid warehouseId, decimal quantity)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ProductStocks.Add(new ProductStock
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            WarehouseId = warehouseId,
            Quantity = quantity
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> AddWarehouse()
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var warehouse = new Warehouse
        {
            Id = Guid.NewGuid(),
            Name = "Pañol " + Guid.NewGuid().ToString("N")[..6],
            Location = "Obra",
            BranchId = _fx.BranchId,
            IsActive = true
        };
        db.Warehouses.Add(warehouse);
        await db.SaveChangesAsync();
        return warehouse.Id;
    }

    private async Task AssertProduct(Guid productId, decimal stock, decimal cost)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        Assert.Equal(stock, product.Stock);
        Assert.Equal(cost, product.CostPrice);
    }

    private async Task AssertBystander(Guid productId, decimal stock)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = await db.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        Assert.Equal(stock, product.Stock);
    }

    private async Task AssertPhaseCost(Guid phaseId, decimal cost)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var phase = await db.ProjectPhases.AsNoTracking().SingleAsync(p => p.Id == phaseId);
        Assert.Equal(cost, phase.ActualMaterialCost);
    }

    private async Task AssertNoWithdrawalFor(Guid productId)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var count = await db.StockWithdrawalItems.CountAsync(i => i.ProductId == productId);
        Assert.Equal(0, count);
    }

    private async Task AssertNoMovementFor(Guid productId)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var count = await db.StockMovements.CountAsync(m => m.ProductId == productId);
        Assert.Equal(0, count);
    }

    private async Task AssertReceiptStatus(Guid receiptId, ReceiptStatus status)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipt = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.Id == receiptId);
        Assert.Equal(status, receipt.Status);
    }

    private async Task AssertOtherReceiptStillDraft(Guid bystanderProductId)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var item = await db.GoodsReceiptItems.AsNoTracking().SingleAsync(i => i.ProductId == bystanderProductId);
        var receipt = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.Id == item.GoodsReceiptId);
        Assert.Equal(ReceiptStatus.Draft, receipt.Status);
        var product = await db.Products.AsNoTracking().SingleAsync(p => p.Id == bystanderProductId);
        Assert.Equal(8m, product.Stock);
    }

    private async Task AssertEvidenceUnchanged(Guid receiptId)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipt = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.Id == receiptId);
        Assert.True(string.IsNullOrEmpty(receipt.EvidencePhotoUrl));
    }

    private async Task AssertEvidence(Guid receiptId, string url)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipt = await db.GoodsReceipts.AsNoTracking().SingleAsync(r => r.Id == receiptId);
        Assert.Equal(url, receipt.EvidencePhotoUrl);
    }

    private async Task AssertWarehouseQuantity(Guid productId, Guid warehouseId, decimal quantity)
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ProductStocks.AsNoTracking()
            .SingleAsync(s => s.ProductId == productId && s.WarehouseId == warehouseId);
        Assert.Equal(quantity, row.Quantity);
    }

    private async Task<int> CountReceipts()
    {
        await using var scope = _fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.GoodsReceipts.CountAsync();
    }
}

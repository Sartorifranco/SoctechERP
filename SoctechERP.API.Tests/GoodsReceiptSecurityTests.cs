using System.Net.Http.Json;
using Xunit;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for goods-receipt confirmation.
/// Receiving authority is the product's own rule: role SuperAdmin, or an enabled
/// UserPermission for the SystemModule whose Code is STOCK_IN. Login stores that
/// decision in UserPermissions and puts only ClaimTypes.Role plus an "Id" claim
/// on the token. Role User and Role Admin without STOCK_IN cannot confirm.
/// A confirmed line must match a purchase-order line. The received quantity,
/// including every line of the same confirm and quantities already confirmed
/// for that order and product, cannot exceed the order quantity. The line's
/// QuantityOrdered field is not the cap. Average cost changes only when the
/// matched order price is greater than zero, and only for the quantity actually
/// received. A rejected confirm leaves stock, cost, movements, and receipt
/// status uncommitted.
/// </summary>
public class GoodsReceiptSecurityTests
{
    [Fact]
    public async Task OpenRegistrationIssuesAnOrdinaryUserSession()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new AuthController(db, new ConfigurationBuilder().Build());

        var registered = await controller.Register(new User
        {
            Username = "signup-user",
            Password = "placeholder",
            Role = "User"
        });
        Assert.IsType<OkObjectResult>(registered);

        var login = await controller.Login(new LoginDto
        {
            Username = "signup-user",
            Password = "placeholder"
        });
        var ok = Assert.IsType<OkObjectResult>(login);
        var role = ok.Value!.GetType().GetProperty("Role")!.GetValue(ok.Value) as string;
        var permissions = ok.Value!.GetType().GetProperty("Permissions")!.GetValue(ok.Value) as IEnumerable<string>;
        Assert.Equal("User", role);
        Assert.DoesNotContain("STOCK_IN", permissions ?? Array.Empty<string>());
    }

    [Fact]
    public async Task AnonymousConfirmDoesNotChangeStock()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(host, world.ValuableProductId, quantityReceived: 1_000_000m);

        var response = await Confirm(host, draftId, role: null, userId: null);

        Assert.False(response.IsSuccessStatusCode);
        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertReceiptNotConfirmed(host, draftId);
        await AssertNoMovement(host, world.ValuableProductId);
    }

    [Fact]
    public async Task OrdinaryUserCannotConfirmAReceiptWithinTheOrder()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(
            host, world.OrderedProductId, quantityReceived: ReceiptWorld.OrderQuantity);

        var created = await PostDraft(host, world, world.OrdinaryUserId, "User", world.OrderedProductId, ReceiptWorld.OrderQuantity);
        var confirmedSeed = await Confirm(host, draftId, "User", world.OrdinaryUserId);

        Assert.False(confirmedSeed.IsSuccessStatusCode, await Body(confirmedSeed));
        if (created.Id is Guid createdId)
        {
            var confirmedNew = await Confirm(host, createdId, "User", world.OrdinaryUserId);
            Assert.False(confirmedNew.IsSuccessStatusCode, await Body(confirmedNew));
        }

        await AssertProductUntouched(host, world.OrderedProductId);
        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertReceiptNotConfirmed(host, draftId);
    }

    [Fact]
    public async Task AdminWithoutStockInCannotConfirmAReceiptWithinTheOrder()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(
            host, world.OrderedProductId, quantityReceived: ReceiptWorld.OrderQuantity);

        var response = await Confirm(host, draftId, "Admin", world.AdminId);

        Assert.False(response.IsSuccessStatusCode, await Body(response));
        await AssertProductUntouched(host, world.OrderedProductId);
        await AssertReceiptNotConfirmed(host, draftId);
    }

    [Fact]
    public async Task DisabledStockInPermissionDoesNotAuthorizeConfirm()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(
            host, world.OrderedProductId, quantityReceived: ReceiptWorld.OrderQuantity);

        var response = await Confirm(host, draftId, "User", world.DisabledStockInUserId);

        Assert.False(response.IsSuccessStatusCode, await Body(response));
        await AssertProductUntouched(host, world.OrderedProductId);
        await AssertReceiptNotConfirmed(host, draftId);
    }

    [Fact]
    public async Task OrdinaryUserAttackDoesNotDiluteCostUsedByLaterWithdrawals()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);

        var created = await PostDraft(
            host, world, world.OrdinaryUserId, "User", world.ValuableProductId, quantityReceived: 1_000_000m);
        Assert.True(created.Id.HasValue, await Body(created.Response));
        var confirmed = await Confirm(host, created.Id!.Value, "User", world.OrdinaryUserId);
        Assert.False(confirmed.IsSuccessStatusCode, await Body(confirmed));

        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertNoMovement(host, world.ValuableProductId);
        await AssertWithdrawalAndDispatchKeepOriginalCost(host, world);
    }

    [Fact]
    public async Task ReceivingRoleCannotPostAProductThatIsNotOnTheOrder()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);

        var created = await PostDraft(
            host, world, world.SuperAdminId, "SuperAdmin", world.ValuableProductId, quantityReceived: 1_000_000m);
        Assert.True(created.Response.IsSuccessStatusCode, await Body(created.Response));
        var confirmed = await Confirm(host, created.Id!.Value, "SuperAdmin", world.SuperAdminId);

        Assert.False(confirmed.IsSuccessStatusCode, await Body(confirmed));
        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertProductUntouched(host, world.OrderedProductId);
        await AssertReceiptNotConfirmed(host, created.Id!.Value);
        await AssertNoMovement(host, world.ValuableProductId);
        await AssertNoMovement(host, world.OrderedProductId);
        await AssertWithdrawalAndDispatchKeepOriginalCost(host, world);
    }

    [Fact]
    public async Task StockInUserCannotPostAProductThatIsNotOnTheOrder()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(host, world.ValuableProductId, quantityReceived: 1_000_000m);

        var response = await Confirm(host, draftId, "User", world.StockInUserId);

        Assert.False(response.IsSuccessStatusCode, await Body(response));
        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertProductUntouched(host, world.OrderedProductId);
        await AssertReceiptNotConfirmed(host, draftId);
    }

    [Fact]
    public async Task MissingPurchaseOrderDoesNotReceiveAtZeroCost()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(
            host,
            world.ValuableProductId,
            quantityReceived: 1_000_000m,
            purchaseOrderId: Guid.NewGuid());

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        Assert.False(response.IsSuccessStatusCode, await Body(response));
        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertReceiptNotConfirmed(host, draftId);
        await AssertNoMovement(host, world.ValuableProductId);
    }

    [Fact]
    public async Task EmptyPurchaseOrderDoesNotReceiveAtZeroCost()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var emptyOrderId = Guid.NewGuid();
        await host.InDb(async db =>
        {
            db.PurchaseOrders.Add(new PurchaseOrder
            {
                Id = emptyOrderId,
                OrderNumber = "OC-EMPTY",
                ProviderId = Guid.NewGuid(),
                Date = DateTime.UtcNow,
                Status = "Pending"
            });
            await db.SaveChangesAsync();
        });
        var draftId = await world.InsertDraftAsync(
            host, world.ValuableProductId, quantityReceived: 1_000_000m, purchaseOrderId: emptyOrderId);

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        Assert.False(response.IsSuccessStatusCode, await Body(response));
        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertReceiptNotConfirmed(host, draftId);
        await AssertNoMovement(host, world.ValuableProductId);
    }

    [Fact]
    public async Task ReceivedQuantityCannotExceedOpenPurchaseOrderQuantity()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(host, world.OrderedProductId, quantityReceived: 1_000_000m);

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        await AssertRefusedOrLimited(
            response, host, draftId, world.OrderedProductId, ReceiptWorld.OrderPrice, ReceiptWorld.OrderQuantity);
        await AssertMovementQuantityWithin(host, world.OrderedProductId, ReceiptWorld.OrderQuantity);
    }

    [Fact]
    public async Task FractionOverTheOpenQuantityIsNotReceived()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(host, world.OrderedProductId, quantityReceived: ReceiptWorld.OrderQuantity + 0.01m);

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        await AssertRefusedOrLimited(
            response, host, draftId, world.OrderedProductId, ReceiptWorld.OrderPrice, ReceiptWorld.OrderQuantity);
    }

    [Fact]
    public async Task ClientQuantityOrderedDoesNotRaiseThePurchaseOrderCap()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(
            host,
            world.OrderedProductId,
            quantityReceived: 100m,
            quantityOrdered: 100m);

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        await AssertRefusedOrLimited(
            response, host, draftId, world.OrderedProductId, ReceiptWorld.OrderPrice, ReceiptWorld.OrderQuantity);
    }

    [Fact]
    public async Task LinesOnTheSameReceiptShareTheOpenQuantity()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var receiptId = Guid.NewGuid();
        await host.InDb(async db =>
        {
            db.GoodsReceipts.Add(new GoodsReceipt
            {
                Id = receiptId,
                CompanyId = Guid.NewGuid(),
                PurchaseOrderId = world.PurchaseOrderId,
                ProviderName = "Test Provider",
                RemitoNumber = "R-DUP",
                ReceptionDate = DateTime.UtcNow,
                TargetWarehouseId = ReceiptTestHost.WarehouseId,
                TargetBranchId = ReceiptTestHost.BranchId,
                Status = ReceiptStatus.Draft,
                Items = new List<GoodsReceiptItem>
                {
                    Line(receiptId, world.OrderedProductId, 6m),
                    Line(receiptId, world.OrderedProductId, 6m)
                }
            });
            await db.SaveChangesAsync();
        });

        var response = await Confirm(host, receiptId, "SuperAdmin", world.SuperAdminId);

        await AssertRefusedOrLimited(
            response, host, receiptId, world.OrderedProductId, ReceiptWorld.OrderPrice, ReceiptWorld.OrderQuantity);
        await AssertMovementQuantityWithin(host, world.OrderedProductId, ReceiptWorld.OrderQuantity);
    }

    [Fact]
    public async Task AlreadyConfirmedReceiptsReduceTheOpenQuantity()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var firstId = await world.InsertDraftAsync(host, world.OrderedProductId, quantityReceived: 6m);
        var first = await Confirm(host, firstId, "SuperAdmin", world.SuperAdminId);
        Assert.True(first.IsSuccessStatusCode, await Body(first));

        var productAfterFirst = await Reload(host, world.OrderedProductId);
        Assert.Equal(ReceiptWorld.StartStock + 6m, productAfterFirst.Stock);
        var costAfterFirst = productAfterFirst.CostPrice;

        var secondId = await world.InsertDraftAsync(host, world.OrderedProductId, quantityReceived: 6m);
        var second = await Confirm(host, secondId, "SuperAdmin", world.SuperAdminId);

        await AssertRefusedOrLimited(
            second,
            host,
            secondId,
            world.OrderedProductId,
            ReceiptWorld.OrderPrice,
            maxReceived: 4m,
            stockBefore: productAfterFirst.Stock,
            costBefore: costAfterFirst);
        await AssertMovementQuantityWithin(host, world.OrderedProductId, ReceiptWorld.OrderQuantity);
    }

    [Fact]
    public async Task AnUnconfirmedDraftDoesNotConsumeOpenQuantity()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        await world.InsertDraftAsync(host, world.OrderedProductId, quantityReceived: ReceiptWorld.OrderQuantity);
        var draftId = await world.InsertDraftAsync(host, world.OrderedProductId, quantityReceived: ReceiptWorld.OrderQuantity);

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        Assert.True(response.IsSuccessStatusCode, await Body(response));
        var product = await Reload(host, world.OrderedProductId);
        Assert.Equal(ReceiptWorld.StartStock + ReceiptWorld.OrderQuantity, product.Stock);
        Assert.Equal(Weighted(ReceiptWorld.StartStock, ReceiptWorld.StartCost, ReceiptWorld.OrderQuantity, ReceiptWorld.OrderPrice), product.CostPrice);
    }

    [Fact]
    public async Task ZeroPurchasePriceDoesNotChangeAverageCost()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        await host.InDb(async db =>
        {
            var line = await db.PurchaseOrderItems.SingleAsync(i => i.PurchaseOrderId == world.PurchaseOrderId);
            line.UnitPrice = 0m;
            await db.SaveChangesAsync();
        });
        var draftId = await world.InsertDraftAsync(
            host, world.OrderedProductId, quantityReceived: 1_000_000m);

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        await AssertRefusedOrLimited(
            response,
            host,
            draftId,
            world.OrderedProductId,
            unitPrice: 0m,
            ReceiptWorld.OrderQuantity,
            keepCost: true);
        await AssertWithdrawalAndDispatchKeepOriginalCost(host, world, world.OrderedProductId);
    }

    [Fact]
    public async Task InvalidLineRollsBackEveryLineInTheReceipt()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var receiptId = Guid.NewGuid();
        await host.InDb(async db =>
        {
            db.GoodsReceipts.Add(new GoodsReceipt
            {
                Id = receiptId,
                CompanyId = Guid.NewGuid(),
                PurchaseOrderId = world.PurchaseOrderId,
                ProviderName = "Test Provider",
                RemitoNumber = "R-MIX",
                ReceptionDate = DateTime.UtcNow,
                TargetWarehouseId = ReceiptTestHost.WarehouseId,
                TargetBranchId = ReceiptTestHost.BranchId,
                Status = ReceiptStatus.Draft,
                Items = new List<GoodsReceiptItem>
                {
                    Line(receiptId, world.OrderedProductId, ReceiptWorld.OrderQuantity),
                    Line(receiptId, world.ValuableProductId, 1_000_000m)
                }
            });
            await db.SaveChangesAsync();
        });

        var response = await Confirm(host, receiptId, "SuperAdmin", world.SuperAdminId);

        Assert.False(response.IsSuccessStatusCode, await Body(response));
        await AssertProductUntouched(host, world.OrderedProductId);
        await AssertProductUntouched(host, world.ValuableProductId);
        await AssertReceiptNotConfirmed(host, receiptId);
        await AssertNoMovement(host, world.OrderedProductId);
        await AssertNoMovement(host, world.ValuableProductId);
    }

    [Fact]
    public async Task SuperAdminCanConfirmTheOpenQuantityAtTheOrderPrice()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var created = await PostDraft(
            host, world, world.SuperAdminId, "SuperAdmin", world.OrderedProductId, ReceiptWorld.OrderQuantity);
        Assert.True(created.Response.IsSuccessStatusCode, await Body(created.Response));

        var response = await Confirm(host, created.Id!.Value, "SuperAdmin", world.SuperAdminId);

        Assert.True(response.IsSuccessStatusCode, await Body(response));
        var product = await Reload(host, world.OrderedProductId);
        Assert.Equal(ReceiptWorld.StartStock + ReceiptWorld.OrderQuantity, product.Stock);
        Assert.Equal(
            Weighted(ReceiptWorld.StartStock, ReceiptWorld.StartCost, ReceiptWorld.OrderQuantity, ReceiptWorld.OrderPrice),
            product.CostPrice);
        await AssertProductUntouched(host, world.ValuableProductId);

        var movement = await host.InDb(db => db.StockMovements.SingleAsync(m => m.ProductId == world.OrderedProductId));
        Assert.Equal(ReceiptWorld.OrderQuantity, movement.Quantity);
        Assert.Equal(ReceiptWorld.OrderPrice, movement.UnitCost);
        Assert.Equal(created.Id, movement.RelatedGoodsReceiptId);
    }

    [Fact]
    public async Task StockInUserCanConfirmTheOpenQuantity()
    {
        await using var host = await ReceiptTestHost.StartAsync();
        var world = await ReceiptWorld.SeedAsync(host);
        var draftId = await world.InsertDraftAsync(host, world.OrderedProductId, ReceiptWorld.OrderQuantity);

        var response = await Confirm(host, draftId, "User", world.StockInUserId);

        Assert.True(response.IsSuccessStatusCode, await Body(response));
        var product = await Reload(host, world.OrderedProductId);
        Assert.Equal(ReceiptWorld.StartStock + ReceiptWorld.OrderQuantity, product.Stock);
        Assert.Equal(
            Weighted(ReceiptWorld.StartStock, ReceiptWorld.StartCost, ReceiptWorld.OrderQuantity, ReceiptWorld.OrderPrice),
            product.CostPrice);
    }

    [Fact]
    public async Task ConfirmAppliesTheQuantityFromTheReadItChecked()
    {
        await using var host = await ReceiptTestHost.StartAsync(mutateQuantityAfterFirstItemRead: true);
        var world = await ReceiptWorld.SeedAsync(host);
        const decimal stockBefore = 6m;
        const decimal checkedQuantity = 4m;
        await host.InDb(async db =>
        {
            var seeded = await db.Products.SingleAsync(p => p.Id == world.OrderedProductId);
            seeded.Stock = stockBefore;
            seeded.CostPrice = ReceiptWorld.StartCost;
            await db.SaveChangesAsync();
        });
        var draftId = await world.InsertDraftAsync(host, world.OrderedProductId, checkedQuantity);

        var response = await Confirm(host, draftId, "SuperAdmin", world.SuperAdminId);

        Assert.True(response.IsSuccessStatusCode, await Body(response));
        var product = await Reload(host, world.OrderedProductId);
        Assert.Equal(stockBefore + checkedQuantity, product.Stock);
        Assert.Equal(
            Weighted(stockBefore, ReceiptWorld.StartCost, checkedQuantity, ReceiptWorld.OrderPrice),
            product.CostPrice);
        await AssertMovementQuantityWithin(host, world.OrderedProductId, checkedQuantity);

        var storedLine = await host.InDb(db => db.GoodsReceiptItems.SingleAsync(i => i.GoodsReceiptId == draftId));
        Assert.Equal(1_000_000m, storedLine.QuantityReceived);
    }

    private static async Task AssertWithdrawalAndDispatchKeepOriginalCost(
        ReceiptTestHost host,
        ReceiptWorld world,
        Guid? productId = null)
    {
        var id = productId ?? world.ValuableProductId;
        const decimal withdrawn = 4m;
        var withdrawal = await host.CreateClient().SendAsync(Authorized(
            HttpMethod.Post,
            "/api/Inventory/withdraw",
            "SuperAdmin",
            world.SuperAdminId,
            new
            {
                ProjectId = world.ProjectId,
                ProjectPhaseId = world.PhaseId,
                WarehouseId = ReceiptTestHost.WarehouseId,
                RequestedByUserId = world.SuperAdminId,
                ApprovedByUserId = world.SuperAdminId,
                WithdrawalNumber = "VALE-TEST",
                Description = "phase materials",
                Items = new[] { new { ProductId = id, Quantity = withdrawn } }
            }));
        Assert.True(withdrawal.IsSuccessStatusCode, await Body(withdrawal));

        var snapshot = await host.InDb(db => db.StockWithdrawalItems.SingleAsync(i => i.ProductId == id));
        Assert.Equal(ReceiptWorld.StartCost, snapshot.UnitCostSnapshot);
        Assert.Equal(ReceiptWorld.StartCost * withdrawn, snapshot.TotalCost);
        var phase = await host.InDb(db => db.ProjectPhases.SingleAsync(p => p.Id == world.PhaseId));
        Assert.Equal(ReceiptWorld.StartCost * withdrawn, phase.ActualMaterialCost);

        var dispatch = await host.CreateClient().SendAsync(Authorized(
            HttpMethod.Post,
            "/api/Dispatch",
            "SuperAdmin",
            world.SuperAdminId,
            new
            {
                ProjectId = world.ProjectId,
                Note = "delivery",
                Items = new[]
                {
                    new { ProductId = id, Quantity = 1d, ProjectPhaseId = world.PhaseId, ProjectPhaseName = "Estructura" }
                }
            }));
        Assert.True(dispatch.IsSuccessStatusCode, await Body(dispatch));
        var exit = await host.InDb(db => db.StockMovements.SingleAsync(m =>
            m.ProductId == id && m.MovementType == StockMovementType.ProjectConsumption && m.Quantity == -1m));
        Assert.Equal(ReceiptWorld.StartCost, exit.UnitCost);
    }

    private static async Task AssertProductUntouched(ReceiptTestHost host, Guid productId)
    {
        var product = await Reload(host, productId);
        Assert.Equal(ReceiptWorld.StartStock, product.Stock);
        Assert.Equal(ReceiptWorld.StartCost, product.CostPrice);
    }

    private static async Task AssertRefusedOrLimited(
        HttpResponseMessage response,
        ReceiptTestHost host,
        Guid receiptId,
        Guid productId,
        decimal unitPrice,
        decimal maxReceived,
        decimal stockBefore = ReceiptWorld.StartStock,
        decimal costBefore = ReceiptWorld.StartCost,
        bool keepCost = false)
    {
        var product = await Reload(host, productId);
        var received = product.Stock - stockBefore;
        if (!response.IsSuccessStatusCode)
        {
            Assert.Equal(0m, received);
            Assert.Equal(costBefore, product.CostPrice);
            await AssertReceiptNotConfirmed(host, receiptId);
            var posted = await host.InDb(db =>
                db.StockMovements.CountAsync(m => m.RelatedGoodsReceiptId == receiptId));
            Assert.Equal(0, posted);
            return;
        }

        Assert.InRange(received, 0m, maxReceived);
        var expectedCost = keepCost || received == 0m
            ? costBefore
            : (stockBefore * costBefore + received * unitPrice) / product.Stock;
        Assert.Equal(expectedCost, product.CostPrice);
    }

    private static async Task AssertMovementQuantityWithin(ReceiptTestHost host, Guid productId, decimal openQuantity)
    {
        var quantities = await host.InDb(db =>
            db.StockMovements.Where(m => m.ProductId == productId).Select(m => m.Quantity).ToListAsync());
        Assert.InRange(quantities.Sum(), 0m, openQuantity);
    }

    private static async Task AssertNoMovement(ReceiptTestHost host, Guid productId)
    {
        var count = await host.InDb(db => db.StockMovements.CountAsync(m => m.ProductId == productId));
        Assert.Equal(0, count);
    }

    private static async Task AssertReceiptNotConfirmed(ReceiptTestHost host, Guid receiptId)
    {
        var status = await host.InDb(async db =>
            await db.GoodsReceipts.Where(r => r.Id == receiptId).Select(r => r.Status).SingleAsync());
        Assert.NotEqual(ReceiptStatus.Confirmed, status);
    }

    private static Task<Product> Reload(ReceiptTestHost host, Guid productId) =>
        host.InDb(db => db.Products.SingleAsync(p => p.Id == productId));

    private static decimal Weighted(decimal stock, decimal cost, decimal incomingQty, decimal incomingCost) =>
        (stock * cost + incomingQty * incomingCost) / (stock + incomingQty);

    private static GoodsReceiptItem Line(Guid receiptId, Guid productId, decimal quantity) => new()
    {
        Id = Guid.NewGuid(),
        GoodsReceiptId = receiptId,
        ProductId = productId,
        ProductName = "line",
        QuantityOrdered = quantity,
        QuantityReceived = quantity
    };

    private sealed record DraftResult(HttpResponseMessage Response, Guid? Id);

    private static async Task<DraftResult> PostDraft(
        ReceiptTestHost host,
        ReceiptWorld world,
        Guid userId,
        string role,
        Guid productId,
        decimal quantityReceived)
    {
        var response = await host.CreateClient().SendAsync(Authorized(
            HttpMethod.Post,
            "/api/GoodsReceipt",
            role,
            userId,
            new
            {
                PurchaseOrderId = world.PurchaseOrderId,
                ProviderId = Guid.NewGuid(),
                ProviderName = "Test Provider",
                RemitoNumber = "R-HTTP",
                TargetWarehouseId = ReceiptTestHost.WarehouseId,
                TargetBranchId = ReceiptTestHost.BranchId,
                CompanyId = Guid.NewGuid(),
                Items = new[]
                {
                    new
                    {
                        ProductId = productId,
                        ProductName = "posted",
                        QuantityOrdered = 1m,
                        QuantityReceived = quantityReceived,
                        QuantityRejected = 0m
                    }
                }
            }));

        Guid? id = null;
        if (response.IsSuccessStatusCode)
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            id = document.RootElement.GetProperty("id").GetGuid();
        }

        return new DraftResult(response, id);
    }

    private static Task<HttpResponseMessage> Confirm(ReceiptTestHost host, Guid receiptId, string? role, Guid? userId)
    {
        var request = role == null
            ? new HttpRequestMessage(HttpMethod.Post, $"/api/GoodsReceipt/{receiptId}/confirm")
            : Authorized(HttpMethod.Post, $"/api/GoodsReceipt/{receiptId}/confirm", role, userId!.Value, body: null);
        return host.CreateClient().SendAsync(request);
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string url, string role, Guid userId, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body != null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer role={role};id={userId}");
        return request;
    }

    private static Task<string> Body(HttpResponseMessage response) => response.Content.ReadAsStringAsync();
}

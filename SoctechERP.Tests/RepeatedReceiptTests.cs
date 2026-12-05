using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Xunit;

namespace SoctechERP.Tests;

[Collection("receipt-race")]
public sealed class RepeatedReceiptTests
{
    private readonly ReceiptRaceFixture _fixture;

    public RepeatedReceiptTests(ReceiptRaceFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Overlapping_anonymous_purchase_order_receives_apply_the_delivery_once()
    {
        var seeded = await SeedProductAsync(stock: 10m, cost: 10m);
        var orderId = await SeedPurchaseOrderAsync(seeded, quantity: 10d, unitPrice: 30m);

        var outcome = await OverlapAsync(async client =>
        {
            var response = await client.PutAsync($"/api/PurchaseOrders/{orderId}/receive", content: null);
            return await DescribeAsync(response);
        }, anonymous: true);

        var observed = await ObserveAsync(seeded.ProductId, orderId);

        Assert.True(observed.MovementCount == 1 && observed.Stock == 20m && observed.CostPrice == 30m,
            "One pending purchase order received twice at the same time must add its quantity once. " +
            $"Observed stock {observed.Stock}, cost {observed.CostPrice}, movements {observed.MovementCount}, " +
            $"movement quantity {observed.MovementQuantity}. Responses: {outcome}");
    }

    [Fact]
    public async Task Overlapping_goods_receipt_confirms_apply_the_delivery_once_at_the_weighted_cost()
    {
        var seeded = await SeedProductAsync(stock: 10m, cost: 10m);
        var receiptId = await SeedDraftReceiptAsync(seeded, quantity: 10m, unitPrice: 30m);

        var outcome = await OverlapAsync(async client =>
        {
            var response = await client.PostAsync($"/api/GoodsReceipt/{receiptId}/confirm", content: null);
            return await DescribeAsync(response);
        }, anonymous: false);

        var observed = await ObserveAsync(seeded.ProductId, receiptId: receiptId);

        // Single application: ((10 * 10) + (10 * 30)) / 20 = 20, on-hand 20.
        Assert.True(observed.MovementCount == 1 && observed.Stock == 20m && observed.CostPrice == 20m,
            "One draft goods receipt confirmed twice at the same time must move stock once and " +
            "recompute average cost from that single receipt. " +
            $"Observed stock {observed.Stock}, cost {observed.CostPrice}, movements {observed.MovementCount}, " +
            $"movement quantity {observed.MovementQuantity}. Responses: {outcome}");
    }

    [Fact]
    public async Task Overlapping_distinct_goods_receipts_keep_both_quantities_and_the_combined_average()
    {
        var seeded = await SeedProductAsync(stock: 10m, cost: 10m);
        var first = await SeedDraftReceiptAsync(seeded, quantity: 10m, unitPrice: 30m, remito: "R-A");
        var second = await SeedDraftReceiptAsync(seeded, quantity: 10m, unitPrice: 50m, remito: "R-B");

        var outcome = await OverlapAsync(
            client => ConfirmAsync(client, first),
            client => ConfirmAsync(client, second),
            anonymous: false);

        var observed = await ObserveAsync(seeded.ProductId);

        // Both receipts: (10*10 + 10*30 + 10*50) / 30 = 30, on-hand 30.
        Assert.True(observed.MovementCount == 2 && observed.Stock == 30m && observed.CostPrice == 30m && observed.MovementQuantity == 20m,
            "Two different receipts for one product must both increase on-hand and both enter the average cost. " +
            $"Observed stock {observed.Stock}, cost {observed.CostPrice}, movements {observed.MovementCount}, " +
            $"movement quantity {observed.MovementQuantity}. Responses: {outcome}");
    }

    [Fact]
    public async Task Overlapping_distinct_purchase_order_receives_keep_both_quantities()
    {
        var seeded = await SeedProductAsync(stock: 10m, cost: 10m);
        var first = await SeedPurchaseOrderAsync(seeded, quantity: 10d, unitPrice: 30m, number: "OC-A");
        var second = await SeedPurchaseOrderAsync(seeded, quantity: 4d, unitPrice: 8m, number: "OC-B");

        var outcome = await OverlapAsync(
            client => ReceiveAsync(client, first),
            client => ReceiveAsync(client, second),
            anonymous: true);

        var observed = await ObserveAsync(seeded.ProductId);

        Assert.True(observed.MovementCount == 2 && observed.Stock == 24m && observed.MovementQuantity == 14m,
            "Two different purchase orders received at the same time must both increase on-hand. " +
            $"Observed stock {observed.Stock}, cost {observed.CostPrice}, movements {observed.MovementCount}, " +
            $"movement quantity {observed.MovementQuantity}. Responses: {outcome}");
    }

    [Fact]
    public async Task Purchase_order_receive_after_the_first_commit_does_not_apply_again()
    {
        var seeded = await SeedProductAsync(stock: 5m, cost: 4m);
        var orderId = await SeedPurchaseOrderAsync(seeded, quantity: 2d, unitPrice: 9m);

        using var client = _fixture.CreateAnonymousClient();
        var first = await client.PutAsync($"/api/PurchaseOrders/{orderId}/receive", content: null);
        var second = await client.PutAsync($"/api/PurchaseOrders/{orderId}/receive", content: null);
        var observed = await ObserveAsync(seeded.ProductId, orderId);

        Assert.True(first.IsSuccessStatusCode, await DescribeAsync(first));
        Assert.False(second.IsSuccessStatusCode, await DescribeAsync(second));
        Assert.Equal(1, observed.MovementCount);
        Assert.Equal(7m, observed.Stock);
        Assert.Equal(9m, observed.CostPrice);
    }

    private async Task<string> OverlapAsync(Func<HttpClient, Task<string>> call, bool anonymous)
    {
        return await OverlapAsync(call, call, anonymous);
    }

    private async Task<string> OverlapAsync(
        Func<HttpClient, Task<string>> first,
        Func<HttpClient, Task<string>> second,
        bool anonymous)
    {
        _fixture.Gate.Arm(expectedWriters: 2);
        try
        {
            using var left = anonymous ? _fixture.CreateAnonymousClient() : _fixture.CreateViewerClient();
            using var right = anonymous ? _fixture.CreateAnonymousClient() : _fixture.CreateViewerClient();
            var leftTask = first(left);
            var rightTask = second(right);
            await Task.WhenAll(leftTask, rightTask);
            return $"[{await leftTask}] [{await rightTask}]";
        }
        finally
        {
            _fixture.Gate.Disarm();
        }
    }

    private static async Task<string> ConfirmAsync(HttpClient client, Guid receiptId)
    {
        var response = await client.PostAsync($"/api/GoodsReceipt/{receiptId}/confirm", content: null);
        return await DescribeAsync(response);
    }

    private static async Task<string> ReceiveAsync(HttpClient client, Guid orderId)
    {
        var response = await client.PutAsync($"/api/PurchaseOrders/{orderId}/receive", content: null);
        return await DescribeAsync(response);
    }

    private static async Task<string> DescribeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        if (body.Length > 300)
            body = body[..300];
        return $"{(int)response.StatusCode} {body}";
    }

    private async Task<SeededProduct> SeedProductAsync(decimal stock, decimal cost)
    {
        await using var db = _fixture.CreateContext();
        var warehouse = await db.Warehouses.OrderBy(w => w.Name).FirstAsync();
        var branch = await db.Branches.FirstAsync(b => b.Id == warehouse.BranchId);
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "Obra race " + Guid.NewGuid().ToString("N")[..8],
            CreatedAt = DateTime.UtcNow
        };
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Cemento " + Guid.NewGuid().ToString("N")[..8],
            Sku = "SKU-" + Guid.NewGuid().ToString("N")[..12],
            Stock = stock,
            CostPrice = cost,
            UnitPrice = cost,
            IsActive = true
        };
        db.Projects.Add(project);
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return new SeededProduct(product.Id, project.Id, warehouse.Id, branch.Id, stock, cost);
    }

    private async Task<Guid> SeedPurchaseOrderAsync(SeededProduct seeded, double quantity, decimal unitPrice, string? number = null)
    {
        await using var db = _fixture.CreateContext();
        var order = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            OrderNumber = number ?? ("OC-" + Guid.NewGuid().ToString("N")[..8]),
            ProviderId = Guid.NewGuid(),
            ProjectId = seeded.ProjectId,
            Status = "Pending",
            Date = DateTime.UtcNow,
            TotalAmount = unitPrice * (decimal)quantity,
            Items = new List<PurchaseOrderItem>
            {
                new()
                {
                    ProductId = seeded.ProductId,
                    Quantity = quantity,
                    UnitPrice = unitPrice
                }
            }
        };
        db.PurchaseOrders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private async Task<Guid> SeedDraftReceiptAsync(
        SeededProduct seeded, decimal quantity, decimal unitPrice, string? remito = null)
    {
        var orderId = await SeedPurchaseOrderAsync(seeded, (double)quantity, unitPrice);
        await using var db = _fixture.CreateContext();
        var receipt = new GoodsReceipt
        {
            Id = Guid.NewGuid(),
            CompanyId = Guid.NewGuid(),
            PurchaseOrderId = orderId,
            ProviderId = Guid.NewGuid(),
            ProviderName = "Proveedor",
            RemitoNumber = remito ?? ("R-" + Guid.NewGuid().ToString("N")[..8]),
            ReceptionDate = DateTime.UtcNow,
            TargetWarehouseId = seeded.WarehouseId,
            TargetBranchId = seeded.BranchId,
            Status = ReceiptStatus.Draft,
            Items = new List<GoodsReceiptItem>
            {
                new()
                {
                    ProductId = seeded.ProductId,
                    ProductName = "item",
                    QuantityOrdered = quantity,
                    QuantityReceived = quantity
                }
            }
        };
        db.GoodsReceipts.Add(receipt);
        await db.SaveChangesAsync();
        return receipt.Id;
    }

    private async Task<ObservedStock> ObserveAsync(Guid productId, Guid? orderId = null, Guid? receiptId = null)
    {
        await using var db = _fixture.CreateContext();
        var product = await db.Products.SingleAsync(p => p.Id == productId);
        var movements = db.StockMovements.Where(m => m.ProductId == productId);
        if (receiptId.HasValue)
            movements = movements.Where(m => m.RelatedGoodsReceiptId == receiptId);
        var rows = await movements.ToListAsync();
        var order = orderId.HasValue
            ? await db.PurchaseOrders.SingleAsync(o => o.Id == orderId)
            : null;
        var receipt = receiptId.HasValue
            ? await db.GoodsReceipts.SingleAsync(r => r.Id == receiptId)
            : null;
        return new ObservedStock(
            product.Stock,
            product.CostPrice,
            rows.Count,
            rows.Sum(m => m.Quantity),
            order?.Status,
            receipt?.Status.ToString());
    }

    private sealed record SeededProduct(
        Guid ProductId, Guid ProjectId, Guid WarehouseId, Guid BranchId, decimal Stock, decimal Cost);

    private sealed record ObservedStock(
        decimal Stock,
        decimal CostPrice,
        int MovementCount,
        decimal MovementQuantity,
        string? OrderStatus,
        string? ReceiptStatus);
}

[CollectionDefinition("receipt-race", DisableParallelization = true)]
public sealed class ReceiptRaceCollection : ICollectionFixture<ReceiptRaceFixture>
{
}

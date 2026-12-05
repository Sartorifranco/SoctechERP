using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;

namespace SoctechERP.API.Tests;

/// <summary>
/// Historical project spend must stay tied to the unit cost stored on each
/// consumption movement. A later change to the product's current cost — including
/// one made by receiving a purchase order with no token — must not rewrite it.
/// These tests fail while the project-cost report prices movements at Product.CostPrice.
/// </summary>
public class HistoricalProjectCostReportTests
{
    [Fact]
    public async Task Receive_without_a_token_does_not_rewrite_an_earlier_consumption()
    {
        await using var api = await ErpApi.Start();

        var productId = await api.CreateProduct(costPrice: 10m, stock: 100m, sku: "CEM-EARLY");
        var projectId = await api.CreateProject("Obra Norte");

        await api.Dispatch(projectId, productId, quantity: 4);
        await api.Receive(productId, unitPrice: 25m, quantity: 1);

        Assert.Equal(25m, await api.ProductCost(productId));
        Assert.Equal(new[] { 10m }, await api.ConsumptionUnitCosts(projectId, productId));

        // 4 units left stock at 10. The later receipt may replace the current cost,
        // and must not reprice that consumption to 25.
        Assert.Equal(40m, await api.ReportTotal(projectId));
        Assert.Equal(40m, await api.ReportSubTotalSum(projectId));
    }

    [Fact]
    public async Task Receive_without_a_token_keeps_each_stored_movement_cost()
    {
        await using var api = await ErpApi.Start();

        var productId = await api.CreateProduct(costPrice: 10m, stock: 100m, sku: "CEM-MIXED");
        var projectId = await api.CreateProject("Obra Sur");

        await api.Dispatch(projectId, productId, quantity: 4);
        await api.Receive(productId, unitPrice: 25m, quantity: 1);
        await api.Dispatch(projectId, productId, quantity: 6);
        await api.Receive(productId, unitPrice: 80m, quantity: 1);

        Assert.Equal(80m, await api.ProductCost(productId));
        Assert.Equal(new[] { 10m, 25m }, await api.ConsumptionUnitCosts(projectId, productId));

        // 4 * 10 + 6 * 25 = 190. Quantity times the latest cost (10 * 80) is the bug,
        // and so is pricing the whole group at only the first stored cost.
        Assert.Equal(190m, await api.ReportTotal(projectId));
        Assert.Equal(190m, await api.ReportSubTotalSum(projectId));
    }

    [Fact]
    public async Task Confirmed_goods_receipt_updates_on_hand_cost_without_rewriting_history()
    {
        await using var api = await ErpApi.Start();

        var productId = await api.CreateProduct(costPrice: 10m, stock: 100m, sku: "CEM-PPP");
        var projectId = await api.CreateProject("Obra Este");
        await api.Dispatch(projectId, productId, quantity: 4);

        var receiptId = await api.SeedDraftReceipt(productId, unitPrice: 40m, quantityReceived: 10m);
        await api.ConfirmReceipt(receiptId);

        var cost = await api.ProductCost(productId);
        Assert.NotEqual(10m, cost);
        Assert.Equal(new[] { 10m }, await api.ConsumptionUnitCosts(projectId, productId));

        // The four units already consumed stay at 10, even though the weighted
        // on-hand cost moved when the receipt was confirmed.
        Assert.Equal(40m, await api.ReportTotal(projectId));
        Assert.Equal(40m, await api.ReportSubTotalSum(projectId));
    }
}

internal sealed class ErpApi : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _databasePath;

    private ErpApi(WebApplication app, HttpClient client, string databasePath)
    {
        _app = app;
        _databasePath = databasePath;
        Client = client;
    }

    public HttpClient Client { get; }

    public static async Task<ErpApi> Start()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"soctech-cost-{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite($"Data Source={databasePath}"));

        // Same shape as Program.cs: authentication is registered and the pipeline
        // calls UseAuthorization, and there is no fallback policy. Endpoints without
        // [Authorize] therefore stay anonymous, which is how receive and the report ship.
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(ReportsController).Assembly)
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(
                    new System.Text.Json.Serialization.JsonStringEnumConverter());
            });
        builder.Services.AddScoped<LogisticsService>();

        var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        return new ErpApi(app, client, databasePath);
    }

    public async Task<Guid> CreateProduct(decimal costPrice, decimal stock, string sku)
    {
        var response = await Client.PostAsJsonAsync("/api/Products", new
        {
            name = "Cemento",
            sku,
            costPrice,
            stock,
            unitPrice = costPrice + 5m
        });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return body.GetProperty("id").GetGuid();
    }

    public async Task<Guid> CreateProject(string name)
    {
        var response = await Client.PostAsJsonAsync("/api/Projects", new { name });
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, json);
        return JsonDocument.Parse(json).RootElement.GetProperty("id").GetGuid();
    }

    public async Task Dispatch(Guid projectId, Guid productId, double quantity)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Dispatch")
        {
            Content = JsonContent.Create(new
            {
                projectId,
                note = "consumo de obra",
                items = new[] { new { productId, quantity } }
            })
        };
        Assert.Null(request.Headers.Authorization);
        var response = await Client.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    public async Task Receive(Guid productId, decimal unitPrice, double quantity)
    {
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/PurchaseOrders")
        {
            Content = JsonContent.Create(new
            {
                providerId = Guid.NewGuid(),
                items = new[]
                {
                    new { productId, quantity, unitPrice }
                }
            })
        };
        Assert.Null(create.Headers.Authorization);
        var created = await Client.SendAsync(create);
        var createdJson = await created.Content.ReadAsStringAsync();
        Assert.True(created.StatusCode == HttpStatusCode.Created, createdJson);
        var orderId = JsonDocument.Parse(createdJson).RootElement.GetProperty("id").GetGuid();

        using var receive = new HttpRequestMessage(HttpMethod.Put, $"/api/PurchaseOrders/{orderId}/receive");
        Assert.Null(receive.Headers.Authorization);
        var response = await Client.SendAsync(receive);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    public async Task<Guid> SeedDraftReceipt(Guid productId, decimal unitPrice, decimal quantityReceived)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var warehouseId = Guid.Parse("DDDDDDDD-DDDD-DDDD-DDDD-DDDDDDDDDDDD");
        var order = new PurchaseOrder
        {
            ProviderId = Guid.NewGuid(),
            Status = "Pending",
            OrderNumber = "OC-PPP",
            Items = new List<PurchaseOrderItem>
            {
                new()
                {
                    ProductId = productId,
                    Quantity = (double)quantityReceived,
                    UnitPrice = unitPrice
                }
            }
        };
        db.PurchaseOrders.Add(order);
        var receipt = new GoodsReceipt
        {
            PurchaseOrderId = order.Id,
            ProviderId = order.ProviderId,
            RemitoNumber = "R-PPP-1",
            TargetWarehouseId = warehouseId,
            TargetBranchId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            Status = ReceiptStatus.Draft,
            Items = new List<GoodsReceiptItem>
            {
                new()
                {
                    ProductId = productId,
                    ProductName = "Cemento",
                    QuantityOrdered = quantityReceived,
                    QuantityReceived = quantityReceived
                }
            }
        };
        db.GoodsReceipts.Add(receipt);
        await db.SaveChangesAsync();
        return receipt.Id;
    }

    public async Task ConfirmReceipt(Guid receiptId)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var logistics = scope.ServiceProvider.GetRequiredService<LogisticsService>();
        await logistics.ConfirmReceiptAsync(receiptId);
    }

    public async Task<decimal> ProductCost(Guid productId)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Products.AsNoTracking()
            .Where(p => p.Id == productId)
            .Select(p => p.CostPrice)
            .SingleAsync();
    }

    public async Task<decimal[]> ConsumptionUnitCosts(Guid projectId, Guid productId)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var costs = await db.StockMovements.AsNoTracking()
            .Where(m => m.ProjectId == projectId
                        && m.ProductId == productId
                        && m.MovementType == StockMovementType.ProjectConsumption)
            .Select(m => m.UnitCost)
            .ToListAsync();
        return costs.OrderBy(cost => cost).ToArray();
    }

    public async Task<decimal> ReportTotal(Guid projectId)
    {
        var report = await GetReport(projectId);
        return DecimalProperty(report, "totalSpent", "TotalSpent");
    }

    public async Task<decimal> ReportSubTotalSum(Guid projectId)
    {
        var report = await GetReport(projectId);
        if (!TryProperty(report, "items", "Items", out var items))
            throw new InvalidOperationException("Project cost report has no items.");

        decimal sum = 0;
        foreach (var item in items.EnumerateArray())
            sum += DecimalProperty(item, "subTotal", "SubTotal");
        return sum;
    }

    private async Task<JsonElement> GetReport(Guid projectId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/Reports/project-costs/{projectId}");
        Assert.Null(request.Headers.Authorization);
        var response = await Client.SendAsync(request);
        var json = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, json);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static decimal DecimalProperty(JsonElement element, string camel, string pascal)
    {
        if (!TryProperty(element, camel, pascal, out var value))
            throw new InvalidOperationException($"Missing {camel} in {element}");
        return value.GetDecimal();
    }

    private static bool TryProperty(JsonElement element, string camel, string pascal, out JsonElement value)
    {
        if (element.TryGetProperty(camel, out value)) return true;
        if (element.TryGetProperty(pascal, out value)) return true;
        value = default;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            if (File.Exists(_databasePath)) File.Delete(_databasePath);
        }
        catch (IOException)
        {
            // The host may still be releasing the file. The next run uses a new path.
        }
    }
}

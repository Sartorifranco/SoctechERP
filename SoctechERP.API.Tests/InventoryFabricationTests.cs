using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Product creation must ignore the on-hand quantity in the request and store zero.
/// These tests fail while PostProduct persists client-supplied stock, because that
/// balance can be dispatched and counted as project consumption.
/// </summary>
public sealed class InventoryFabricationTests : IClassFixture<ErpAppFactory>, IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ErpAppFactory _factory;
    private readonly HttpClient _client;

    public InventoryFabricationTests(ErpAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public async Task InitializeAsync() => await _factory.ResetDatabaseAsync();

    public Task DisposeAsync()
    {
        _client.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AnonymousProductCreate_WithClientStockAndCost_CannotBeIssuedAsOnHandGoods()
    {
        var sku = "FAB-" + Guid.NewGuid().ToString("N");
        const decimal clientStock = 10000m;
        const decimal costPrice = 250.75m;
        const decimal issuedQuantity = 25.5m;

        var create = await _client.PostAsJsonAsync("/api/Products", new
        {
            name = "Cemento nunca recibido",
            sku,
            description = "posted without a goods receipt",
            costPrice,
            unitPrice = 10m,
            stock = clientStock,
            isActive = true
        }, Json);

        var createBody = await create.Content.ReadAsStringAsync();
        Assert.True(create.StatusCode == HttpStatusCode.Created, createBody);

        var created = JsonSerializer.Deserialize<Product>(createBody, Json);
        Assert.NotNull(created);
        Assert.Equal(0m, created!.Stock);
        Assert.Equal(costPrice, created.CostPrice);

        var listed = await FindProductBySkuAsync(sku);
        Assert.Equal(0m, listed.Stock);

        var stored = await ReadProductAsync(sku);
        Assert.Equal(0m, stored.Stock);
        Assert.Equal(costPrice, stored.CostPrice);

        var projectId = await CreateProjectAsync();

        var dispatch = await _client.PostAsJsonAsync("/api/Dispatch", new
        {
            projectId,
            note = "issue fabricated stock",
            items = new[]
            {
                new
                {
                    productId = stored.Id,
                    quantity = issuedQuantity,
                    projectPhaseName = "Estructura"
                }
            }
        }, Json);

        var dispatchBody = await dispatch.Content.ReadAsStringAsync();
        Assert.True(dispatch.StatusCode == HttpStatusCode.BadRequest, dispatchBody);

        var afterDispatch = await ReadProductAsync(sku);
        Assert.Equal(0m, afterDispatch.Stock);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var consumptions = await db.StockMovements
                .Where(m => m.ProductId == stored.Id && m.MovementType == StockMovementType.ProjectConsumption)
                .ToListAsync();
            Assert.Empty(consumptions);
            var extendedCost = consumptions.Sum(m => Math.Abs(m.Quantity) * m.UnitCost);
            Assert.Equal(0m, extendedCost);
        }
    }

    [Theory]
    [InlineData("10000")]
    [InlineData("0.01")]
    [InlineData("-50")]
    public async Task AnonymousProductCreate_DiscardsAnyClientSuppliedStock(string clientStock)
    {
        var sku = "FAB-" + Guid.NewGuid().ToString("N");

        var create = await _client.PostAsJsonAsync("/api/Products", new
        {
            name = "Material",
            sku,
            costPrice = 15m,
            stock = decimal.Parse(clientStock, System.Globalization.CultureInfo.InvariantCulture),
            isActive = true
        }, Json);

        var createBody = await create.Content.ReadAsStringAsync();
        Assert.True(create.StatusCode == HttpStatusCode.Created, createBody);

        var created = JsonSerializer.Deserialize<Product>(createBody, Json);
        Assert.NotNull(created);
        Assert.Equal(0m, created!.Stock);

        var stored = await ReadProductAsync(sku);
        Assert.Equal(0m, stored.Stock);
    }

    [Fact]
    public async Task AnonymousProductCreate_WithoutStock_StoresZero()
    {
        var sku = "ZERO-" + Guid.NewGuid().ToString("N");

        var create = await _client.PostAsJsonAsync("/api/Products", new
        {
            name = "Arena",
            sku,
            costPrice = 8m,
            stock = 0m,
            isActive = true
        }, Json);

        var createBody = await create.Content.ReadAsStringAsync();
        Assert.True(create.StatusCode == HttpStatusCode.Created, createBody);

        var stored = await ReadProductAsync(sku);
        Assert.Equal(0m, stored.Stock);
    }

    private async Task<Guid> CreateProjectAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/Projects", new
        {
            name = "Obra Norte",
            address = "Sin domicilio"
        }, Json);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);
        var project = JsonSerializer.Deserialize<Project>(body, Json);
        Assert.NotNull(project);
        return project!.Id;
    }

    private async Task<Product> FindProductBySkuAsync(string sku)
    {
        var response = await _client.GetAsync("/api/Products");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        var products = JsonSerializer.Deserialize<List<Product>>(body, Json);
        Assert.NotNull(products);
        var match = products!.SingleOrDefault(p => p.Sku == sku);
        Assert.NotNull(match);
        return match!;
    }

    private async Task<Product> ReadProductAsync(string sku)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Products.SingleAsync(p => p.Sku == sku);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SoctechERP.API.Tests;

[CollectionDefinition("PurchaseOrderReceipt", DisableParallelization = true)]
public sealed class PurchaseOrderReceiptCollection : ICollectionFixture<ApiFactory>;

[Collection("PurchaseOrderReceipt")]
public sealed class PurchaseOrderReceiptTests
{
    private readonly ApiFactory _factory;

    public PurchaseOrderReceiptTests(ApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task AnonymousCreateAndZeroQuantityReceive_DoesNotOverwriteCost()
    {
        var product = await _factory.SeedProductAsync(10m, 8m, "Cemento");
        using var client = _factory.CreateAnonymousClient();

        var listed = await client.GetAsync("/api/Products");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);

        var ordersBefore = await _factory.PurchaseOrderCountAsync();
        var created = await PostOrderAsync(client, product.Id, quantity: 0, unitPrice: 123.45m);
        var received = created.IsSuccessStatusCode
            ? await ReceiveAsync(client, await ReadIdAsync(created))
            : created;

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.Equal(8m, after.CostPrice);
        Assert.Equal(10m, after.Stock);
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(product.Id));
        Assert.Equal(ordersBefore, await _factory.PurchaseOrderCountAsync());
        AssertRejected(created);
        AssertRejected(received);
    }

    [Fact]
    public async Task AnonymousReceiveOfSeededOrder_DoesNotOverwriteCostOrStock()
    {
        var product = await _factory.SeedProductAsync(10m, 8m, "Hierro");
        var orderId = await _factory.SeedPendingOrderAsync(product.Id, quantity: 0, unitPrice: 500m);
        using var client = _factory.CreateAnonymousClient();

        var received = await ReceiveAsync(client, orderId);

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.Equal(8m, after.CostPrice);
        Assert.Equal(10m, after.Stock);
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(product.Id));
        AssertRejected(received);
    }

    [Fact]
    public async Task AnonymousNegativeQuantity_DoesNotRemoveStock()
    {
        var product = await _factory.SeedProductAsync(10m, 8m, "Arena");
        var orderId = await _factory.SeedPendingOrderAsync(product.Id, quantity: -4, unitPrice: 8m);
        using var client = _factory.CreateAnonymousClient();

        var received = await ReceiveAsync(client, orderId);

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.Equal(10m, after.Stock);
        Assert.Equal(8m, after.CostPrice);
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(product.Id));
        AssertRejected(received);
    }

    [Fact]
    public async Task AnonymousPositiveQuantity_DoesNotAddStock()
    {
        var product = await _factory.SeedProductAsync(10m, 8m, "Cal");
        var orderId = await _factory.SeedPendingOrderAsync(product.Id, quantity: 6, unitPrice: 8m);
        using var client = _factory.CreateAnonymousClient();

        var received = await ReceiveAsync(client, orderId);

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.Equal(10m, after.Stock);
        Assert.Equal(8m, after.CostPrice);
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(product.Id));
        AssertRejected(received);
    }

    [Fact]
    public async Task JobCostReport_StaysOnOriginalCostWhenAnonymousReceiveIsRefused()
    {
        var product = await _factory.SeedProductAsync(10m, 8m, "Ladrillo");
        var projectId = await _factory.SeedProjectConsumptionAsync(product.Id, quantity: 2m);
        var orderId = await _factory.SeedPendingOrderAsync(product.Id, quantity: 0, unitPrice: 999m);
        using var client = _factory.CreateAnonymousClient();

        var received = await ReceiveAsync(client, orderId);
        var report = await client.GetAsync($"/api/Reports/project-costs/{projectId}");
        var body = await report.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.Equal(16m, ReadDecimal(body, "totalSpent"));
        Assert.Equal(8m, (await _factory.ReloadProductAsync(product.Id)).CostPrice);
        AssertRejected(received);
    }

    [Fact]
    public async Task AuthenticatedZeroQuantity_IsRejectedAndLeavesCost()
    {
        var product = await _factory.SeedProductAsync(10m, 8m, "Tornillo");
        using var client = _factory.CreateReceiverClient();

        var created = await PostOrderAsync(client, product.Id, quantity: 0, unitPrice: 77m);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var received = await ReceiveAsync(client, await ReadIdAsync(created));

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.Equal(8m, after.CostPrice);
        Assert.Equal(10m, after.Stock);
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(product.Id));
        Assert.True(
            (int)received.StatusCode is >= 400 and < 500,
            $"zero-quantity receive returned {(int)received.StatusCode}: {await received.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task AuthenticatedNegativeQuantity_IsRejectedAndLeavesStock()
    {
        var product = await _factory.SeedProductAsync(10m, 8m, "Clavo");
        using var client = _factory.CreateReceiverClient();

        var created = await PostOrderAsync(client, product.Id, quantity: -3, unitPrice: 8m);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var received = await ReceiveAsync(client, await ReadIdAsync(created));

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.Equal(10m, after.Stock);
        Assert.Equal(8m, after.CostPrice);
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(product.Id));
        Assert.True((int)received.StatusCode is >= 400 and < 500, $"status {(int)received.StatusCode}");
    }

    [Fact]
    public async Task AuthenticatedMixedLines_RejectsTheReceiptWhenAnyQuantityIsNotPositive()
    {
        var good = await _factory.SeedProductAsync(10m, 8m, "Bueno");
        var bad = await _factory.SeedProductAsync(10m, 8m, "Malo");
        using var client = _factory.CreateReceiverClient();

        var created = await PostOrderAsync(
            client,
            good.Id,
            quantity: 2,
            unitPrice: 12m,
            extraProductId: bad.Id,
            extraQuantity: -1,
            extraUnitPrice: 50m);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var received = await ReceiveAsync(client, await ReadIdAsync(created));

        var goodAfter = await _factory.ReloadProductAsync(good.Id);
        var badAfter = await _factory.ReloadProductAsync(bad.Id);
        Assert.Equal(10m, goodAfter.Stock);
        Assert.Equal(8m, goodAfter.CostPrice);
        Assert.Equal(10m, badAfter.Stock);
        Assert.Equal(8m, badAfter.CostPrice);
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(good.Id));
        Assert.Equal(0, await _factory.ReceiptMovementsAsync(bad.Id));
        Assert.True((int)received.StatusCode is >= 400 and < 500, $"status {(int)received.StatusCode}");
    }

    [Fact]
    public async Task AuthenticatedReceipt_UsesWeightedAverageAndAddsOnlyTheReceivedQuantity()
    {
        const decimal stock = 4m;
        const decimal cost = 10m;
        const decimal quantity = 1m;
        const decimal price = 20m;
        var expectedCost = ((stock * cost) + (quantity * price)) / (stock + quantity);

        var product = await _factory.SeedProductAsync(stock, cost, "Cable");
        using var client = _factory.CreateReceiverClient();

        var created = await PostOrderAsync(client, product.Id, quantity: (double)quantity, unitPrice: price);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var received = await ReceiveAsync(client, await ReadIdAsync(created));

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.True(received.IsSuccessStatusCode, await received.Content.ReadAsStringAsync());
        Assert.Equal(stock + quantity, after.Stock);
        Assert.Equal(expectedCost, after.CostPrice);
        Assert.Equal(1, await _factory.ReceiptMovementsAsync(product.Id));
    }

    [Fact]
    public async Task AuthenticatedReceipt_IgnoresNonPositivePrice()
    {
        var zeroPrice = await _factory.SeedProductAsync(4m, 10m, "Precio cero");
        var negativePrice = await _factory.SeedProductAsync(4m, 10m, "Precio negativo");
        using var client = _factory.CreateReceiverClient();

        await ReceiveCreatedAsync(client, zeroPrice.Id, quantity: 2, unitPrice: 0m);
        await ReceiveCreatedAsync(client, negativePrice.Id, quantity: 2, unitPrice: -5m);

        var zeroAfter = await _factory.ReloadProductAsync(zeroPrice.Id);
        var negativeAfter = await _factory.ReloadProductAsync(negativePrice.Id);
        Assert.Equal(6m, zeroAfter.Stock);
        Assert.Equal(10m, zeroAfter.CostPrice);
        Assert.Equal(6m, negativeAfter.Stock);
        Assert.Equal(10m, negativeAfter.CostPrice);
    }

    [Fact]
    public async Task AuthenticatedSecondReceive_DoesNotApplyTwice()
    {
        var product = await _factory.SeedProductAsync(10m, 5m, "Vidrio");
        using var client = _factory.CreateReceiverClient();

        var created = await PostOrderAsync(client, product.Id, quantity: 2, unitPrice: 5m);
        var orderId = await ReadIdAsync(created);
        var first = await ReceiveAsync(client, orderId);
        var second = await ReceiveAsync(client, orderId);

        var after = await _factory.ReloadProductAsync(product.Id);
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.True((int)second.StatusCode is >= 400 and < 500, $"status {(int)second.StatusCode}");
        Assert.Equal(12m, after.Stock);
        Assert.Equal(5m, after.CostPrice);
        Assert.Equal(1, await _factory.ReceiptMovementsAsync(product.Id));
    }

    [Fact]
    public async Task OverlappingReceives_ApplyASingleReceipt()
    {
        var product = await _factory.SeedProductAsync(10m, 5m, "Madera");
        using var client = _factory.CreateReceiverClient();
        var created = await PostOrderAsync(client, product.Id, quantity: 4, unitPrice: 5m);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var orderId = await ReadIdAsync(created);

        _factory.Gate.Arm();
        try
        {
            var first = ReceiveAsync(client, orderId);
            var second = ReceiveAsync(client, orderId);
            await _factory.Gate.FirstEntered.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAny(Task.WhenAny(first, second), Task.Delay(TimeSpan.FromSeconds(2)));
            _factory.Gate.ReleaseAndDisarm();

            var responses = await Task.WhenAll(first, second);
            var after = await _factory.ReloadProductAsync(product.Id);

            Assert.Equal(1, responses.Count(response => response.IsSuccessStatusCode));
            Assert.Equal(1, await _factory.ReceiptMovementsAsync(product.Id));
            Assert.Equal(14m, after.Stock);
            Assert.Equal(5m, after.CostPrice);
        }
        finally
        {
            _factory.Gate.ReleaseAndDisarm();
        }
    }

    private async Task ReceiveCreatedAsync(HttpClient client, Guid productId, double quantity, decimal unitPrice)
    {
        var created = await PostOrderAsync(client, productId, quantity, unitPrice);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var received = await ReceiveAsync(client, await ReadIdAsync(created));
        Assert.True(received.IsSuccessStatusCode, await received.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> PostOrderAsync(
        HttpClient client,
        Guid productId,
        double quantity,
        decimal unitPrice,
        Guid? extraProductId = null,
        double? extraQuantity = null,
        decimal? extraUnitPrice = null)
    {
        var items = new List<object>
        {
            new { productId, quantity, unitPrice },
        };
        if (extraProductId is Guid extraId)
        {
            items.Add(new
            {
                productId = extraId,
                quantity = extraQuantity ?? 0,
                unitPrice = extraUnitPrice ?? 0m,
            });
        }

        return await client.PostAsJsonAsync("/api/PurchaseOrders", new
        {
            providerId = Guid.NewGuid(),
            totalAmount = 0,
            items,
        });
    }

    private static Task<HttpResponseMessage> ReceiveAsync(HttpClient client, Guid orderId)
        => client.PutAsync(
            $"/api/PurchaseOrders/{orderId}/receive",
            new ByteArrayContent(Array.Empty<byte>()));

    private static async Task<Guid> ReadIdAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        foreach (var property in json.EnumerateObject())
        {
            if (string.Equals(property.Name, "id", StringComparison.OrdinalIgnoreCase))
                return property.Value.GetGuid();
        }

        throw new InvalidOperationException($"Response has no id: {json}");
    }

    private static decimal ReadDecimal(JsonElement json, string name)
    {
        foreach (var property in json.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value.GetDecimal();
        }

        throw new InvalidOperationException($"Response has no {name}: {json}");
    }

    private static void AssertRejected(HttpResponseMessage response)
    {
        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"expected 401 or 403, got {(int)response.StatusCode}");
    }
}

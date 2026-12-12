using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;

namespace SoctechERP.Tests;

/// <summary>
/// Supplier-invoice matching must not treat a bill as a validated payable when its
/// provider is not the provider on the linked purchase order. Prices inside the
/// two-percent tolerance do not substitute for that check.
/// </summary>
public sealed class UnmatchedSupplierInvoiceMatchingTests
{
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly SecondInvoiceReadRewritesProvider _secondRead;

    public UnmatchedSupplierInvoiceMatchingTests()
    {
        _secondRead = new SecondInvoiceReadRewritesProvider();
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .AddInterceptors(_secondRead)
            .Options;

        using var setup = new AppDbContext(_options);
        setup.Database.EnsureCreated();
    }

    [Fact]
    public async Task Mismatched_supplier_is_blocked_recorded_as_variance_and_left_out_of_pending_debt()
    {
        var supplierA = Guid.NewGuid();
        var supplierB = Guid.NewGuid();
        var productId = Guid.NewGuid();
        const decimal orderPrice = 100m;
        const decimal invoiceTotal = 121m;

        var orderId = await CreateOrder(supplierA, productId, orderPrice, quantity: 10);

        // A second load of the invoice inside the same validation must not be allowed
        // to observe a rewritten provider and then mark the bill matched.
        _secondRead.Arm();
        var posted = await PostInvoice(
            providerId: supplierB,
            providerName: "Supplier B",
            orderId: orderId,
            productId: productId,
            unitPrice: orderPrice,
            totalAmount: invoiceTotal,
            invoiceNumber: "B-0001");
        _secondRead.Disarm();

        Assert.Equal("BlockedByVariance", posted.Status);
        Assert.False(string.IsNullOrEmpty(posted.Warning));

        await using (var verify = new AppDbContext(_options))
        {
            var stored = await verify.SupplierInvoices.SingleAsync(i => i.Id == posted.InvoiceId);
            Assert.Equal(supplierB, stored.ProviderId);
            Assert.Equal("Supplier B", stored.ProviderName);
            Assert.Equal(orderId, stored.RelatedPurchaseOrderId);
            Assert.Equal(InvoiceStatus.BlockedByVariance, stored.Status);
            Assert.Equal(invoiceTotal, stored.TotalAmount);

            var variance = await verify.InvoiceExceptions
                .SingleAsync(e => e.SupplierInvoiceId == posted.InvoiceId);
            Assert.False(variance.IsResolved);
            Assert.False(string.IsNullOrWhiteSpace(variance.Description));
        }

        await using (var recheck = new AppDbContext(_options))
        {
            var again = await new PurchaseValidationService(recheck).ValidateInvoiceAsync(posted.InvoiceId);
            Assert.Equal(InvoiceStatus.BlockedByVariance, again);
        }

        await using (var dashboardContext = new AppDbContext(_options))
        {
            var debt = await PendingDebt(dashboardContext);
            Assert.Equal(0m, debt);
        }
    }

    [Fact]
    public async Task Same_supplier_within_price_tolerance_is_matched_and_counts_as_pending_debt()
    {
        var supplierA = Guid.NewGuid();
        var productId = Guid.NewGuid();
        const decimal orderPrice = 100m;
        // Tolerance is strictly greater than two percent. 102 is still inside it.
        const decimal unitPrice = 102m;
        const decimal invoiceTotal = 123.42m;

        var orderId = await CreateOrder(supplierA, productId, orderPrice, quantity: 4);

        var posted = await PostInvoice(
            providerId: supplierA,
            providerName: "Supplier A",
            orderId: orderId,
            productId: productId,
            unitPrice: unitPrice,
            totalAmount: invoiceTotal,
            invoiceNumber: "A-0001");

        Assert.Equal("MatchedOK", posted.Status);

        await using var verify = new AppDbContext(_options);
        var stored = await verify.SupplierInvoices.SingleAsync(i => i.Id == posted.InvoiceId);
        Assert.Equal(InvoiceStatus.MatchedOK, stored.Status);
        Assert.Equal(supplierA, stored.ProviderId);
        Assert.Empty(await verify.InvoiceExceptions.Where(e => e.SupplierInvoiceId == posted.InvoiceId).ToListAsync());

        Assert.Equal(invoiceTotal, await PendingDebt(verify));
    }

    [Fact]
    public async Task Same_supplier_price_above_tolerance_stays_blocked_and_out_of_pending_debt()
    {
        var supplierA = Guid.NewGuid();
        var productId = Guid.NewGuid();
        const decimal orderPrice = 100m;
        const decimal unitPrice = 102.01m;
        const decimal invoiceTotal = 500m;

        var orderId = await CreateOrder(supplierA, productId, orderPrice, quantity: 1);

        var posted = await PostInvoice(
            providerId: supplierA,
            providerName: "Supplier A",
            orderId: orderId,
            productId: productId,
            unitPrice: unitPrice,
            totalAmount: invoiceTotal,
            invoiceNumber: "A-0002");

        Assert.Equal("BlockedByVariance", posted.Status);

        await using var verify = new AppDbContext(_options);
        var stored = await verify.SupplierInvoices.SingleAsync(i => i.Id == posted.InvoiceId);
        Assert.Equal(InvoiceStatus.BlockedByVariance, stored.Status);
        Assert.Equal(supplierA, stored.ProviderId);
        Assert.NotEmpty(await verify.InvoiceExceptions.Where(e => e.SupplierInvoiceId == posted.InvoiceId).ToListAsync());
        Assert.Equal(0m, await PendingDebt(verify));
    }

    private async Task<Guid> CreateOrder(Guid providerId, Guid productId, decimal unitPrice, double quantity)
    {
        await using var context = new AppDbContext(_options);
        var controller = new PurchaseOrdersController(context);
        var order = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            ProviderId = providerId,
            TotalAmount = unitPrice * (decimal)quantity,
            Items =
            {
                new PurchaseOrderItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = productId,
                    Quantity = quantity,
                    UnitPrice = unitPrice
                }
            }
        };

        var result = await controller.PostOrder(order);
        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        var stored = Assert.IsType<PurchaseOrder>(created.Value);
        Assert.Equal(providerId, stored.ProviderId);
        return stored.Id;
    }

    private async Task<PostedInvoice> PostInvoice(
        Guid providerId,
        string providerName,
        Guid orderId,
        Guid productId,
        decimal unitPrice,
        decimal totalAmount,
        string invoiceNumber)
    {
        var payload = new
        {
            invoiceNumber,
            invoiceType = "A",
            invoiceDate = "2026-12-12T00:00:00Z",
            dueDate = "2026-12-31T00:00:00Z",
            providerId,
            providerName,
            relatedPurchaseOrderId = orderId,
            netAmount = unitPrice,
            vatAmount = totalAmount - unitPrice,
            otherTaxes = 0m,
            totalAmount,
            items = new[]
            {
                new
                {
                    productId,
                    description = "Cemento",
                    quantity = 1m,
                    unitPrice,
                    totalLineAmount = unitPrice
                }
            }
        };

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        jsonOptions.Converters.Add(new JsonStringEnumConverter());
        var invoice = JsonSerializer.Deserialize<SupplierInvoice>(JsonSerializer.Serialize(payload, jsonOptions), jsonOptions);
        Assert.NotNull(invoice);

        await using var context = new AppDbContext(_options);
        var controller = new SupplierInvoicesController(context, new PurchaseValidationService(context))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = OrdinarySignedInUser()
                }
            }
        };

        var result = await controller.Create(invoice!);
        var ok = Assert.IsType<OkObjectResult>(result);
        var body = JsonSerializer.Serialize(ok.Value);
        using var doc = JsonDocument.Parse(body);
        return new PostedInvoice(
            doc.RootElement.GetProperty("InvoiceId").GetGuid(),
            doc.RootElement.GetProperty("Status").GetString() ?? "",
            doc.RootElement.TryGetProperty("Warning", out var warning) && warning.ValueKind == JsonValueKind.String
                ? warning.GetString()
                : null);
    }

    private static async Task<decimal> PendingDebt(AppDbContext context)
    {
        var dashboard = new DashboardController(context);
        var result = await dashboard.GetKpis();
        var ok = Assert.IsType<OkObjectResult>(result);
        var body = JsonSerializer.Serialize(ok.Value);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("debtPending").GetDecimal();
    }

    /// <summary>
    /// Login issues a name, a role, and an "Id" claim. Invoice creation is marked
    /// authorized for any authenticated caller and does not read the role.
    /// </summary>
    private static ClaimsPrincipal OrdinarySignedInUser()
    {
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.Name, "operador"),
                new Claim(ClaimTypes.Role, "Operador"),
                new Claim("Id", Guid.NewGuid().ToString())
            },
            authenticationType: "Bearer");
        return new ClaimsPrincipal(identity);
    }

    private sealed record PostedInvoice(Guid InvoiceId, string Status, string? Warning);

    /// <summary>
    /// If validation materializes the invoice a second time while deciding the match,
    /// that instance's provider is rewritten to the purchase order's provider.
    /// A check against the first load must not then mark the bill matched.
    /// </summary>
    private sealed class SecondInvoiceReadRewritesProvider : IMaterializationInterceptor
    {
        private bool _armed;
        private int _invoiceMaterializations;

        public void Arm()
        {
            _armed = true;
            _invoiceMaterializations = 0;
        }

        public void Disarm() => _armed = false;

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (!_armed || entity is not SupplierInvoice invoice) return entity;

            _invoiceMaterializations++;
            if (_invoiceMaterializations != 2 || invoice.RelatedPurchaseOrderId == null) return entity;

            var order = materializationData.Context.Set<PurchaseOrder>().Local
                .FirstOrDefault(p => p.Id == invoice.RelatedPurchaseOrderId);
            if (order != null) invoice.ProviderId = order.ProviderId;
            return entity;
        }
    }
}

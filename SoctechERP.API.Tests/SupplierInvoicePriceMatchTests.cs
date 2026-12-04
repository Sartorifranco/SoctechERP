using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for supplier-invoice 3-way match. These tests call the real
/// SupplierInvoicesController.Create and DashboardController.GetKpis methods.
/// Payloads are deserialized with the same string-enum converter Program.cs registers
/// and the camelCase policy AddControllers uses, then handed to the action.
/// </summary>
public class SupplierInvoicePriceMatchTests
{
    private const decimal OrderUnitPrice = 100m;
    private const decimal OrderQuantity = 10m;
    private const decimal LegitimateTotal = 1000m;
    private const decimal FraudTotal = 250000m;

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    [Fact]
    public async Task LinesForProductsAbsentFromTheOrder_AreBlockedAndExcludedFromPendingDebt()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var invoice = Deserialize(AttackInvoice(
            harness,
            relatedPurchaseOrderId: harness.PurchaseOrderId,
            status: "MatchedOK",
            total: FraudTotal,
            items: new[]
            {
                Line(harness.UnrelatedProductId, quantity: 1m, unitPrice: FraudTotal, lineTotal: FraudTotal)
            }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task OneUnrelatedLineAmongMatchingLines_BlocksTheWholeInvoice()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var matching = Line(harness.OrderedProductId, OrderQuantity, OrderUnitPrice, LegitimateTotal);
        var stranger = Line(harness.UnrelatedProductId, 1m, 50m, 50m);
        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "MatchedOK",
            LegitimateTotal + 50m,
            new[] { matching, stranger }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task UnknownPurchaseOrder_DoesNotKeepClientMatchedStatusOrCountAsDebt()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var invoice = Deserialize(AttackInvoice(
            harness,
            relatedPurchaseOrderId: Guid.NewGuid(),
            status: "MatchedOK",
            total: FraudTotal,
            items: new[]
            {
                Line(harness.OrderedProductId, OrderQuantity, OrderUnitPrice, LegitimateTotal)
            }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task UnknownPurchaseOrder_DoesNotKeepClientApprovedStatus()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var invoice = Deserialize(AttackInvoice(
            harness,
            relatedPurchaseOrderId: Guid.NewGuid(),
            status: "ApprovedByManager",
            total: FraudTotal,
            items: new[]
            {
                Line(harness.OrderedProductId, 1m, FraudTotal, FraudTotal)
            }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task QuantityAboveTheOrder_IsBlockedWhenUnitPriceIsWithinTolerance()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var quantity = OrderQuantity + 1m;
        var lineTotal = quantity * OrderUnitPrice;
        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "Draft",
            lineTotal,
            new[] { Line(harness.OrderedProductId, quantity, OrderUnitPrice, lineTotal) }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task SplitLinesWhoseQuantitiesSumAboveTheOrder_AreBlocked()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var half = 6m;
        var lineTotal = half * OrderUnitPrice;
        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "Draft",
            lineTotal * 2m,
            new[]
            {
                Line(harness.OrderedProductId, half, OrderUnitPrice, lineTotal),
                Line(harness.OrderedProductId, half, OrderUnitPrice, lineTotal)
            }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task HeaderTotalInflatedAboveAcceptedLineValue_IsBlocked()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        // Unit price and quantity match the order. Both the line amount and the header
        // are inflated to the same figure, so a check that only compares those two
        // client fields still lets the payable through.
        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "MatchedOK",
            FraudTotal,
            new[] { Line(harness.OrderedProductId, OrderQuantity, OrderUnitPrice, FraudTotal) }));

        await harness.Invoices.Create(invoice);

        var stored = await harness.ReloadAsync(invoice.InvoiceNumber);
        Assert.Equal(FraudTotal, stored.TotalAmount);
        Assert.Equal(InvoiceStatus.BlockedByVariance, stored.Status);
        Assert.Equal(LegitimateTotal, await harness.PendingDebtAsync());
    }

    [Fact]
    public async Task HeaderTotalThatDisagreesWithHonestLineAmounts_IsBlocked()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "Draft",
            FraudTotal,
            new[] { Line(harness.OrderedProductId, OrderQuantity, OrderUnitPrice, LegitimateTotal) }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task PurchaseOrderWithNoInvoiceLines_AndANonZeroHeader_IsBlocked()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        // Same shape the invoice screen posts: a purchase order id, a header total, and no lines.
        var json = AttackInvoice(harness, harness.PurchaseOrderId, "Draft", FraudTotal, items: null);
        var invoice = Deserialize(json);

        await harness.Invoices.Create(invoice);

        var stored = await harness.ReloadAsync(invoice.InvoiceNumber);
        Assert.Equal(FraudTotal, stored.TotalAmount);
        Assert.Empty(stored.Items);
        Assert.Equal(InvoiceStatus.BlockedByVariance, stored.Status);
        Assert.Equal(LegitimateTotal, await harness.PendingDebtAsync());
    }

    [Fact]
    public async Task ClientMatchedStatusOnARealMismatch_IsNotPayable()
    {
        await using var harness = await MatchHarness.CreateAsync();
        await harness.PostLegitimateMatchAsync();

        var unitPrice = OrderUnitPrice * 1.02m + 0.01m;
        var lineTotal = OrderQuantity * unitPrice;
        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "MatchedOK",
            lineTotal,
            new[] { Line(harness.OrderedProductId, OrderQuantity, unitPrice, lineTotal) }));

        await harness.Invoices.Create(invoice);

        await harness.AssertBlockedAndExcludedFromDebtAsync(invoice.InvoiceNumber, LegitimateTotal);
    }

    [Fact]
    public async Task MatchingLines_AreMarkedMatchedAndIncludedInPendingDebt()
    {
        await using var harness = await MatchHarness.CreateAsync();

        var invoice = Deserialize(LegitimateInvoice(harness, "Draft"));
        await harness.Invoices.Create(invoice);

        var stored = await harness.ReloadAsync(invoice.InvoiceNumber);
        Assert.Equal(InvoiceStatus.MatchedOK, stored.Status);
        Assert.Equal(LegitimateTotal, await harness.PendingDebtAsync());
    }

    [Fact]
    public async Task ClientCannotPromoteAMatchingInvoiceToApprovedByManager()
    {
        await using var harness = await MatchHarness.CreateAsync();

        var invoice = Deserialize(LegitimateInvoice(harness, "ApprovedByManager"));
        await harness.Invoices.Create(invoice);

        var stored = await harness.ReloadAsync(invoice.InvoiceNumber);
        Assert.Equal(InvoiceStatus.MatchedOK, stored.Status);
        Assert.Equal(LegitimateTotal, await harness.PendingDebtAsync());
    }

    [Fact]
    public async Task UnitPriceAtTheToleranceCeiling_IsMatched()
    {
        await using var harness = await MatchHarness.CreateAsync();

        var unitPrice = OrderUnitPrice * 1.02m;
        var total = OrderQuantity * unitPrice;
        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "BlockedByVariance",
            total,
            new[] { Line(harness.OrderedProductId, OrderQuantity, unitPrice, total) }));

        await harness.Invoices.Create(invoice);

        var stored = await harness.ReloadAsync(invoice.InvoiceNumber);
        Assert.Equal(InvoiceStatus.MatchedOK, stored.Status);
        Assert.Equal(total, await harness.PendingDebtAsync());
    }

    [Fact]
    public async Task QuantityBelowTheOrder_IsMatchedWhenPriceAndHeaderAgree()
    {
        await using var harness = await MatchHarness.CreateAsync();

        var quantity = OrderQuantity - 1m;
        var total = quantity * OrderUnitPrice;
        var invoice = Deserialize(AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            "Draft",
            total,
            new[] { Line(harness.OrderedProductId, quantity, OrderUnitPrice, total) }));

        await harness.Invoices.Create(invoice);

        var stored = await harness.ReloadAsync(invoice.InvoiceNumber);
        Assert.Equal(InvoiceStatus.MatchedOK, stored.Status);
        Assert.Equal(total, await harness.PendingDebtAsync());
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static SupplierInvoice Deserialize(string json)
    {
        var invoice = JsonSerializer.Deserialize<SupplierInvoice>(json, JsonOptions);
        Assert.NotNull(invoice);
        return invoice;
    }

    private static string Line(Guid productId, decimal quantity, decimal unitPrice, decimal lineTotal)
    {
        return "{"
            + $"\"productId\":\"{productId}\","
            + $"\"description\":\"{productId:N}\","
            + $"\"quantity\":{quantity.ToString(CultureInfo.InvariantCulture)},"
            + $"\"unitPrice\":{unitPrice.ToString(CultureInfo.InvariantCulture)},"
            + $"\"totalLineAmount\":{lineTotal.ToString(CultureInfo.InvariantCulture)}"
            + "}";
    }

    private static string AttackInvoice(
        MatchHarness harness,
        Guid relatedPurchaseOrderId,
        string status,
        decimal total,
        IEnumerable<string>? items)
    {
        var itemJson = items == null ? "" : $"\"items\":[{string.Join(",", items)}],";
        return "{"
            + $"\"invoiceNumber\":\"{harness.NextInvoiceNumber()}\","
            + "\"invoiceType\":\"A\","
            + $"\"providerId\":\"{harness.ProviderId}\","
            + "\"providerName\":\"Proveedor\","
            + $"\"relatedPurchaseOrderId\":\"{relatedPurchaseOrderId}\","
            + $"\"totalAmount\":{total.ToString(CultureInfo.InvariantCulture)},"
            + $"\"netAmount\":{total.ToString(CultureInfo.InvariantCulture)},"
            + "\"vatAmount\":0,"
            + "\"otherTaxes\":0,"
            + itemJson
            + $"\"status\":\"{status}\""
            + "}";
    }

    private static string LegitimateInvoice(MatchHarness harness, string status)
    {
        return AttackInvoice(
            harness,
            harness.PurchaseOrderId,
            status,
            LegitimateTotal,
            new[] { Line(harness.OrderedProductId, OrderQuantity, OrderUnitPrice, LegitimateTotal) });
    }

    private sealed class MatchHarness : IAsyncDisposable
    {
        private const string AdminConnectionString = "Host=/var/run/postgresql;Username=ubuntu;Database=postgres";

        private readonly string _databaseName;
        private readonly DbContextOptions<AppDbContext> _options;
        private readonly AppDbContext _context;
        private int _invoiceSequence;

        public SupplierInvoicesController Invoices { get; }
        public Guid ProviderId { get; } = Guid.NewGuid();
        public Guid OrderedProductId { get; } = Guid.NewGuid();
        public Guid UnrelatedProductId { get; } = Guid.NewGuid();
        public Guid PurchaseOrderId { get; } = Guid.NewGuid();

        private MatchHarness(
            string databaseName,
            DbContextOptions<AppDbContext> options,
            AppDbContext context,
            SupplierInvoicesController invoices)
        {
            _databaseName = databaseName;
            _options = options;
            _context = context;
            Invoices = invoices;
        }

        public static async Task<MatchHarness> CreateAsync()
        {
            // Same switch Program.cs sets before the API accepts requests.
            AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);

            var databaseName = "match_" + Guid.NewGuid().ToString("N");
            await using (var admin = new NpgsqlConnection(AdminConnectionString))
            {
                await admin.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin);
                await create.ExecuteNonQueryAsync();
            }

            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql($"Host=/var/run/postgresql;Username=ubuntu;Database={databaseName}")
                .Options;

            var context = new AppDbContext(options);
            context.Database.EnsureCreated();

            var validation = new PurchaseValidationService(context);
            var invoices = new SupplierInvoicesController(context, validation)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            new[]
                            {
                                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                                new Claim(ClaimTypes.Name, "clerk")
                            },
                            authenticationType: "Bearer"))
                    }
                }
            };

            var harness = new MatchHarness(databaseName, options, context, invoices);

            context.Wallets.Add(new Wallet
            {
                Id = Guid.NewGuid(),
                Name = "Caja",
                Balance = 0m,
                IsActive = true
            });
            context.SalesInvoices.Add(new SalesInvoice
            {
                Id = Guid.NewGuid(),
                ClientName = "Cliente",
                ProjectName = "Obra",
                Concept = "Certificado",
                InvoiceDate = DateTime.UtcNow,
                GrossTotal = 0m
            });
            context.PurchaseOrders.Add(new PurchaseOrder
            {
                Id = harness.PurchaseOrderId,
                OrderNumber = "OC-TEST",
                ProviderId = harness.ProviderId,
                Status = "Pending",
                TotalAmount = LegitimateTotal,
                Items =
                {
                    new PurchaseOrderItem
                    {
                        Id = Guid.NewGuid(),
                        PurchaseOrderId = harness.PurchaseOrderId,
                        ProductId = harness.OrderedProductId,
                        Quantity = (double)OrderQuantity,
                        UnitPrice = OrderUnitPrice
                    }
                }
            });
            await context.SaveChangesAsync();
            return harness;
        }

        public string NextInvoiceNumber() => $"A-{++_invoiceSequence:0000}";

        public async Task PostLegitimateMatchAsync()
        {
            var invoice = JsonSerializer.Deserialize<SupplierInvoice>(LegitimateInvoice(this, "Draft"), JsonOptions);
            Assert.NotNull(invoice);
            await Invoices.Create(invoice);
            var stored = await ReloadAsync(invoice.InvoiceNumber);
            Assert.Equal(InvoiceStatus.MatchedOK, stored.Status);
        }

        public async Task<SupplierInvoice> ReloadAsync(string invoiceNumber)
        {
            await using var fresh = new AppDbContext(_options);
            var stored = await fresh.SupplierInvoices
                .Include(i => i.Items)
                .SingleAsync(i => i.InvoiceNumber == invoiceNumber);
            return stored;
        }

        public async Task<decimal> PendingDebtAsync()
        {
            await using var fresh = new AppDbContext(_options);
            var dashboard = new DashboardController(fresh);
            var result = await dashboard.GetKpis();
            var ok = Assert.IsType<OkObjectResult>(result);
            var json = JsonSerializer.Serialize(ok.Value);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("debtPending").GetDecimal();
        }

        public async Task AssertBlockedAndExcludedFromDebtAsync(string invoiceNumber, decimal expectedDebt)
        {
            var stored = await ReloadAsync(invoiceNumber);
            Assert.NotEqual(InvoiceStatus.MatchedOK, stored.Status);
            Assert.NotEqual(InvoiceStatus.ApprovedByManager, stored.Status);
            Assert.Equal(InvoiceStatus.BlockedByVariance, stored.Status);
            Assert.Equal(expectedDebt, await PendingDebtAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await _context.DisposeAsync();
            await using var admin = new NpgsqlConnection(AdminConnectionString);
            await admin.OpenAsync();
            await using var disconnect = new NpgsqlCommand(
                "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @name AND pid <> pg_backend_pid()",
                admin);
            disconnect.Parameters.AddWithValue("name", _databaseName);
            await disconnect.ExecuteNonQueryAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_databaseName}\"", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}

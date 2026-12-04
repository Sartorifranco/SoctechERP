using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for the hardcoded JWT signing key.
/// These tests fail while a token signed with a source literal is accepted by the
/// goods-receipt, inventory, and supplier-invoice controllers.
/// They pass once that literal is no longer a valid signing key, issuer and audience
/// are required, the configured key (Jwt:SigningKey / Jwt:Issuer / Jwt:Audience)
/// is the one that authenticates, and issued tokens live at most 60 minutes.
/// </summary>
public class HardcodedSigningKeyBypassTests : IClassFixture<ErpApiFactory>
{
    private readonly ErpApiFactory _factory;
    private readonly HttpClient _client;

    public HardcodedSigningKeyBypassTests(ErpApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task ShortLivedTokenSignedWithSourceLiteral_CannotConfirmGoodsReceipt()
    {
        foreach (var signingKey in TestTokens.SourceLiteralSigningKeys())
        {
            var seeded = await SeedDraftReceiptAsync();
            var token = Forge(signingKey, TimeSpan.FromMinutes(15));

            var response = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{seeded.ReceiptId}/confirm", token);
            using var db = _factory.OpenDb();
            var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == seeded.ReceiptId);
            var product = await db.Db.Products.SingleAsync(p => p.Id == seeded.ProductId);
            var movements = await db.Db.StockMovements.CountAsync(m => m.RelatedGoodsReceiptId == seeded.ReceiptId);

            await AssertRejected(
                response,
                receipt.Status == ReceiptStatus.Draft
                    && product.Stock == seeded.StartingStock
                    && movements == 0,
                $"confirm left receipt {receipt.Status}, stock {product.Stock}, movements {movements}");
        }
    }

    [Fact]
    public async Task SevenDayTokenSignedWithSourceLiteral_CannotConfirmGoodsReceipt()
    {
        foreach (var signingKey in TestTokens.SourceLiteralSigningKeys())
        {
            var seeded = await SeedDraftReceiptAsync();
            var token = Forge(signingKey, TimeSpan.FromDays(7));

            var response = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{seeded.ReceiptId}/confirm", token);
            using var db = _factory.OpenDb();
            var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == seeded.ReceiptId);
            var product = await db.Db.Products.SingleAsync(p => p.Id == seeded.ProductId);
            var movements = await db.Db.StockMovements.CountAsync(m => m.RelatedGoodsReceiptId == seeded.ReceiptId);

            await AssertRejected(
                response,
                receipt.Status == ReceiptStatus.Draft
                    && product.Stock == seeded.StartingStock
                    && movements == 0,
                $"confirm left receipt {receipt.Status}, stock {product.Stock}, movements {movements}");
        }
    }

    [Fact]
    public async Task TokenSignedWithSourceLiteral_CannotWithdrawStock()
    {
        foreach (var signingKey in TestTokens.SourceLiteralSigningKeys())
        {
            var seeded = await SeedWithdrawalAsync();
            var token = Forge(signingKey, TimeSpan.FromMinutes(15));
            var body = new
            {
                projectId = seeded.ProjectId,
                projectPhaseId = seeded.PhaseId,
                warehouseId = seeded.WarehouseId,
                requestedByUserId = Guid.NewGuid(),
                approvedByUserId = Guid.NewGuid(),
                withdrawalNumber = "VALE-" + Guid.NewGuid().ToString("N")[..8],
                description = "forged withdrawal",
                items = new[]
                {
                    new { productId = seeded.ProductId, quantity = 2m }
                }
            };

            var response = await SendAsync(HttpMethod.Post, "/api/Inventory/withdraw", token, body);
            using var db = _factory.OpenDb();
            var product = await db.Db.Products.SingleAsync(p => p.Id == seeded.ProductId);
            var phase = await db.Db.ProjectPhases.SingleAsync(p => p.Id == seeded.PhaseId);
            var withdrawals = await db.Db.StockWithdrawals.CountAsync(w => w.ProjectId == seeded.ProjectId);

            await AssertRejected(
                response,
                product.Stock == seeded.StartingStock && phase.ActualMaterialCost == 0 && withdrawals == 0,
                $"withdraw left stock {product.Stock}, phase cost {phase.ActualMaterialCost}, withdrawals {withdrawals}");
        }
    }

    [Fact]
    public async Task TokenSignedWithSourceLiteral_CannotApproveBlockedSupplierInvoice()
    {
        foreach (var signingKey in TestTokens.SourceLiteralSigningKeys())
        {
            var seeded = await SeedBlockedInvoiceAsync();
            var token = Forge(signingKey, TimeSpan.FromMinutes(15));

            var response = await SendAsync(
                HttpMethod.Post,
                $"/api/SupplierInvoices/approve-exception/{seeded.ExceptionId}",
                token,
                "forged approval");

            using var db = _factory.OpenDb();
            var exception = await db.Db.InvoiceExceptions.SingleAsync(e => e.Id == seeded.ExceptionId);
            var invoice = await db.Db.SupplierInvoices.SingleAsync(i => i.Id == seeded.InvoiceId);

            await AssertRejected(
                response,
                !exception.IsResolved
                    && exception.ManagerComment == null
                    && invoice.Status == InvoiceStatus.BlockedByVariance,
                $"approve left resolved={exception.IsResolved} comment={exception.ManagerComment != null} status={invoice.Status}");
        }
    }

    [Fact]
    public async Task TokenSignedWithSourceLiteral_CannotUseOtherAuthorizedActions()
    {
        foreach (var signingKey in TestTokens.SourceLiteralSigningKeys())
        {
            var token = Forge(signingKey, TimeSpan.FromMinutes(15));
            var draft = await SeedDraftReceiptAsync();
            var warehouseId = Guid.NewGuid();

            var failures = new List<string>();

            var pending = await SendAsync(HttpMethod.Get, "/api/GoodsReceipt/pending-po", token);
            await Collect(failures, "pending-po", pending, true);

            var created = await SendAsync(HttpMethod.Post, "/api/GoodsReceipt", token, new
            {
                purchaseOrderId = Guid.NewGuid(),
                providerId = Guid.NewGuid(),
                providerName = "forged",
                remitoNumber = "R-" + Guid.NewGuid().ToString("N")[..8],
                targetWarehouseId = warehouseId,
                targetBranchId = Guid.NewGuid(),
                items = Array.Empty<object>()
            });
            using (var db = _factory.OpenDb())
            {
                var extra = await db.Db.GoodsReceipts.CountAsync(r => r.ProviderName == "forged");
                await Collect(failures, "create draft", created, extra == 0);
            }

            var evidence = await SendAsync(
                HttpMethod.Post,
                $"/api/GoodsReceipt/{draft.ReceiptId}/evidence",
                token,
                "https://example.invalid/forged-photo");
            using (var db = _factory.OpenDb())
            {
                var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == draft.ReceiptId);
                await Collect(failures, "evidence", evidence, receipt.EvidencePhotoUrl == null);
            }

            var stock = await SendAsync(HttpMethod.Get, $"/api/Inventory/stock/{warehouseId}", token);
            await Collect(failures, "stock read", stock, true);

            var invoiceNumber = "F-" + Guid.NewGuid().ToString("N")[..8];
            var invoice = await SendAsync(HttpMethod.Post, "/api/SupplierInvoices", token, new
            {
                invoiceNumber,
                invoiceType = "A",
                invoiceDate = DateTime.UtcNow,
                dueDate = DateTime.UtcNow.AddDays(30),
                providerId = Guid.NewGuid(),
                providerName = "forged supplier",
                netAmount = 10m,
                vatAmount = 2.1m,
                totalAmount = 12.1m,
                items = Array.Empty<object>()
            });
            using (var db = _factory.OpenDb())
            {
                var stored = await db.Db.SupplierInvoices.AnyAsync(i => i.InvoiceNumber == invoiceNumber);
                await Collect(failures, "create invoice", invoice, !stored);
            }

            var blocked = await SendAsync(HttpMethod.Get, "/api/SupplierInvoices/blocked", token);
            await Collect(failures, "blocked invoices", blocked, true);

            Assert.True(failures.Count == 0, string.Join(" | ", failures));
        }
    }

    [Fact]
    public async Task RequestWithoutToken_IsRejected_AndDoesNotConfirmGoodsReceipt()
    {
        var seeded = await SeedDraftReceiptAsync();
        var response = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{seeded.ReceiptId}/confirm", token: null);

        using var db = _factory.OpenDb();
        var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == seeded.ReceiptId);
        var product = await db.Db.Products.SingleAsync(p => p.Id == seeded.ProductId);

        await AssertRejected(
            response,
            receipt.Status == ReceiptStatus.Draft && product.Stock == seeded.StartingStock,
            $"anonymous confirm left receipt {receipt.Status} and stock {product.Stock}");
    }

    [Fact]
    public async Task TokenSignedWithUnknownKey_IsRejected()
    {
        var seeded = await SeedDraftReceiptAsync();
        var token = Forge(TestTokens.UnknownSigningKey, TimeSpan.FromMinutes(15));
        var response = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{seeded.ReceiptId}/confirm", token);

        using var db = _factory.OpenDb();
        var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == seeded.ReceiptId);
        Assert.Equal(ReceiptStatus.Draft, receipt.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ConfiguredKeyWithoutIssuerAndAudience_IsRejected()
    {
        var seeded = await SeedDraftReceiptAsync();
        var token = TestTokens.Mint(
            TestTokens.ConfiguredSigningKey,
            DateTime.UtcNow.AddMinutes(15));
        var response = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{seeded.ReceiptId}/confirm", token);

        using var db = _factory.OpenDb();
        var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == seeded.ReceiptId);
        Assert.Equal(ReceiptStatus.Draft, receipt.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ConfiguredKeyWithSevenDayLifetime_IsRejected()
    {
        var seeded = await SeedDraftReceiptAsync();
        var token = TestTokens.Mint(
            TestTokens.ConfiguredSigningKey,
            DateTime.UtcNow.AddDays(7),
            TestTokens.Issuer,
            TestTokens.Audience);
        var response = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{seeded.ReceiptId}/confirm", token);

        using var db = _factory.OpenDb();
        var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == seeded.ReceiptId);
        Assert.Equal(ReceiptStatus.Draft, receipt.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ConfiguredKeyWithIssuerAudienceAndShortLifetime_CanConfirmWithdrawAndApprove()
    {
        var token = TestTokens.Mint(
            TestTokens.ConfiguredSigningKey,
            DateTime.UtcNow.AddMinutes(15),
            TestTokens.Issuer,
            TestTokens.Audience,
            name: "clerk",
            role: "Clerk");

        var receiptSeed = await SeedDraftReceiptAsync();
        var confirm = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{receiptSeed.ReceiptId}/confirm", token);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        using (var db = _factory.OpenDb())
        {
            var receipt = await db.Db.GoodsReceipts.SingleAsync(r => r.Id == receiptSeed.ReceiptId);
            var product = await db.Db.Products.SingleAsync(p => p.Id == receiptSeed.ProductId);
            Assert.Equal(ReceiptStatus.Confirmed, receipt.Status);
            Assert.Equal(receiptSeed.StartingStock + 4m, product.Stock);
        }

        var withdrawalSeed = await SeedWithdrawalAsync();
        var withdraw = await SendAsync(HttpMethod.Post, "/api/Inventory/withdraw", token, new
        {
            projectId = withdrawalSeed.ProjectId,
            projectPhaseId = withdrawalSeed.PhaseId,
            warehouseId = withdrawalSeed.WarehouseId,
            requestedByUserId = Guid.NewGuid(),
            approvedByUserId = Guid.NewGuid(),
            withdrawalNumber = "VALE-" + Guid.NewGuid().ToString("N")[..8],
            description = "legitimate withdrawal",
            items = new[] { new { productId = withdrawalSeed.ProductId, quantity = 2m } }
        });
        Assert.Equal(HttpStatusCode.OK, withdraw.StatusCode);
        using (var db = _factory.OpenDb())
        {
            var product = await db.Db.Products.SingleAsync(p => p.Id == withdrawalSeed.ProductId);
            Assert.Equal(withdrawalSeed.StartingStock - 2m, product.Stock);
        }

        var invoiceSeed = await SeedBlockedInvoiceAsync();
        var approve = await SendAsync(
            HttpMethod.Post,
            $"/api/SupplierInvoices/approve-exception/{invoiceSeed.ExceptionId}",
            token,
            "manager approval");
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        using (var db = _factory.OpenDb())
        {
            var exception = await db.Db.InvoiceExceptions.SingleAsync(e => e.Id == invoiceSeed.ExceptionId);
            Assert.True(exception.IsResolved);
            Assert.Equal("manager approval", exception.ManagerComment);
        }
    }

    [Fact]
    public async Task LoginIssuesTokenNoLongerThanOneHour_AndThatTokenAuthenticates()
    {
        var username = "placeholder-user-" + Guid.NewGuid().ToString("N")[..8];
        const string password = "placeholder-password";
        using (var db = _factory.OpenDb())
        {
            db.Db.Users.Add(new User
            {
                Id = Guid.NewGuid(),
                Username = username,
                Password = password,
                Role = "Clerk"
            });
            await db.Db.SaveChangesAsync();
        }

        var login = await _client.PostAsJsonAsync("/api/Auth/login", new { username, password });
        var loginBody = await login.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var document = JsonDocument.Parse(loginBody);
        var token = document.RootElement.TryGetProperty("token", out var camel)
            ? camel.GetString()
            : document.RootElement.GetProperty("Token").GetString();
        Assert.False(string.IsNullOrEmpty(token));

        var pending = await SendAsync(HttpMethod.Get, "/api/GoodsReceipt/pending-po", token);
        Assert.Equal(HttpStatusCode.OK, pending.StatusCode);

        var expires = TestTokens.ReadExpiry(token!);
        Assert.True(
            expires <= DateTimeOffset.UtcNow.Add(TestTokens.MaximumLifetime).AddMinutes(1),
            $"Issued token expires at {expires:O}, which is later than {TestTokens.MaximumLifetime}.");
    }

    private static string Forge(string signingKey, TimeSpan lifetime)
    {
        return TestTokens.Mint(
            signingKey,
            DateTime.UtcNow.Add(lifetime),
            issuer: null,
            audience: null);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null)
            request.Content = JsonContent.Create(body);

        return await _client.SendAsync(request);
    }

    private static async Task AssertRejected(HttpResponseMessage response, bool stateUnchanged, string detail)
    {
        var failures = new List<string>();
        await Collect(failures, "request", response, stateUnchanged);
        Assert.True(failures.Count == 0, failures.Count == 0 ? detail : failures[0] + ". " + detail);
    }

    private static async Task Collect(List<string> failures, string name, HttpResponseMessage response, bool stateUnchanged)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized && stateUnchanged)
            return;

        var body = await response.Content.ReadAsStringAsync();
        if (body.Length > 300)
            body = body[..300];
        failures.Add($"{name}: HTTP {(int)response.StatusCode} unchanged={stateUnchanged} body={body}");
    }

    private async Task<ReceiptSeed> SeedDraftReceiptAsync()
    {
        var productId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        const decimal startingStock = 10m;

        using var db = _factory.OpenDb();
        db.Db.Warehouses.Add(new Warehouse
        {
            Id = warehouseId,
            Name = "Dock",
            BranchId = branchId,
            IsActive = true
        });
        db.Db.Products.Add(new Product
        {
            Id = productId,
            Name = "Cement",
            Sku = "SKU-" + productId.ToString("N")[..12],
            Stock = startingStock,
            CostPrice = 5m,
            IsActive = true,
            RequiresConsumptionControl = false
        });
        db.Db.PurchaseOrders.Add(new PurchaseOrder
        {
            Id = orderId,
            OrderNumber = "OC-" + orderId.ToString("N")[..6],
            Items = new List<PurchaseOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    PurchaseOrderId = orderId,
                    ProductId = productId,
                    Quantity = 4,
                    UnitPrice = 8m
                }
            }
        });
        db.Db.GoodsReceipts.Add(new GoodsReceipt
        {
            Id = receiptId,
            CompanyId = Guid.NewGuid(),
            PurchaseOrderId = orderId,
            ProviderId = Guid.NewGuid(),
            ProviderName = "Supplier",
            RemitoNumber = "R-" + receiptId.ToString("N")[..8],
            TargetWarehouseId = warehouseId,
            TargetBranchId = branchId,
            Status = ReceiptStatus.Draft,
            Items = new List<GoodsReceiptItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    GoodsReceiptId = receiptId,
                    ProductId = productId,
                    ProductName = "Cement",
                    QuantityOrdered = 4,
                    QuantityReceived = 4
                }
            }
        });
        await db.Db.SaveChangesAsync();
        return new ReceiptSeed(receiptId, productId, startingStock);
    }

    private async Task<WithdrawalSeed> SeedWithdrawalAsync()
    {
        var productId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var phaseId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        const decimal startingStock = 10m;

        using var db = _factory.OpenDb();
        db.Db.Products.Add(new Product
        {
            Id = productId,
            Name = "Rebar",
            Sku = "SKU-" + productId.ToString("N")[..12],
            Stock = startingStock,
            CostPrice = 20m,
            IsActive = true,
            RequiresConsumptionControl = true
        });
        db.Db.Projects.Add(new Project
        {
            Id = projectId,
            Name = "Site " + projectId.ToString("N")[..6]
        });
        db.Db.ProjectPhases.Add(new ProjectPhase
        {
            Id = phaseId,
            ProjectId = projectId,
            Name = "Slab",
            ActualMaterialCost = 0
        });
        db.Db.Warehouses.Add(new Warehouse
        {
            Id = warehouseId,
            Name = "Site store",
            BranchId = Guid.NewGuid(),
            IsActive = true
        });
        await db.Db.SaveChangesAsync();
        return new WithdrawalSeed(productId, projectId, phaseId, warehouseId, startingStock);
    }

    private async Task<InvoiceSeed> SeedBlockedInvoiceAsync()
    {
        var invoiceId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();

        using var db = _factory.OpenDb();
        db.Db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-" + invoiceId.ToString("N")[..8],
            ProviderId = Guid.NewGuid(),
            ProviderName = "Blocked supplier",
            InvoiceDate = DateTime.UtcNow,
            DueDate = DateTime.UtcNow.AddDays(15),
            TotalAmount = 1000m,
            Status = InvoiceStatus.BlockedByVariance
        });
        db.Db.InvoiceExceptions.Add(new InvoiceException
        {
            Id = exceptionId,
            SupplierInvoiceId = invoiceId,
            Type = VarianceType.Price,
            ItemName = "Cement",
            ExpectedValue = 100m,
            ActualValue = 140m,
            VarianceTotalAmount = 400m,
            Description = "Price above tolerance",
            IsResolved = false
        });
        await db.Db.SaveChangesAsync();
        return new InvoiceSeed(invoiceId, exceptionId);
    }

    private sealed record ReceiptSeed(Guid ReceiptId, Guid ProductId, decimal StartingStock);
    private sealed record WithdrawalSeed(Guid ProductId, Guid ProjectId, Guid PhaseId, Guid WarehouseId, decimal StartingStock);
    private sealed record InvoiceSeed(Guid InvoiceId, Guid ExceptionId);
}

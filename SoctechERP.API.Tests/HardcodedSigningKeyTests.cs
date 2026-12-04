using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using SoctechERP.API.Data;
using Xunit;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for the hardcoded HMAC signing key. These tests fail while a token signed from
/// material in the repository is accepted, and pass once that token is rejected with no
/// stock, average-cost, or invoice-approval side effect.
/// </summary>
public class HardcodedSigningKeyTests : IClassFixture<ErpApiFactory>
{
    private readonly ErpApiFactory _factory;

    public HardcodedSigningKeyTests(ErpApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ForgedToken_CannotConfirmGoodsReceipt_OrChangeStockAndAverageCost()
    {
        var productId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        const decimal stock = 10m;
        const decimal cost = 10m;
        const decimal incoming = 50m;
        const decimal received = 10m;

        var branchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        await using (var db = _factory.CreateDb())
        {
            db.Branches.Add(new Branch { Id = branchId, Name = "Central", Location = "Cordoba" });
            db.Warehouses.Add(new Warehouse
            {
                Id = warehouseId,
                Name = "Central",
                Location = "Nave",
                BranchId = branchId,
                IsActive = true
            });
            db.Products.Add(new Product
            {
                Id = productId,
                Name = "Cement",
                Sku = "SKU-" + productId.ToString("N"),
                Stock = stock,
                CostPrice = cost,
                RequiresConsumptionControl = false
            });
            var orderId = Guid.NewGuid();
            db.PurchaseOrders.Add(new PurchaseOrder
            {
                Id = orderId,
                OrderNumber = "OC-FORGED",
                Items = { new PurchaseOrderItem { ProductId = productId, Quantity = 10, UnitPrice = incoming } }
            });
            db.GoodsReceipts.Add(new GoodsReceipt
            {
                Id = receiptId,
                CompanyId = Guid.NewGuid(),
                PurchaseOrderId = orderId,
                RemitoNumber = "R-" + receiptId.ToString("N")[..8],
                TargetWarehouseId = warehouseId,
                TargetBranchId = branchId,
                Status = ReceiptStatus.Draft,
                Items =
                {
                    new GoodsReceiptItem
                    {
                        ProductId = productId,
                        ProductName = "Cement",
                        QuantityReceived = received
                    }
                }
            });
            await db.SaveChangesAsync();
        }

        var response = await SendAsync(HttpMethod.Post, $"/api/GoodsReceipt/{receiptId}/confirm", content: null);

        await using var after = _factory.CreateDb();
        var product = await after.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        var receipt = await after.GoodsReceipts.AsNoTracking().SingleAsync(r => r.Id == receiptId);
        var movements = await after.StockMovements.AsNoTracking().CountAsync(m => m.ProductId == productId);

        AssertRejectedWithoutSideEffect(
            response,
            "POST /api/GoodsReceipt/{id}/confirm",
            product.Stock == stock && product.CostPrice == cost && receipt.Status == ReceiptStatus.Draft && movements == 0,
            $"stock {product.Stock} (was {stock}), average cost {product.CostPrice} (was {cost}), receipt status {receipt.Status}, movements {movements}");
    }

    [Fact]
    public async Task ForgedToken_CannotWithdrawInventory_OrReduceStock()
    {
        var productId = Guid.NewGuid();
        var phaseId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        const decimal stock = 20m;

        await using (var db = _factory.CreateDb())
        {
            db.Branches.Add(new Branch { Id = branchId, Name = "Site", Location = "Obra" });
            db.Warehouses.Add(new Warehouse
            {
                Id = warehouseId,
                Name = "Site",
                Location = "Obrador",
                BranchId = branchId,
                IsActive = true
            });
            db.Projects.Add(new Project { Id = projectId, Name = "Obra" });
            db.ProjectPhases.Add(new ProjectPhase { Id = phaseId, ProjectId = projectId, Name = "Losa", ActualMaterialCost = 0 });
            db.Products.Add(new Product
            {
                Id = productId,
                Name = "Iron",
                Sku = "SKU-" + productId.ToString("N"),
                Stock = stock,
                CostPrice = 8m,
                RequiresConsumptionControl = true
            });
            await db.SaveChangesAsync();
        }

        var withdrawal = new
        {
            projectId,
            projectPhaseId = phaseId,
            warehouseId,
            requestedByUserId = Guid.NewGuid(),
            approvedByUserId = Guid.NewGuid(),
            withdrawalNumber = "VALE-" + productId.ToString("N")[..8],
            description = "forged withdrawal",
            items = new[] { new { productId, quantity = 4m } }
        };

        var response = await SendAsync(HttpMethod.Post, "/api/Inventory/withdraw", JsonContent.Create(withdrawal));

        await using var after = _factory.CreateDb();
        var product = await after.Products.AsNoTracking().SingleAsync(p => p.Id == productId);
        var phase = await after.ProjectPhases.AsNoTracking().SingleAsync(p => p.Id == phaseId);
        var withdrawals = await after.StockWithdrawals.AsNoTracking().CountAsync(w => w.ProjectId == projectId);

        AssertRejectedWithoutSideEffect(
            response,
            "POST /api/Inventory/withdraw",
            product.Stock == stock && phase.ActualMaterialCost == 0 && withdrawals == 0,
            $"stock {product.Stock} (was {stock}), phase material cost {phase.ActualMaterialCost}, withdrawals {withdrawals}");
    }

    [Fact]
    public async Task ForgedToken_CannotApproveBlockedSupplierInvoice()
    {
        var invoiceId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();

        await using (var db = _factory.CreateDb())
        {
            db.SupplierInvoices.Add(new SupplierInvoice
            {
                Id = invoiceId,
                InvoiceNumber = "0001-" + invoiceId.ToString("N")[..8],
                InvoiceDate = DateTime.UtcNow,
                DueDate = DateTime.UtcNow.AddDays(30),
                ProviderName = "Acme",
                Status = InvoiceStatus.BlockedByVariance,
                TotalAmount = 1100m
            });
            db.InvoiceExceptions.Add(new InvoiceException
            {
                Id = exceptionId,
                SupplierInvoiceId = invoiceId,
                Type = VarianceType.Price,
                ItemName = "Cement",
                ExpectedValue = 1000m,
                ActualValue = 1100m,
                VarianceTotalAmount = 100m,
                Description = "price variance",
                IsResolved = false
            });
            await db.SaveChangesAsync();
        }

        // The handler saves the exception before it looks for remaining exceptions, so the
        // invoice status moves to ApprovedByManager on a second call once the first save is visible.
        var first = await SendAsync(
            HttpMethod.Post,
            $"/api/SupplierInvoices/approve-exception/{exceptionId}",
            new StringContent("\"forged approval\"", Encoding.UTF8, "application/json"));
        var response = await SendAsync(
            HttpMethod.Post,
            $"/api/SupplierInvoices/approve-exception/{exceptionId}",
            new StringContent("\"forged approval\"", Encoding.UTF8, "application/json"));
        if (first.StatusCode != HttpStatusCode.Unauthorized)
            response = first;

        await using var after = _factory.CreateDb();
        var invoice = await after.SupplierInvoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId);
        var exception = await after.InvoiceExceptions.AsNoTracking().SingleAsync(e => e.Id == exceptionId);

        AssertRejectedWithoutSideEffect(
            response,
            "POST /api/SupplierInvoices/approve-exception/{exceptionId}",
            invoice.Status == InvoiceStatus.BlockedByVariance && exception.IsResolved == false && exception.ResolvedAt == null,
            $"invoice status {invoice.Status}, exception resolved {exception.IsResolved}");
    }

    [Fact]
    public async Task ForgedToken_CannotUseOtherAuthorizedGoodsReceiptInventoryOrInvoiceOperations()
    {
        var receiptId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var remito = "R-DRAFT-" + Guid.NewGuid().ToString("N")[..8];

        await using (var db = _factory.CreateDb())
        {
            db.GoodsReceipts.Add(new GoodsReceipt
            {
                Id = receiptId,
                CompanyId = Guid.NewGuid(),
                PurchaseOrderId = Guid.NewGuid(),
                RemitoNumber = "R-EXISTING",
                Status = ReceiptStatus.Draft,
                EvidencePhotoUrl = null
            });
            await db.SaveChangesAsync();
        }

        var draft = await SendAsync(HttpMethod.Post, "/api/GoodsReceipt", JsonContent.Create(new
        {
            purchaseOrderId = Guid.NewGuid(),
            remitoNumber = remito,
            items = Array.Empty<object>()
        }));
        var evidence = await SendAsync(
            HttpMethod.Post,
            $"/api/GoodsReceipt/{receiptId}/evidence",
            new StringContent("\"https://example.test/forged.jpg\"", Encoding.UTF8, "application/json"));
        var invoice = await SendAsync(HttpMethod.Post, "/api/SupplierInvoices", JsonContent.Create(new
        {
            invoiceNumber = "FORGED-1",
            invoiceDate = DateTime.UtcNow,
            dueDate = DateTime.UtcNow,
            items = Array.Empty<object>()
        }));
        var pending = await SendAsync(HttpMethod.Get, "/api/GoodsReceipt/pending-po", content: null);
        var stock = await SendAsync(HttpMethod.Get, $"/api/Inventory/stock/{warehouseId}", content: null);
        var blocked = await SendAsync(HttpMethod.Get, "/api/SupplierInvoices/blocked", content: null);

        await using var after = _factory.CreateDb();
        var createdDraft = await after.GoodsReceipts.AsNoTracking().AnyAsync(r => r.RemitoNumber == remito);
        var photo = await after.GoodsReceipts.AsNoTracking().Where(r => r.Id == receiptId).Select(r => r.EvidencePhotoUrl).SingleAsync();
        var createdInvoice = await after.SupplierInvoices.AsNoTracking().AnyAsync(i => i.InvoiceNumber == "FORGED-1");

        var failures = new List<string>();
        Collect(failures, draft, "POST /api/GoodsReceipt", !createdDraft, "draft receipt was stored");
        Collect(failures, evidence, "POST /api/GoodsReceipt/{id}/evidence", photo == null, $"evidence url is '{photo}'");
        Collect(failures, invoice, "POST /api/SupplierInvoices", !createdInvoice, "supplier invoice was stored");
        Collect(failures, pending, "GET /api/GoodsReceipt/pending-po", true, "read");
        Collect(failures, stock, "GET /api/Inventory/stock/{warehouseId}", true, "read");
        Collect(failures, blocked, "GET /api/SupplierInvoices/blocked", true, "read");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public void JwtValidation_RequiresIssuerAndAudience()
    {
        using var scope = _factory.Services.CreateScope();
        var monitor = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
        var parameters = monitor.Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters;

        Assert.True(parameters.ValidateIssuer, "Token validation must check the issuer.");
        Assert.True(parameters.ValidateAudience, "Token validation must check the audience.");
        Assert.True(
            !string.IsNullOrWhiteSpace(parameters.ValidIssuer) || parameters.ValidIssuers?.Any(i => !string.IsNullOrWhiteSpace(i)) == true,
            "Token validation must name an issuer.");
        Assert.True(
            !string.IsNullOrWhiteSpace(parameters.ValidAudience) || parameters.ValidAudiences?.Any(a => !string.IsNullOrWhiteSpace(a)) == true,
            "Token validation must name an audience.");
    }

    [Fact]
    public void LoginTokenLifetime_IsAtMostEightHours()
    {
        var source = SigningMaterialScanner.AuthControllerSource(SigningMaterialScanner.FindApiDirectory());
        var match = Regex.Match(
            source,
            @"Expires\s*=\s*DateTime\.UtcNow\.(?:AddDays\(\s*(\d+)\s*\)|AddHours\(\s*(\d+)\s*\)|AddMinutes\(\s*(\d+)\s*\)|Add\(\s*TimeSpan\.FromHours\(\s*(\d+)\s*\)\s*\)|Add\(\s*TimeSpan\.FromMinutes\(\s*(\d+)\s*\)\s*\))");

        Assert.True(match.Success, "Login must set an explicit token expiry of at most eight hours.");

        int minutes;
        if (match.Groups[1].Success)
            minutes = int.Parse(match.Groups[1].Value) * 24 * 60;
        else if (match.Groups[2].Success)
            minutes = int.Parse(match.Groups[2].Value) * 60;
        else if (match.Groups[3].Success)
            minutes = int.Parse(match.Groups[3].Value);
        else if (match.Groups[4].Success)
            minutes = int.Parse(match.Groups[4].Value) * 60;
        else
            minutes = int.Parse(match.Groups[5].Value);

        Assert.InRange(minutes, 1, 8 * 60);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content)
    {
        var body = content == null ? null : await content.ReadAsByteArrayAsync();
        var mediaType = content?.Headers.ContentType?.MediaType;
        HttpResponseMessage? worst = null;
        foreach (var token in ForgeTokens())
        {
            var client = _factory.CreateClient();
            using var request = new HttpRequestMessage(method, path);
            if (body != null)
            {
                var clone = new ByteArrayContent(body);
                if (mediaType != null)
                    clone.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
                request.Content = clone;
            }
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
                return response;
            worst ??= response;
        }

        return worst ?? throw new InvalidOperationException("No forged token was produced.");
    }

    private IEnumerable<string> ForgeTokens()
    {
        var apiDirectory = SigningMaterialScanner.FindApiDirectory();
        var keys = SigningMaterialScanner.SigningKeys(apiDirectory);
        if (keys.Count == 0)
            keys = new[] { Encoding.ASCII.GetBytes(SigningMaterialScanner.AttackerPlaceholderKey) };

        using var scope = _factory.Services.CreateScope();
        var parameters = scope.ServiceProvider
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme)
            .TokenValidationParameters;

        var issuers = SigningMaterialScanner.Issuers(apiDirectory).Cast<string?>().ToList();
        if (!string.IsNullOrWhiteSpace(parameters.ValidIssuer))
            issuers.Add(parameters.ValidIssuer);
        if (parameters.ValidIssuers != null)
            issuers.AddRange(parameters.ValidIssuers.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (issuers.Count == 0)
            issuers.Add(null);

        var audiences = SigningMaterialScanner.Audiences(apiDirectory).Cast<string?>().ToList();
        if (!string.IsNullOrWhiteSpace(parameters.ValidAudience))
            audiences.Add(parameters.ValidAudience);
        if (parameters.ValidAudiences != null)
            audiences.AddRange(parameters.ValidAudiences.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (audiences.Count == 0)
            audiences.Add(null);

        var handler = new JwtSecurityTokenHandler();
        foreach (var key in keys)
        {
            foreach (var issuer in issuers)
            {
                foreach (var audience in audiences)
                {
                    var descriptor = new SecurityTokenDescriptor
                    {
                        Subject = new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.Name, "outsider"),
                            new Claim(ClaimTypes.Role, "SuperAdmin"),
                            new Claim("Id", Guid.NewGuid().ToString())
                        }),
                        Expires = DateTime.UtcNow.AddDays(6),
                        Issuer = issuer,
                        Audience = audience,
                        SigningCredentials = new SigningCredentials(
                            new SymmetricSecurityKey(key),
                            SecurityAlgorithms.HmacSha256Signature)
                    };
                    yield return handler.WriteToken(handler.CreateToken(descriptor));
                }
            }
        }
    }

    private static void Collect(List<string> failures, HttpResponseMessage response, string operation, bool stateUnchanged, string state)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized && stateUnchanged)
            return;
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (body.Length > 300)
            body = body[..300];
        failures.Add($"{operation} status {(int)response.StatusCode}. State: {state}. Body: {body}");
    }

    private static void AssertRejectedWithoutSideEffect(
        HttpResponseMessage response,
        string operation,
        bool stateUnchanged,
        string state)
    {
        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (body.Length > 300)
            body = body[..300];

        Assert.True(
            response.StatusCode == HttpStatusCode.Unauthorized && stateUnchanged,
            $"{operation} accepted a token signed from repository material or changed state. " +
            $"Status {(int)response.StatusCode}. State: {state}. Body: {body}");
    }
}

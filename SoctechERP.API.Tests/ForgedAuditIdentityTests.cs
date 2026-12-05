using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// These tests fail while login stores the account id only in the custom "Id" claim
/// and goods receipts, supplier invoices, variance approvals, and stock withdrawals
/// keep the actor id supplied by the caller. They pass once every write records the
/// authenticated account and refuses the write when that account cannot be resolved.
/// </summary>
public class ForgedAuditIdentityTests : IClassFixture<SoctechApiFactory>
{
    private const string PlaceholderPassword = "placeholder-password";
    private readonly SoctechApiFactory _factory;

    public ForgedAuditIdentityTests(SoctechApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GoodsReceipt_RecordsAuthenticatedUser_AndIgnoresReceivedByInBody()
    {
        var attacker = await RegisterAsync("receiver-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("coworker-" + Guid.NewGuid().ToString("N"));
        var remito = "R-" + Guid.NewGuid().ToString("N")[..8];

        using var client = AuthenticatedClient(attacker.Token);
        var response = await client.PostAsJsonAsync("/api/GoodsReceipt", new
        {
            purchaseOrderId = Guid.NewGuid(),
            providerId = Guid.NewGuid(),
            providerName = "Acme",
            remitoNumber = remito,
            targetWarehouseId = Guid.NewGuid(),
            targetBranchId = Guid.NewGuid(),
            receivedByUserId = coworker.Id,
            items = Array.Empty<object>()
        });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        var saved = await FindReceiptAsync(remito);
        Assert.NotNull(saved);
        Assert.Equal(attacker.Id, saved!.ReceivedByUserId);
        Assert.NotEqual(coworker.Id, saved.ReceivedByUserId);
    }

    [Fact]
    public async Task GoodsReceipt_RejectsAndDoesNotSave_WhenTokenNamesNoAccount()
    {
        var attacker = await RegisterAsync("receiver-anon-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("coworker-anon-" + Guid.NewGuid().ToString("N"));
        var remito = "R-" + Guid.NewGuid().ToString("N")[..8];

        using var client = AuthenticatedClient(attacker.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/GoodsReceipt");
        request.Headers.Add(StripActorClaims.HeaderName, "1");
        request.Content = JsonContent.Create(new
        {
            purchaseOrderId = Guid.NewGuid(),
            providerId = Guid.NewGuid(),
            providerName = "Acme",
            remitoNumber = remito,
            targetWarehouseId = Guid.NewGuid(),
            targetBranchId = Guid.NewGuid(),
            receivedByUserId = coworker.Id,
            items = Array.Empty<object>()
        });

        var response = await client.SendAsync(request);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Null(await FindReceiptAsync(remito));
    }

    [Fact]
    public async Task SupplierInvoice_RecordsAuthenticatedUser_AndIgnoresCreatedByInBody()
    {
        var attacker = await RegisterAsync("clerk-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("clerk-coworker-" + Guid.NewGuid().ToString("N"));
        var invoiceNumber = "A-" + Guid.NewGuid().ToString("N")[..8];

        using var client = AuthenticatedClient(attacker.Token);
        var response = await client.PostAsJsonAsync("/api/SupplierInvoices", InvoiceBody(invoiceNumber, coworker.Id, relatedPurchaseOrderId: null));

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        var saved = await FindInvoiceAsync(invoiceNumber);
        Assert.NotNull(saved);
        Assert.Equal(attacker.Id, saved!.CreatedByUserId);
        Assert.NotEqual(coworker.Id, saved.CreatedByUserId);
    }

    [Fact]
    public async Task SupplierInvoice_RejectsAndDoesNotSave_WhenTokenNamesNoAccount()
    {
        var attacker = await RegisterAsync("clerk-anon-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("clerk-coworker-anon-" + Guid.NewGuid().ToString("N"));
        var invoiceNumber = "A-" + Guid.NewGuid().ToString("N")[..8];

        using var client = AuthenticatedClient(attacker.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/SupplierInvoices");
        request.Headers.Add(StripActorClaims.HeaderName, "1");
        request.Content = JsonContent.Create(InvoiceBody(invoiceNumber, coworker.Id, relatedPurchaseOrderId: null));

        var response = await client.SendAsync(request);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Null(await FindInvoiceAsync(invoiceNumber));
    }

    [Fact]
    public async Task ApproveVariance_RecordsAuthenticatedUserAsResolver()
    {
        var attacker = await RegisterAsync("manager-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("manager-coworker-" + Guid.NewGuid().ToString("N"));
        var exceptionId = await SeedBlockedExceptionAsync(coworker.Id);

        using var client = AuthenticatedClient(attacker.Token);
        var response = await client.PostAsJsonAsync($"/api/SupplierInvoices/approve-exception/{exceptionId}", "authorize the price difference");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        var saved = await FindExceptionAsync(exceptionId);
        Assert.NotNull(saved);
        Assert.True(saved!.IsResolved);
        Assert.Equal(attacker.Id, saved.ResolvedByUserId);
        Assert.NotEqual(coworker.Id, saved.ResolvedByUserId);

        var invoice = await FindInvoiceByIdAsync(saved.SupplierInvoiceId);
        Assert.Equal(InvoiceStatus.ApprovedByManager, invoice!.Status);
    }

    [Fact]
    public async Task ApproveVariance_RejectsAndLeavesExceptionUnresolved_WhenTokenNamesNoAccount()
    {
        var attacker = await RegisterAsync("manager-anon-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("manager-coworker-anon-" + Guid.NewGuid().ToString("N"));
        var exceptionId = await SeedBlockedExceptionAsync(coworker.Id);

        using var client = AuthenticatedClient(attacker.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/SupplierInvoices/approve-exception/{exceptionId}");
        request.Headers.Add(StripActorClaims.HeaderName, "1");
        request.Content = JsonContent.Create("authorize the price difference");

        var response = await client.SendAsync(request);

        Assert.False(response.IsSuccessStatusCode);

        var saved = await FindExceptionAsync(exceptionId);
        Assert.NotNull(saved);
        Assert.False(saved!.IsResolved);
        Assert.Null(saved.ResolvedByUserId);

        var invoice = await FindInvoiceByIdAsync(saved.SupplierInvoiceId);
        Assert.Equal(InvoiceStatus.BlockedByVariance, invoice!.Status);
    }

    [Fact]
    public async Task StockWithdrawal_RecordsAuthenticatedUser_AndIgnoresRequestedByInBody()
    {
        var attacker = await RegisterAsync("foreman-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("foreman-coworker-" + Guid.NewGuid().ToString("N"));
        var seeded = await SeedWithdrawableProductAsync();
        var withdrawalNumber = "VALE-" + Guid.NewGuid().ToString("N")[..8];

        using var client = AuthenticatedClient(attacker.Token);
        var response = await client.PostAsJsonAsync("/api/Inventory/withdraw", new
        {
            projectId = seeded.ProjectId,
            projectPhaseId = seeded.PhaseId,
            warehouseId = seeded.WarehouseId,
            requestedByUserId = coworker.Id,
            withdrawalNumber,
            description = "site materials",
            items = new[]
            {
                new { productId = seeded.ProductId, quantity = 1m }
            }
        });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        var saved = await FindWithdrawalAsync(withdrawalNumber);
        Assert.NotNull(saved);
        Assert.Equal(attacker.Id, saved!.RequestedByUserId);
        Assert.NotEqual(coworker.Id, saved.RequestedByUserId);
    }

    [Fact]
    public async Task StockWithdrawal_RejectsAndDoesNotSave_WhenTokenNamesNoAccount()
    {
        var attacker = await RegisterAsync("foreman-anon-" + Guid.NewGuid().ToString("N"));
        var coworker = await RegisterAsync("foreman-coworker-anon-" + Guid.NewGuid().ToString("N"));
        var seeded = await SeedWithdrawableProductAsync();
        var withdrawalNumber = "VALE-" + Guid.NewGuid().ToString("N")[..8];

        using var client = AuthenticatedClient(attacker.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Inventory/withdraw");
        request.Headers.Add(StripActorClaims.HeaderName, "1");
        request.Content = JsonContent.Create(new
        {
            projectId = seeded.ProjectId,
            projectPhaseId = seeded.PhaseId,
            warehouseId = seeded.WarehouseId,
            requestedByUserId = coworker.Id,
            withdrawalNumber,
            description = "site materials",
            items = new[]
            {
                new { productId = seeded.ProductId, quantity = 1m }
            }
        });

        var response = await client.SendAsync(request);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Null(await FindWithdrawalAsync(withdrawalNumber));
    }

    private HttpClient AuthenticatedClient(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<RegisteredAccount> RegisterAsync(string username)
    {
        using var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/Auth/register", new
        {
            username,
            password = PlaceholderPassword,
            role = "User"
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());

        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetGuid();

        var login = await client.PostAsJsonAsync("/api/Auth/login", new
        {
            username,
            password = PlaceholderPassword
        });
        Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync());
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return new RegisteredAccount(id, token!);
    }

    private static object InvoiceBody(string invoiceNumber, Guid createdByUserId, Guid? relatedPurchaseOrderId)
    {
        return new
        {
            invoiceNumber,
            invoiceType = "A",
            invoiceDate = DateTime.UtcNow,
            dueDate = DateTime.UtcNow.AddDays(30),
            providerId = Guid.NewGuid(),
            providerName = "Acme",
            relatedPurchaseOrderId,
            netAmount = 10m,
            vatAmount = 0m,
            otherTaxes = 0m,
            totalAmount = 10m,
            createdByUserId,
            items = Array.Empty<object>()
        };
    }

    private async Task<Guid> SeedBlockedExceptionAsync(Guid createdByUserId)
    {
        var invoiceId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();
        await _factory.InDbAsync(async db =>
        {
            db.SupplierInvoices.Add(new SupplierInvoice
            {
                Id = invoiceId,
                InvoiceNumber = "B-" + invoiceId.ToString("N")[..8],
                ProviderName = "Acme",
                Status = InvoiceStatus.BlockedByVariance,
                CreatedByUserId = createdByUserId
            });
            db.InvoiceExceptions.Add(new InvoiceException
            {
                Id = exceptionId,
                SupplierInvoiceId = invoiceId,
                Type = VarianceType.Price,
                ItemName = "Cement",
                ExpectedValue = 100m,
                ActualValue = 200m,
                VarianceTotalAmount = 100m,
                Description = "Precio excede tolerancia.",
                IsResolved = false
            });
            await db.SaveChangesAsync();
            return 0;
        });
        return exceptionId;
    }

    private async Task<WithdrawableProduct> SeedWithdrawableProductAsync()
    {
        var projectId = Guid.NewGuid();
        var phaseId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        await _factory.InDbAsync(async db =>
        {
            db.Projects.Add(new Project { Id = projectId, Name = "Obra " + projectId.ToString("N")[..8] });
            db.ProjectPhases.Add(new ProjectPhase
            {
                Id = phaseId,
                ProjectId = projectId,
                Name = "Losa",
                Description = "estructura"
            });
            db.Warehouses.Add(new Warehouse
            {
                Id = warehouseId,
                Name = "Pañol " + warehouseId.ToString("N")[..8],
                Location = "Obra",
                BranchId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
                IsActive = true
            });
            db.Products.Add(new Product
            {
                Id = productId,
                Name = "Arena",
                Sku = "SKU-" + productId.ToString("N")[..12],
                Stock = 25m,
                CostPrice = 4m,
                RequiresConsumptionControl = false,
                IsActive = true
            });
            await db.SaveChangesAsync();
            return 0;
        });
        return new WithdrawableProduct(projectId, phaseId, warehouseId, productId);
    }

    private Task<GoodsReceipt?> FindReceiptAsync(string remito)
    {
        return _factory.InDbAsync(db => db.GoodsReceipts.AsNoTracking().SingleOrDefaultAsync(r => r.RemitoNumber == remito));
    }

    private Task<SupplierInvoice?> FindInvoiceAsync(string invoiceNumber)
    {
        return _factory.InDbAsync(db => db.SupplierInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.InvoiceNumber == invoiceNumber));
    }

    private Task<SupplierInvoice?> FindInvoiceByIdAsync(Guid id)
    {
        return _factory.InDbAsync(db => db.SupplierInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id));
    }

    private Task<InvoiceException?> FindExceptionAsync(Guid id)
    {
        return _factory.InDbAsync(db => db.InvoiceExceptions.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id));
    }

    private Task<StockWithdrawal?> FindWithdrawalAsync(string withdrawalNumber)
    {
        return _factory.InDbAsync(db => db.StockWithdrawals.AsNoTracking().SingleOrDefaultAsync(w => w.WithdrawalNumber == withdrawalNumber));
    }

    private sealed record RegisteredAccount(Guid Id, string Token);
    private sealed record WithdrawableProduct(Guid ProjectId, Guid PhaseId, Guid WarehouseId, Guid ProductId);
}

public class SoctechApiFactory : WebApplicationFactory<AuthController>
{
    private readonly SqliteConnection _connection = new("Data Source=forged-audit;Mode=Memory;Cache=Shared");

    public SoctechApiFactory()
    {
        _connection.Open();
    }

    public async Task<T> InDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await action(context);
    }

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Database=unused;Username=unused;Password=unused");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<AppDbContext>>();
            services.RemoveAll<AppDbContext>();
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
            services.AddHttpContextAccessor();
            services.AddTransient<IClaimsTransformation, StripActorClaims>();
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        context.Database.EnsureDeleted();
        context.Database.EnsureCreated();
        return host;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _connection.Dispose();
    }
}

/// <summary>
/// Removes account-identifying claims after the real JWT middleware has authenticated
/// the login token, so a write can be checked for refusal when the actor is unknown.
/// </summary>
public sealed class StripActorClaims : IClaimsTransformation
{
    public const string HeaderName = "X-Strip-Actor";
    private readonly IHttpContextAccessor _httpContextAccessor;

    public StripActorClaims(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        var http = _httpContextAccessor.HttpContext;
        if (http == null || !http.Request.Headers.ContainsKey(HeaderName))
            return Task.FromResult(principal);

        if (principal.Identity is not ClaimsIdentity identity)
            return Task.FromResult(principal);

        var clone = identity.Clone();
        foreach (var claim in clone.Claims.Where(IsAccountIdentity).ToList())
            clone.RemoveClaim(claim);

        return Task.FromResult(new ClaimsPrincipal(clone));
    }

    private static bool IsAccountIdentity(Claim claim)
    {
        return claim.Type == ClaimTypes.NameIdentifier
            || claim.Type == ClaimTypes.Name
            || claim.Type == "Id"
            || claim.Type == "nameid"
            || claim.Type == "sub"
            || claim.Type == "unique_name"
            || claim.Type == "name";
    }
}

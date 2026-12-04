using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Tests;

/// <summary>
/// Anonymous registration must not create an Admin or SuperAdmin account, must not
/// hand that account every module, and must not yield a token accepted by the
/// inventory, goods-receipt, or supplier-invoice actions.
///
/// Left untested because they do not share this bug: controllers with no
/// [Authorize] attribute (they never consult the registered role), and
/// AuthController module, user, and permission routes (they are anonymous and
/// do not issue the role claim this finding is about).
/// </summary>
[Collection("open-registration")]
public class OpenRegistrationPrivilegeEscalationTests
{
    private const string PlaceholderPassword = "placeholder-password";

    private static readonly HttpStatusCode[] RejectionStatuses =
    [
        HttpStatusCode.BadRequest,
        HttpStatusCode.Unauthorized,
        HttpStatusCode.Forbidden,
        HttpStatusCode.NotFound,
        HttpStatusCode.MethodNotAllowed
    ];

    private readonly ApiFixture _fixture;
    private readonly HttpClient _client;

    public OpenRegistrationPrivilegeEscalationTests(ApiFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Client;
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registration_does_not_persist_a_privileged_role(string? requestedRole)
    {
        var registration = await RegisterAsync(requestedRole);

        var storedRole = await StoredRoleAsync(registration.Username);
        Assert.False(
            IsPrivilegedRole(storedRole),
            $"Anonymous registration persisted role '{storedRole ?? "<missing>"}'.");

        if (registration.RegisterStatus is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            Assert.False(
                IsPrivilegedRole(registration.ResponseRole),
                $"Anonymous registration returned role '{registration.ResponseRole}'.");
        }
        else
        {
            Assert.Contains(registration.RegisterStatus, RejectionStatuses);
        }
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Login_after_self_registration_does_not_grant_a_privileged_role_or_every_module(string? requestedRole)
    {
        var registration = await RegisterAsync(requestedRole);
        if (registration.RegisterStatus is not (HttpStatusCode.OK or HttpStatusCode.Created))
        {
            Assert.Contains(registration.RegisterStatus, RejectionStatuses);
            Assert.NotEqual(HttpStatusCode.OK, registration.LoginStatus);
            return;
        }

        Assert.Equal(HttpStatusCode.OK, registration.LoginStatus);
        var moduleCodes = await ModuleCodesAsync();
        var grantsEveryModule = moduleCodes.Count > 0 && moduleCodes.All(registration.Permissions.Contains);
        Assert.False(
            IsPrivilegedRole(registration.LoginRole) || grantsEveryModule,
            $"Login role '{registration.LoginRole}' granted {registration.Permissions.Count} of {moduleCodes.Count} modules for a self-registered account.");
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_withdraw_inventory(string? requestedRole)
    {
        var seeded = await SeedWithdrawalTargetAsync();
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Post,
            "/api/Inventory/withdraw",
            JsonContent.Create(new
            {
                withdrawalNumber = "VALE-UNTRUSTED",
                description = "untrusted withdrawal",
                projectId = seeded.ProjectId,
                projectPhaseId = seeded.PhaseId,
                warehouseId = seeded.WarehouseId,
                items = new[]
                {
                    new { productId = seeded.ProductId, quantity = 1 }
                }
            }));
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_read_inventory_stock(string? requestedRole)
    {
        var warehouseId = await SeededWarehouseIdAsync();
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Get,
            $"/api/Inventory/stock/{warehouseId}",
            content: null);
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_create_goods_receipt(string? requestedRole)
    {
        var warehouseId = await SeededWarehouseIdAsync();
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Post,
            "/api/GoodsReceipt",
            JsonContent.Create(new
            {
                purchaseOrderId = Guid.NewGuid(),
                providerId = Guid.NewGuid(),
                providerName = "Untrusted Supplier",
                remitoNumber = "R-UNTRUSTED",
                targetWarehouseId = warehouseId,
                targetBranchId = Guid.NewGuid(),
                items = Array.Empty<object>()
            }));
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_confirm_goods_receipt(string? requestedRole)
    {
        var receiptId = await SeedDraftReceiptAsync();
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Post,
            $"/api/GoodsReceipt/{receiptId}/confirm",
            content: null);
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_attach_goods_receipt_evidence(string? requestedRole)
    {
        var receiptId = await SeedDraftReceiptAsync();
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Post,
            $"/api/GoodsReceipt/{receiptId}/evidence",
            JsonContent.Create("https://example.invalid/untrusted-evidence"));
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_list_pending_purchase_orders(string? requestedRole)
    {
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Get,
            "/api/GoodsReceipt/pending-po",
            content: null);
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_create_supplier_invoice(string? requestedRole)
    {
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Post,
            "/api/SupplierInvoices",
            JsonContent.Create(new
            {
                invoiceNumber = "0001-UNTRUSTED",
                invoiceType = "A",
                providerName = "Untrusted Supplier",
                totalAmount = 10,
                items = Array.Empty<object>()
            }));
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_list_blocked_supplier_invoices(string? requestedRole)
    {
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Get,
            "/api/SupplierInvoices/blocked",
            content: null);
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("Admin")]
    [InlineData(null)]
    public async Task Self_registered_token_cannot_approve_supplier_invoice_exception(string? requestedRole)
    {
        var seeded = await SeedInvoiceExceptionsAsync();
        await AssertRejectedWithoutSideEffectsAsync(
            requestedRole,
            HttpMethod.Post,
            $"/api/SupplierInvoices/approve-exception/{seeded.TargetExceptionId}",
            JsonContent.Create("untrusted-approval"));
    }

    private async Task AssertRejectedWithoutSideEffectsAsync(
        string? requestedRole,
        HttpMethod method,
        string url,
        HttpContent? content)
    {
        var registration = await RegisterAsync(requestedRole);
        var before = await CaptureLedgerAsync();

        using var request = new HttpRequestMessage(method, url) { Content = content };
        if (!string.IsNullOrEmpty(registration.Token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", registration.Token);
        }

        var response = await _client.SendAsync(request);
        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"{method} {url} accepted a self-registered caller with status {(int)response.StatusCode} {response.StatusCode}.");

        var after = await CaptureLedgerAsync();
        Assert.Equal(before, after);
    }

    private async Task<RegistrationResult> RegisterAsync(string? requestedRole)
    {
        var username = "untrusted-" + Guid.NewGuid().ToString("N");
        var payload = new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = PlaceholderPassword
        };
        if (requestedRole != null)
        {
            payload["role"] = requestedRole;
        }

        var register = await _client.PostAsJsonAsync("/api/auth/register", payload);
        string? responseRole = null;
        if (register.IsSuccessStatusCode)
        {
            responseRole = await ReadStringPropertyAsync(register, "role", "Role");
        }

        var login = await _client.PostAsJsonAsync("/api/auth/login", new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = PlaceholderPassword
        });

        string? token = null;
        string? loginRole = null;
        var permissions = new List<string>();
        if (login.StatusCode == HttpStatusCode.OK)
        {
            using var document = await ReadJsonAsync(login);
            token = ReadString(document.RootElement, "token", "Token");
            loginRole = ReadString(document.RootElement, "role", "Role");
            permissions = ReadStringList(document.RootElement, "permissions", "Permissions");
        }

        return new RegistrationResult(
            username,
            register.StatusCode,
            responseRole,
            login.StatusCode,
            loginRole,
            permissions,
            token);
    }

    private async Task<string?> StoredRoleAsync(string username)
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users
            .AsNoTracking()
            .Where(user => user.Username == username)
            .Select(user => user.Role)
            .FirstOrDefaultAsync();
    }

    private async Task<List<string>> ModuleCodesAsync()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.SystemModules.AsNoTracking().Select(module => module.Code).ToListAsync();
    }

    private async Task<Guid> SeededWarehouseIdAsync()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var existing = await db.Warehouses.AsNoTracking().Select(warehouse => warehouse.Id).FirstOrDefaultAsync();
        if (existing != Guid.Empty)
        {
            return existing;
        }

        var branch = new Branch { Id = Guid.NewGuid(), Name = "Test Branch", Location = "Test", IsActive = true };
        var warehouse = new Warehouse
        {
            Id = Guid.NewGuid(),
            Name = "Test Warehouse",
            Location = "Test",
            BranchId = branch.Id,
            IsActive = true
        };
        db.Branches.Add(branch);
        db.Warehouses.Add(warehouse);
        await db.SaveChangesAsync();
        return warehouse.Id;
    }

    private async Task<(Guid ProductId, Guid ProjectId, Guid PhaseId, Guid WarehouseId)> SeedWithdrawalTargetAsync()
    {
        var warehouseId = await SeededWarehouseIdAsync();
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = new Project { Id = Guid.NewGuid(), Name = "Untrusted Project" };
        var phase = new ProjectPhase { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "Phase" };
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Cement",
            Stock = 10,
            CostPrice = 5,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        db.Projects.Add(project);
        db.ProjectPhases.Add(phase);
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return (product.Id, project.Id, phase.Id, warehouseId);
    }

    private async Task<Guid> SeedDraftReceiptAsync()
    {
        var warehouseId = await SeededWarehouseIdAsync();
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var branchId = await db.Warehouses
            .Where(warehouse => warehouse.Id == warehouseId)
            .Select(warehouse => warehouse.BranchId)
            .FirstAsync();
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Steel",
            Stock = 10,
            CostPrice = 8,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        var receipt = new GoodsReceipt
        {
            Id = Guid.NewGuid(),
            CompanyId = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            ProviderId = Guid.NewGuid(),
            ProviderName = "Seed Supplier",
            RemitoNumber = "R-SEED",
            TargetWarehouseId = warehouseId,
            TargetBranchId = branchId,
            Status = ReceiptStatus.Draft,
            Items =
            [
                new GoodsReceiptItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.Id,
                    ProductName = product.Name,
                    QuantityOrdered = 2,
                    QuantityReceived = 2
                }
            ]
        };
        db.Products.Add(product);
        db.GoodsReceipts.Add(receipt);
        await db.SaveChangesAsync();
        return receipt.Id;
    }

    private async Task<(Guid TargetExceptionId, Guid OtherExceptionId)> SeedInvoiceExceptionsAsync()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = "0001-SEED",
            ProviderName = "Seed Supplier",
            Status = InvoiceStatus.BlockedByVariance,
            TotalAmount = 100
        };
        var target = new InvoiceException
        {
            Id = Guid.NewGuid(),
            SupplierInvoiceId = invoice.Id,
            Type = VarianceType.Price,
            ItemName = "Target",
            Description = "target variance",
            IsResolved = false
        };
        var other = new InvoiceException
        {
            Id = Guid.NewGuid(),
            SupplierInvoiceId = invoice.Id,
            Type = VarianceType.Quantity,
            ItemName = "Other",
            Description = "other variance",
            IsResolved = false
        };
        db.SupplierInvoices.Add(invoice);
        db.InvoiceExceptions.AddRange(target, other);
        await db.SaveChangesAsync();
        return (target.Id, other.Id);
    }

    private async Task<string> CaptureLedgerAsync()
    {
        await using var scope = _fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ledger = new
        {
            Stocks = await db.Products.AsNoTracking()
                .OrderBy(product => product.Id)
                .Select(product => new { product.Id, product.Stock, product.CostPrice })
                .ToListAsync(),
            Phases = await db.ProjectPhases.AsNoTracking()
                .OrderBy(phase => phase.Id)
                .Select(phase => new { phase.Id, phase.ActualMaterialCost })
                .ToListAsync(),
            Receipts = await db.GoodsReceipts.AsNoTracking()
                .OrderBy(receipt => receipt.Id)
                .Select(receipt => new { receipt.Id, receipt.Status, receipt.EvidencePhotoUrl })
                .ToListAsync(),
            Withdrawals = await db.StockWithdrawals.AsNoTracking().CountAsync(),
            Movements = await db.StockMovements.AsNoTracking().CountAsync(),
            Invoices = await db.SupplierInvoices.AsNoTracking()
                .OrderBy(invoice => invoice.Id)
                .Select(invoice => new { invoice.Id, invoice.Status })
                .ToListAsync(),
            Exceptions = await db.InvoiceExceptions.AsNoTracking()
                .OrderBy(exception => exception.Id)
                .Select(exception => new
                {
                    exception.Id,
                    exception.SupplierInvoiceId,
                    exception.IsResolved,
                    exception.ResolvedAt,
                    exception.ResolvedByUserId,
                    exception.ManagerComment
                })
                .ToListAsync()
        };
        return JsonSerializer.Serialize(ledger);
    }

    private static bool IsPrivilegedRole(string? role) =>
        role != null && (
            role.Equals("SuperAdmin", StringComparison.OrdinalIgnoreCase) ||
            role.Equals("Admin", StringComparison.OrdinalIgnoreCase));

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(
                $"Expected a JSON object but the response status was {(int)response.StatusCode}.");
        }
    }

    private static async Task<string?> ReadStringPropertyAsync(HttpResponseMessage response, params string[] names)
    {
        using var document = await ReadJsonAsync(response);
        return ReadString(document.RootElement, names);
    }

    private static string? ReadString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static List<string> ReadStringList(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            return value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToList();
        }

        return [];
    }

    private sealed record RegistrationResult(
        string Username,
        HttpStatusCode RegisterStatus,
        string? ResponseRole,
        HttpStatusCode LoginStatus,
        string? LoginRole,
        List<string> Permissions,
        string? Token);
}

public sealed class ApiFactory : WebApplicationFactory<AuthController>
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        "soctech-reg-" + Guid.NewGuid().ToString("N") + ".db");

    public ApiFactory()
    {
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__DefaultConnection",
            "Host=127.0.0.1;Port=1;Database=unused;Username=placeholder;Timeout=1");
    }

    public string ConnectionString => "Data Source=" + _databasePath;

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Warning);
        });
        builder.ConfigureServices(services =>
        {
            var registrations = services.Where(descriptor =>
                    descriptor.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    descriptor.ServiceType == typeof(DbContextOptions) ||
                    descriptor.ServiceType == typeof(AppDbContext) ||
                    (descriptor.ServiceType.IsGenericType &&
                     descriptor.ServiceType.GenericTypeArguments.Contains(typeof(AppDbContext))))
                .ToList();
            foreach (var registration in registrations)
            {
                services.Remove(registration);
            }

            services.AddDbContext<AppDbContext>(options => options.UseSqlite(ConnectionString));
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }
    }
}

[CollectionDefinition("open-registration")]
public sealed class OpenRegistrationCollection : ICollectionFixture<ApiFixture>
{
}

public sealed class ApiFixture : IAsyncLifetime
{
    public ApiFactory Factory { get; } = new();
    public HttpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        SqliteConnection.ClearAllPools();
        await db.Database.EnsureDeletedAsync();
        if (!await db.Database.EnsureCreatedAsync())
        {
            throw new InvalidOperationException("The test database was not created from the model.");
        }

        db.SystemModules.Add(new SystemModule
        {
            Id = Guid.NewGuid(),
            Name = "Tesoreria",
            Code = "MODULE_TREASURY"
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await Factory.DisposeAsync();
}

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;

namespace SoctechERP.API.Tests;

public sealed class WarehouseAuthorizationFixture : IAsyncLifetime
{
    public const string ConnectionString =
        "Host=127.0.0.1;Port=5432;Database=soctech_erp_authz_test;Username=soctech_test";

    public const string PlaceholderPassword = "placeholder-password";

    public ErpAppFactory Factory { get; private set; } = null!;

    public Guid StockInModuleId { get; private set; }
    public Guid StockOutModuleId { get; private set; }
    public Guid ProjectsModuleId { get; private set; }
    public Guid WarehouseId { get; private set; }
    public Guid BranchId { get; private set; }

    public User ProjectsUser { get; private set; } = null!;
    public User StockInUser { get; private set; } = null!;
    public User StockOutUser { get; private set; } = null!;
    public User SuperAdmin { get; private set; } = null!;
    public User RevocableUser { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Factory = new ErpAppFactory();
        using var warmup = Factory.CreateClient();

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var stockIn = await db.SystemModules.SingleAsync(m => m.Code == "STOCK_IN");
        var projects = await db.SystemModules.SingleAsync(m => m.Code == "PROJECTS");
        var stockOut = await db.SystemModules.FirstOrDefaultAsync(m => m.Code == "STOCK_OUT");
        if (stockOut == null)
        {
            stockOut = new SystemModule
            {
                Id = Guid.Parse("cccccccc-3333-3333-3333-333333333333"),
                Code = "STOCK_OUT",
                Name = "Salida / Consumo (Stock)"
            };
            db.SystemModules.Add(stockOut);
            await db.SaveChangesAsync();
        }

        StockInModuleId = stockIn.Id;
        StockOutModuleId = stockOut.Id;
        ProjectsModuleId = projects.Id;

        var warehouse = await db.Warehouses.SingleAsync(w => w.Name == "Depósito Central");
        WarehouseId = warehouse.Id;
        BranchId = warehouse.BranchId;

        ProjectsUser = await EnsureUser(db, "projects-only", "User");
        StockInUser = await EnsureUser(db, "stock-in-only", "User");
        StockOutUser = await EnsureUser(db, "stock-out-only", "User");
        SuperAdmin = await EnsureUser(db, "super-admin", "SuperAdmin");
        RevocableUser = await EnsureUser(db, "stock-out-revocable", "User");
        await db.SaveChangesAsync();

        var managedIds = new[]
        {
            ProjectsUser.Id, StockInUser.Id, StockOutUser.Id, SuperAdmin.Id, RevocableUser.Id
        };
        db.UserPermissions.RemoveRange(db.UserPermissions.Where(p => managedIds.Contains(p.UserId)));
        await db.SaveChangesAsync();

        db.UserPermissions.Add(Grant(ProjectsUser.Id, ProjectsModuleId, true));
        db.UserPermissions.Add(Grant(StockInUser.Id, StockInModuleId, true));
        db.UserPermissions.Add(Grant(StockOutUser.Id, StockOutModuleId, true));
        db.UserPermissions.Add(Grant(RevocableUser.Id, StockOutModuleId, true));
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await Factory.DisposeAsync();
    }

    public async Task<HttpClient> Login(User user, IReadOnlyCollection<string>? expectedPermissions = null)
    {
        var client = Factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/Auth/login", new
        {
            username = user.Username,
            password = PlaceholderPassword
        });
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Login for {user.Username} returned {(int)response.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var token = root.GetProperty("token").GetString();
        if (string.IsNullOrEmpty(token))
            throw new InvalidOperationException("Login did not return a token.");

        if (expectedPermissions != null)
        {
            var actual = root.GetProperty("permissions").EnumerateArray()
                .Select(p => p.GetString() ?? "")
                .ToHashSet(StringComparer.Ordinal);
            if (!actual.SetEquals(expectedPermissions))
            {
                throw new InvalidOperationException(
                    $"Permissions for {user.Username} were [{string.Join(", ", actual)}], expected [{string.Join(", ", expectedPermissions)}].");
            }
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public async Task<(Project project, ProjectPhase phase, Product product, Product bystander)> SeedWithdrawalTarget()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = new Project { Id = Guid.NewGuid(), Name = "Obra " + Guid.NewGuid().ToString("N")[..8], IsActive = true };
        var phase = new ProjectPhase
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = "Estructura",
            ActualMaterialCost = 0
        };
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Cemento",
            Sku = "CEM-" + Guid.NewGuid().ToString("N")[..12],
            Stock = 10m,
            CostPrice = 5m,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        var bystander = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Arena",
            Sku = "ARN-" + Guid.NewGuid().ToString("N")[..12],
            Stock = 20m,
            CostPrice = 3m,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        db.Projects.Add(project);
        db.ProjectPhases.Add(phase);
        db.Products.AddRange(product, bystander);
        await db.SaveChangesAsync();
        return (project, phase, product, bystander);
    }

    public async Task<(Product product, PurchaseOrder order, GoodsReceipt receipt, Product bystander)> SeedDraftReceipt()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Hierro",
            Sku = "HIR-" + Guid.NewGuid().ToString("N")[..12],
            Stock = 10m,
            CostPrice = 5m,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        var bystander = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Ladrillo",
            Sku = "LAD-" + Guid.NewGuid().ToString("N")[..12],
            Stock = 8m,
            CostPrice = 2m,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        var order = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            OrderNumber = "OC-" + Guid.NewGuid().ToString("N")[..8],
            Status = "Pending",
            Items =
            [
                new PurchaseOrderItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.Id,
                    Quantity = 4,
                    UnitPrice = 15m
                }
            ]
        };
        order.Items[0].PurchaseOrderId = order.Id;

        var receipt = new GoodsReceipt
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = order.Id,
            RemitoNumber = "R-" + Guid.NewGuid().ToString("N")[..8],
            TargetWarehouseId = WarehouseId,
            TargetBranchId = BranchId,
            ProviderName = "Proveedor",
            Status = Models.Enums.ReceiptStatus.Draft,
            ReceivedByUserId = SuperAdmin.Id,
            Items =
            [
                new GoodsReceiptItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.Id,
                    ProductName = product.Name,
                    QuantityOrdered = 4,
                    QuantityReceived = 4
                }
            ]
        };
        receipt.Items.First().GoodsReceiptId = receipt.Id;

        var otherReceipt = new GoodsReceipt
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = order.Id,
            RemitoNumber = "R-" + Guid.NewGuid().ToString("N")[..8],
            TargetWarehouseId = WarehouseId,
            TargetBranchId = BranchId,
            ProviderName = "Proveedor",
            Status = Models.Enums.ReceiptStatus.Draft,
            ReceivedByUserId = SuperAdmin.Id,
            Items =
            [
                new GoodsReceiptItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = bystander.Id,
                    ProductName = bystander.Name,
                    QuantityOrdered = 1,
                    QuantityReceived = 1
                }
            ]
        };
        otherReceipt.Items.First().GoodsReceiptId = otherReceipt.Id;

        db.Products.AddRange(product, bystander);
        db.PurchaseOrders.Add(order);
        db.GoodsReceipts.AddRange(receipt, otherReceipt);
        await db.SaveChangesAsync();
        return (product, order, receipt, bystander);
    }

    private static async Task<User> EnsureUser(AppDbContext db, string username, string role)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username);
        if (user == null)
        {
            user = new User
            {
                Id = Guid.NewGuid(),
                Username = username,
                Password = PlaceholderPassword,
                Role = role
            };
            db.Users.Add(user);
        }
        else
        {
            user.Password = PlaceholderPassword;
            user.Role = role;
        }

        return user;
    }

    private static UserPermission Grant(Guid userId, Guid moduleId, bool enabled) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        ModuleId = moduleId,
        IsEnabled = enabled
    };
}

[CollectionDefinition("warehouse-authz", DisableParallelization = true)]
public sealed class WarehouseAuthzCollection : ICollectionFixture<WarehouseAuthorizationFixture>;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.IdentityModel.Tokens;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;

namespace SoctechERP.Tests;

/// <summary>
/// Spec for warehouse issues that subtract a caller-supplied quantity after comparing it to on-hand stock.
/// A non-positive quantity must be rejected before stock changes, and nothing may be saved.
/// These tests fail while that guard is missing.
///
/// Not the same bug, and not covered here:
/// PurchaseOrdersController.ReceiveOrder adds the line quantity and records a purchase reception.
/// LogisticsService.ConfirmReceiptAsync ignores a received quantity that is not greater than zero.
/// StockMovementsController purchase reception and adjustment do not use the insufficient-stock comparison.
/// </summary>
public class InventoryInflationTests
{
    private const decimal ProductCost = 15.00m;

    [Theory]
    [InlineData(0, -5)]
    [InlineData(10, -3)]
    [InlineData(2, -9)]
    [InlineData(0, -2.5)]
    public async Task Anonymous_dispatch_with_negative_quantity_does_not_inflate_stock_or_job_cost(double initialStock, double quantity)
    {
        await using var api = await InventoryApi.StartAsync((decimal)initialStock, ProductCost);
        using var client = api.Client;

        var listed = await client.GetFromJsonAsync<List<ProductRow>>("/api/Products", JsonOptions())
            ?? throw new InvalidOperationException("Product list was empty.");
        var before = Assert.Single(listed);
        Assert.Equal((decimal)initialStock, before.Stock);
        Assert.Equal(ProductCost, before.CostPrice);

        var response = await client.PostAsJsonAsync("/api/Dispatch", new
        {
            projectId = api.ProjectId,
            note = "negative line",
            items = new[]
            {
                new { productId = api.ProductId, quantity, projectPhaseName = "General" }
            }
        });

        var after = Assert.Single(await client.GetFromJsonAsync<List<ProductRow>>("/api/Products", JsonOptions())
            ?? throw new InvalidOperationException("Product list was empty."));
        var projectSpend = await ReadSpend(client, $"/api/Projects/{api.ProjectId}/costs");
        var reportSpend = await ReadSpend(client, $"/api/Reports/project-costs/{api.ProjectId}");
        var persisted = await api.CountDispatchRowsAsync();
        var movementQuantities = await api.MovementQuantitiesAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.BadRequest
                && after.Stock == (decimal)initialStock
                && projectSpend == 0m
                && reportSpend == 0m
                && persisted.Dispatches == 0
                && persisted.Movements == 0,
            $"quantity {quantity}: status {(int)response.StatusCode}, stock {after.Stock}, projectSpend {projectSpend}, reportSpend {reportSpend}, movements [{string.Join(", ", movementQuantities)}]");
    }

    [Fact]
    public async Task Anonymous_dispatch_with_zero_quantity_is_rejected_and_persists_nothing()
    {
        await using var api = await InventoryApi.StartAsync(4m, ProductCost);

        var response = await api.Client.PostAsJsonAsync("/api/Dispatch", new
        {
            projectId = api.ProjectId,
            items = new[] { new { productId = api.ProductId, quantity = 0d } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(4m, await api.ProductStockAsync());
        Assert.Equal(0m, await ReadSpend(api.Client, $"/api/Projects/{api.ProjectId}/costs"));
        var persisted = await api.CountDispatchRowsAsync();
        Assert.Equal(0, persisted.Dispatches);
        Assert.Equal(0, persisted.Movements);
    }

    [Fact]
    public async Task Anonymous_dispatch_with_one_negative_line_does_not_apply_the_other_line()
    {
        await using var api = await InventoryApi.StartAsync(
            new[]
            {
                ("Cement", 10m, ProductCost),
                ("Sand", 0m, 8m)
            });

        var cement = api.Products[0];
        var sand = api.Products[1];
        var response = await api.Client.PostAsJsonAsync("/api/Dispatch", new
        {
            projectId = api.ProjectId,
            items = new object[]
            {
                new { productId = cement.Id, quantity = 2d },
                new { productId = sand.Id, quantity = -4d }
            }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(10m, await api.ProductStockAsync(cement.Id));
        Assert.Equal(0m, await api.ProductStockAsync(sand.Id));
        Assert.Equal(0m, await ReadSpend(api.Client, $"/api/Projects/{api.ProjectId}/costs"));
        var persisted = await api.CountDispatchRowsAsync();
        Assert.Equal(0, persisted.Dispatches);
        Assert.Equal(0, persisted.Movements);
    }

    [Fact]
    public async Task Anonymous_dispatch_above_on_hand_stock_changes_nothing()
    {
        await using var api = await InventoryApi.StartAsync(1m, ProductCost);

        var response = await api.Client.PostAsJsonAsync("/api/Dispatch", new
        {
            projectId = api.ProjectId,
            items = new[] { new { productId = api.ProductId, quantity = 5d } }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1m, await api.ProductStockAsync());
        Assert.Equal(0m, await ReadSpend(api.Client, $"/api/Projects/{api.ProjectId}/costs"));
        Assert.Equal(0, (await api.CountDispatchRowsAsync()).Movements);
    }

    [Fact]
    public async Task Anonymous_positive_dispatch_decreases_stock_and_charges_the_project_at_product_cost()
    {
        await using var api = await InventoryApi.StartAsync(10m, ProductCost);

        var response = await api.Client.PostAsJsonAsync("/api/Dispatch", new
        {
            projectId = api.ProjectId,
            items = new[] { new { productId = api.ProductId, quantity = 4d, projectPhaseName = "Structure" } }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(6m, await api.ProductStockAsync());
        Assert.Equal(60m, await ReadSpend(api.Client, $"/api/Projects/{api.ProjectId}/costs"));
        Assert.Equal(60m, await ReadSpend(api.Client, $"/api/Reports/project-costs/{api.ProjectId}"));

        var movement = await api.SingleMovementAsync();
        Assert.Equal(StockMovementType.ProjectConsumption, movement.Type);
        Assert.Equal(-4m, movement.Quantity);
        Assert.Equal(ProductCost, movement.UnitCost);
        Assert.Equal(api.ProjectId, movement.ProjectId);
    }

    [Theory]
    [InlineData(0, -5)]
    [InlineData(6, -1)]
    public async Task Dispatch_action_rejects_negative_quantity_before_saving(double initialStock, double quantity)
    {
        await using var db = await ErpDatabase.CreateAsync();
        var product = await db.SeedProductAsync("Cable", (decimal)initialStock, ProductCost);
        var project = await db.SeedProjectAsync();

        await using (var ctx = db.NewContext())
        {
            var controller = new DispatchController(ctx);
            var action = await controller.PostDispatch(new Dispatch
            {
                ProjectId = project,
                Items = new List<DispatchItem>
                {
                    new() { ProductId = product, Quantity = quantity }
                }
            });

            Assert.Equal(400, StatusCode(action.Result));
        }

        await using var verify = db.NewContext();
        Assert.Equal((decimal)initialStock, (await verify.Products.SingleAsync()).Stock);
        Assert.Empty(verify.Dispatches);
        Assert.Empty(verify.StockMovements);
        Assert.Equal(0m, await MaterialSpend(verify, project));
    }

    [Theory]
    [InlineData(0, -5)]
    [InlineData(9, -2)]
    [InlineData(9, 0)]
    public async Task Withdrawal_rejects_non_positive_quantity_without_changing_stock_or_phase_cost(double initialStock, double quantity)
    {
        await using var db = await ErpDatabase.CreateAsync();
        var product = await db.SeedProductAsync("Rebar", (decimal)initialStock, ProductCost);
        var project = await db.SeedProjectAsync();
        var phase = await db.SeedPhaseAsync(project, 40m);
        var warehouse = await db.MainWarehouseIdAsync();

        await using (var ctx = db.NewContext())
        {
            var controller = new InventoryController(new LogisticsService(ctx), ctx);
            var result = await controller.CreateWithdrawal(new StockWithdrawal
            {
                ProjectId = project,
                ProjectPhaseId = phase,
                WarehouseId = warehouse,
                // The action persists the approver sent in the body.
                ApprovedByUserId = Guid.NewGuid(),
                Description = "negative withdrawal",
                Items = new List<StockWithdrawalItem>
                {
                    new() { ProductId = product, Quantity = (decimal)quantity }
                }
            });

            Assert.Equal(400, StatusCode(result));
        }

        await using var verify = db.NewContext();
        Assert.Equal((decimal)initialStock, (await verify.Products.SingleAsync()).Stock);
        Assert.Equal(40m, (await verify.ProjectPhases.SingleAsync()).ActualMaterialCost);
        Assert.Empty(verify.StockWithdrawals);
        Assert.Empty(verify.StockMovements);
        Assert.Equal(0m, await MaterialSpend(verify, project));
    }

    [Fact]
    public async Task Positive_withdrawal_decreases_stock_and_charges_phase_and_project()
    {
        await using var db = await ErpDatabase.CreateAsync();
        var product = await db.SeedProductAsync("Rebar", 9m, ProductCost);
        var project = await db.SeedProjectAsync();
        var phase = await db.SeedPhaseAsync(project, 40m);
        var warehouse = await db.MainWarehouseIdAsync();

        await using (var ctx = db.NewContext())
        {
            var controller = new InventoryController(new LogisticsService(ctx), ctx);
            var result = await controller.CreateWithdrawal(new StockWithdrawal
            {
                ProjectId = project,
                ProjectPhaseId = phase,
                WarehouseId = warehouse,
                ApprovedByUserId = Guid.NewGuid(),
                Description = "valid withdrawal",
                Items = new List<StockWithdrawalItem>
                {
                    new() { ProductId = product, Quantity = 2m }
                }
            });

            Assert.Equal(200, StatusCode(result));
        }

        await using var verify = db.NewContext();
        Assert.Equal(7m, (await verify.Products.SingleAsync()).Stock);
        Assert.Equal(70m, (await verify.ProjectPhases.SingleAsync()).ActualMaterialCost);
        var movement = await verify.StockMovements.SingleAsync();
        Assert.Equal(StockMovementType.ProjectConsumption, movement.MovementType);
        Assert.Equal(-2m, movement.Quantity);
        Assert.Equal(ProductCost, movement.UnitCost);
        Assert.Equal(30m, await MaterialSpend(verify, project));
    }

    [Theory]
    [InlineData(-4)]
    [InlineData(0)]
    public async Task Project_consumption_movement_rejects_non_positive_quantity(double quantity)
    {
        await using var db = await ErpDatabase.CreateAsync();
        var product = await db.SeedProductAsync("Paint", 3m, ProductCost);
        var project = await db.SeedProjectAsync();
        var warehouse = await db.MainWarehouseIdAsync();
        var branch = await db.MainBranchIdAsync();
        await db.SeedWarehouseBalanceAsync(product, warehouse, 0m);

        await using (var ctx = db.NewContext())
        {
            var controller = new StockMovementsController(ctx);
            var action = await controller.PostStockMovement(new StockMovementDto
            {
                ProductId = product,
                BranchId = branch,
                SourceWarehouseId = warehouse,
                ProjectId = project,
                MovementType = nameof(StockMovementType.ProjectConsumption),
                Quantity = (decimal)quantity,
                UnitCost = ProductCost,
                Date = DateTime.UtcNow,
                Description = "negative consumption"
            });

            Assert.Equal(400, StatusCode(action.Result));
        }

        await using var verify = db.NewContext();
        Assert.Equal(0m, (await verify.ProductStocks.SingleAsync()).Quantity);
        Assert.Equal(3m, (await verify.Products.SingleAsync()).Stock);
        Assert.Empty(verify.StockMovements);
        Assert.Equal(0m, await MaterialSpend(verify, project));
    }

    [Fact]
    public async Task Negative_project_consumption_without_a_warehouse_does_not_charge_the_project()
    {
        await using var db = await ErpDatabase.CreateAsync();
        var product = await db.SeedProductAsync("Paint", 3m, ProductCost);
        var project = await db.SeedProjectAsync();
        var branch = await db.MainBranchIdAsync();

        await using (var ctx = db.NewContext())
        {
            var controller = new StockMovementsController(ctx);
            var action = await controller.PostStockMovement(new StockMovementDto
            {
                ProductId = product,
                BranchId = branch,
                ProjectId = project,
                MovementType = nameof(StockMovementType.ProjectConsumption),
                Quantity = -8m,
                UnitCost = ProductCost,
                Date = DateTime.UtcNow
            });

            Assert.Equal(400, StatusCode(action.Result));
        }

        await using var verify = db.NewContext();
        Assert.Empty(verify.StockMovements);
        Assert.Equal(3m, (await verify.Products.SingleAsync()).Stock);
        Assert.Equal(0m, await MaterialSpend(verify, project));
    }

    [Fact]
    public async Task Positive_project_consumption_decreases_the_warehouse_balance_and_charges_the_project()
    {
        await using var db = await ErpDatabase.CreateAsync();
        var product = await db.SeedProductAsync("Paint", 3m, ProductCost);
        var project = await db.SeedProjectAsync();
        var warehouse = await db.MainWarehouseIdAsync();
        var branch = await db.MainBranchIdAsync();
        await db.SeedWarehouseBalanceAsync(product, warehouse, 5m);

        await using (var ctx = db.NewContext())
        {
            var controller = new StockMovementsController(ctx);
            var action = await controller.PostStockMovement(new StockMovementDto
            {
                ProductId = product,
                BranchId = branch,
                SourceWarehouseId = warehouse,
                ProjectId = project,
                MovementType = nameof(StockMovementType.ProjectConsumption),
                Quantity = 2m,
                UnitCost = ProductCost,
                Date = DateTime.UtcNow,
                Description = "valid consumption"
            });

            Assert.Equal(200, StatusCode(action.Result));
        }

        await using var verify = db.NewContext();
        Assert.Equal(3m, (await verify.ProductStocks.SingleAsync()).Quantity);
        var movement = await verify.StockMovements.SingleAsync();
        Assert.Equal(StockMovementType.ProjectConsumption, movement.MovementType);
        Assert.Equal(2m, movement.Quantity);
        Assert.Equal(ProductCost, movement.UnitCost);
        Assert.Equal(30m, await MaterialSpend(verify, project));
    }

    [Fact]
    public async Task Negative_transfer_does_not_change_either_warehouse_balance()
    {
        await using var db = await ErpDatabase.CreateAsync();
        var product = await db.SeedProductAsync("Paint", 3m, ProductCost);
        var source = await db.MainWarehouseIdAsync();
        var target = await db.SeedWarehouseAsync("Site");
        var branch = await db.MainBranchIdAsync();
        await db.SeedWarehouseBalanceAsync(product, source, 0m);
        await db.SeedWarehouseBalanceAsync(product, target, 10m);

        await using (var ctx = db.NewContext())
        {
            var controller = new StockMovementsController(ctx);
            var action = await controller.PostStockMovement(new StockMovementDto
            {
                ProductId = product,
                BranchId = branch,
                SourceWarehouseId = source,
                TargetWarehouseId = target,
                MovementType = nameof(StockMovementType.StockTransfer),
                Quantity = -4m,
                UnitCost = ProductCost,
                Date = DateTime.UtcNow
            });

            Assert.Equal(400, StatusCode(action.Result));
        }

        await using var verify = db.NewContext();
        Assert.Equal(0m, await verify.ProductStocks.Where(s => s.WarehouseId == source).Select(s => s.Quantity).SingleAsync());
        Assert.Equal(10m, await verify.ProductStocks.Where(s => s.WarehouseId == target).Select(s => s.Quantity).SingleAsync());
        Assert.Empty(verify.StockMovements);
    }

    private static async Task<decimal> MaterialSpend(AppDbContext db, Guid projectId)
    {
        var result = await new ProjectsController(db).GetProjectCosts(projectId);
        var ok = Assert.IsType<OkObjectResult>(result);
        return (decimal)ok.Value!.GetType().GetProperty("totalSpent")!.GetValue(ok.Value)!;
    }

    private static async Task<decimal> ReadSpend(HttpClient client, string url)
    {
        var row = await client.GetFromJsonAsync<SpendRow>(url, JsonOptions());
        return row!.TotalSpent;
    }

    private static int? StatusCode(IActionResult? result) => (result as IStatusCodeActionResult)?.StatusCode;

    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class ProductRow
    {
        public Guid Id { get; set; }
        public decimal Stock { get; set; }
        public decimal CostPrice { get; set; }
    }

    private sealed class SpendRow
    {
        public decimal TotalSpent { get; set; }
    }
}

internal sealed class InventoryApi : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _connectionString;

    public HttpClient Client { get; }
    public Guid ProjectId { get; }
    public IReadOnlyList<Product> Products { get; }
    public Guid ProductId => Products[0].Id;

    private InventoryApi(WebApplication app, string connectionString, HttpClient client, Guid projectId, IReadOnlyList<Product> products)
    {
        _app = app;
        _connectionString = connectionString;
        Client = client;
        ProjectId = projectId;
        Products = products;
    }

    public static Task<InventoryApi> StartAsync(decimal stock, decimal cost) =>
        StartAsync(new[] { ("Cement", stock, cost) });

    public static async Task<InventoryApi> StartAsync(IReadOnlyList<(string Name, decimal Stock, decimal Cost)> products)
    {
        var connectionString = await PostgresDatabases.CreateAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development",
            ApplicationName = typeof(DispatchController).Assembly.GetName().Name
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(DispatchController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        // Same authentication shape as Program.cs, with a placeholder signing key.
        // Requests in these tests send no Authorization header.
        var placeholderKey = Encoding.ASCII.GetBytes("placeholder-signing-key-for-tests-only");
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.RequireHttpsMetadata = false;
                options.SaveToken = true;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(placeholderKey),
                    ValidateIssuer = false,
                    ValidateAudience = false
                };
            });
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();

        var projectId = Guid.NewGuid();
        var seeded = new List<Product>();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Projects.Add(new Project { Id = projectId, Name = "North warehouse job", Address = "Test" });
            foreach (var (name, stock, cost) in products)
            {
                var product = new Product
                {
                    Id = Guid.NewGuid(),
                    Name = name,
                    Sku = name + "-" + Guid.NewGuid().ToString("N")[..8],
                    Stock = stock,
                    CostPrice = cost
                };
                seeded.Add(product);
                db.Products.Add(product);
            }
            await db.SaveChangesAsync();
        }

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single();
        var client = new HttpClient { BaseAddress = new Uri(address) };
        return new InventoryApi(app, connectionString, client, projectId, seeded);
    }

    public async Task<decimal> ProductStockAsync(Guid? productId = null)
    {
        var id = productId ?? ProductId;
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Products.Where(p => p.Id == id).Select(p => p.Stock).SingleAsync();
    }

    public async Task<List<decimal>> MovementQuantitiesAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.StockMovements.Select(m => m.Quantity).ToListAsync();
    }

    public async Task<(int Dispatches, int Items, int Movements)> CountDispatchRowsAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.Dispatches.CountAsync(), await db.DispatchItems.CountAsync(), await db.StockMovements.CountAsync());
    }

    public async Task<(StockMovementType Type, decimal Quantity, decimal UnitCost, Guid? ProjectId)> SingleMovementAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var movement = await db.StockMovements.SingleAsync();
        return (movement.MovementType, movement.Quantity, movement.UnitCost, movement.ProjectId);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        await PostgresDatabases.DropAsync(_connectionString);
    }
}

internal sealed class ErpDatabase : IAsyncDisposable
{
    private readonly string _connectionString;
    public DbContextOptions<AppDbContext> Options { get; }

    private ErpDatabase(string connectionString, DbContextOptions<AppDbContext> options)
    {
        _connectionString = connectionString;
        Options = options;
    }

    public static async Task<ErpDatabase> CreateAsync()
    {
        var connectionString = await PostgresDatabases.CreateAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return new ErpDatabase(connectionString, options);
    }

    public AppDbContext NewContext() => new(Options);

    public async Task<Guid> SeedProductAsync(string name, decimal stock, decimal cost)
    {
        await using var db = NewContext();
        var id = Guid.NewGuid();
        db.Products.Add(new Product
        {
            Id = id,
            Name = name,
            Sku = name + "-" + id.ToString("N")[..8],
            Stock = stock,
            CostPrice = cost,
            RequiresConsumptionControl = true
        });
        await db.SaveChangesAsync();
        return id;
    }

    public async Task<Guid> SeedProjectAsync()
    {
        await using var db = NewContext();
        var id = Guid.NewGuid();
        db.Projects.Add(new Project { Id = id, Name = "Job " + id.ToString("N")[..6], Address = "Test" });
        await db.SaveChangesAsync();
        return id;
    }

    public async Task<Guid> SeedPhaseAsync(Guid projectId, decimal actualMaterialCost)
    {
        await using var db = NewContext();
        var id = Guid.NewGuid();
        db.ProjectPhases.Add(new ProjectPhase
        {
            Id = id,
            ProjectId = projectId,
            Name = "Structure",
            ActualMaterialCost = actualMaterialCost
        });
        await db.SaveChangesAsync();
        return id;
    }

    public async Task<Guid> MainWarehouseIdAsync()
    {
        await using var db = NewContext();
        return await db.Warehouses.Select(w => w.Id).SingleAsync();
    }

    public async Task<Guid> MainBranchIdAsync()
    {
        await using var db = NewContext();
        return await db.Branches.Select(b => b.Id).SingleAsync();
    }

    public async Task<Guid> SeedWarehouseAsync(string name)
    {
        await using var db = NewContext();
        var branchId = await db.Branches.Select(b => b.Id).SingleAsync();
        var id = Guid.NewGuid();
        db.Warehouses.Add(new Warehouse { Id = id, Name = name, Location = "Yard", BranchId = branchId });
        await db.SaveChangesAsync();
        return id;
    }

    public async Task SeedWarehouseBalanceAsync(Guid productId, Guid warehouseId, decimal quantity)
    {
        await using var db = NewContext();
        db.ProductStocks.Add(new ProductStock
        {
            ProductId = productId,
            WarehouseId = warehouseId,
            Quantity = quantity
        });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await PostgresDatabases.DropAsync(_connectionString);
}

internal static class PostgresDatabases
{
    public static async Task<string> CreateAsync()
    {
        var name = "soctech_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(AdminConnection);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE DATABASE \"{name}\"";
        await command.ExecuteNonQueryAsync();
        var created = new NpgsqlConnectionStringBuilder(AdminConnection) { Database = name };
        return created.ConnectionString;
    }

    public static async Task DropAsync(string connectionString)
    {
        var name = new NpgsqlConnectionStringBuilder(connectionString).Database;
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(AdminConnection);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)";
        await command.ExecuteNonQueryAsync();
    }

    private static readonly string AdminConnection =
        Environment.GetEnvironmentVariable("SOCTECH_TEST_ADMIN")
        ?? $"Host=/var/run/postgresql;Database=postgres;Username={Environment.UserName}";
}

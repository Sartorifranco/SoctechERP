using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;
using System.Text;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace SoctechERP.Tests;

/// <summary>
/// Spec for unsynced product totals and per-warehouse balances.
/// These assertions fail while a receipt or issue updates only one of the two balances,
/// and they pass once every receipt and issue updates both in the same transaction
/// and a second issue of the same units is refused with no partial write.
/// </summary>
public class InventoryBalanceBypassTests
{
    private const decimal UnitCost = 5m;
    private const decimal OnHand = 10m;

    static InventoryBalanceBypassTests()
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
    }

    [Fact]
    public async Task ProjectCostEndpoint_CountsASingleConsumptionOnce()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: OnHand, warehouseQty: OnHand, unitCost: UnitCost);
        db.StockMovements.Add(new StockMovement
        {
            ProductId = world.ProductId,
            BranchId = world.BranchId,
            ProjectId = world.ProjectId,
            SourceWarehouseId = world.WarehouseId,
            MovementType = StockMovementType.ProjectConsumption,
            Quantity = -OnHand,
            UnitCost = UnitCost,
            Date = DateTime.UtcNow,
            Description = "one issue"
        });
        await db.SaveChangesAsync();

        Assert.Equal(OnHand * UnitCost, await TestDb.ProjectCostAsync(db, world.ProjectId));
        Assert.Equal(OnHand * UnitCost, await TestDb.ReportCostAsync(db, world.ProjectId));
    }

    [Fact]
    public async Task PurchaseOrderReceive_DoesNotLetAVoucherConsumeUnitsTheWarehouseDoesNotHold()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: 0m, warehouseQty: 0m, unitCost: UnitCost);

        var received = await new PurchaseOrdersController(db).ReceiveOrder(
            await TestDb.SavePendingOrderAsync(db, world, quantity: 10, unitPrice: UnitCost));
        Assert.IsType<OkObjectResult>(received);

        var warehouseBefore = await TestDb.WarehouseQuantityAsync(db, world);
        var productBefore = await TestDb.ProductQuantityAsync(db, world.ProductId);
        var withdraw = await TestDb.WithdrawAsync(db, world, quantity: 10m, approver: null);

        if (warehouseBefore < 10m)
        {
            Assert.IsType<BadRequestObjectResult>(withdraw);
            Assert.Equal(productBefore, await TestDb.ProductQuantityAsync(db, world.ProductId));
            Assert.Equal(warehouseBefore, await TestDb.WarehouseQuantityAsync(db, world));
            Assert.Equal(0, await db.StockMovements.CountAsync(m => m.MovementType == StockMovementType.ProjectConsumption));
            Assert.Equal(0, await db.StockWithdrawals.CountAsync());
            Assert.Equal(0m, await TestDb.PhaseCostAsync(db, world.PhaseId));
        }
        else
        {
            Assert.IsType<OkObjectResult>(withdraw);
            Assert.Equal(warehouseBefore - 10m, await TestDb.WarehouseQuantityAsync(db, world));
            Assert.Equal(productBefore - 10m, await TestDb.ProductQuantityAsync(db, world.ProductId));
            var second = await TestDb.ConsumeFromWarehouseAsync(db, world, quantity: 10m);
            Assert.IsType<BadRequestObjectResult>(second.Result);
        }

        await TestDb.AssertBalancesMatchAsync(db, world);
        Assert.True(await TestDb.ConsumptionQuantityAsync(db, world.ProjectId) <= await TestDb.WarehouseIssuedCeilingAsync(db, world));
    }

    [Fact]
    public async Task GoodsReceiptConfirm_PutsTheReceivedQuantityOnTheTargetWarehouseAndTheProductTotal()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: 0m, warehouseQty: 0m, unitCost: UnitCost);
        var orderId = await TestDb.SavePendingOrderAsync(db, world, quantity: 7, unitPrice: UnitCost);

        var receipt = new GoodsReceipt
        {
            CompanyId = world.CompanyId,
            PurchaseOrderId = orderId,
            ProviderId = world.ProviderId,
            RemitoNumber = "R-0001",
            ReceptionDate = DateTime.UtcNow,
            TargetWarehouseId = world.WarehouseId,
            TargetBranchId = world.BranchId,
            ReceivedByUserId = Guid.NewGuid(),
            Status = ReceiptStatus.Draft,
            Items =
            {
                new GoodsReceiptItem
                {
                    ProductId = world.ProductId,
                    ProductName = "Cement",
                    QuantityOrdered = 7m,
                    QuantityReceived = 7m
                }
            }
        };
        db.GoodsReceipts.Add(receipt);
        await db.SaveChangesAsync();

        var confirmed = await new GoodsReceiptController(db, new LogisticsService(db)).ConfirmReceipt(receipt.Id);
        Assert.IsType<OkObjectResult>(confirmed);

        Assert.Equal(7m, await TestDb.ProductQuantityAsync(db, world.ProductId));
        Assert.Equal(7m, await TestDb.WarehouseQuantityAsync(db, world));
        await TestDb.AssertBalancesMatchAsync(db, world);

        var withdraw = await TestDb.WithdrawAsync(db, world, quantity: 7m, approver: null);
        Assert.IsType<OkObjectResult>(withdraw);
        Assert.Equal(0m, await TestDb.ProductQuantityAsync(db, world.ProductId));
        Assert.Equal(0m, await TestDb.WarehouseQuantityAsync(db, world));

        var second = await TestDb.ConsumeFromWarehouseAsync(db, world, quantity: 7m);
        Assert.IsType<BadRequestObjectResult>(second.Result);
        Assert.Equal(7m * UnitCost, await TestDb.ProjectCostAsync(db, world.ProjectId));
        Assert.Equal(7m * UnitCost, await TestDb.ReportCostAsync(db, world.ProjectId));
        Assert.Equal(7m * UnitCost, await TestDb.PhaseCostAsync(db, world.PhaseId));
        Assert.Equal(0, await db.StockMovements.CountAsync(m =>
            m.MovementType == StockMovementType.ProjectConsumption && m.Id == Guid.Empty));
        await TestDb.AssertBalancesMatchAsync(db, world);
    }

    [Fact]
    public async Task StockMovementReceipt_KeepsTheProductTotalEqualToTheWarehouseBalance()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: 0m, warehouseQty: 0m, unitCost: UnitCost);

        var posted = await TestDb.PostMovementAsync(db, world, StockMovementType.PurchaseReception, quantity: 6m, source: false, target: true);
        Assert.IsType<OkObjectResult>(posted.Result);

        Assert.Equal(6m, await TestDb.ProductQuantityAsync(db, world.ProductId));
        Assert.Equal(6m, await TestDb.WarehouseQuantityAsync(db, world));
        await TestDb.AssertBalancesMatchAsync(db, world);
    }

    [Fact]
    public async Task WithdrawalThenWarehouseIssue_ChargesTheJobOnceAndClearsBothBalances()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: OnHand, warehouseQty: OnHand, unitCost: UnitCost);

        var withdraw = await TestDb.WithdrawAsync(db, world, quantity: OnHand, approver: null);
        Assert.IsType<OkObjectResult>(withdraw);
        Assert.Equal(0m, await TestDb.WarehouseQuantityAsync(db, world));
        Assert.Equal(0m, await TestDb.ProductQuantityAsync(db, world.ProductId));

        var second = await TestDb.ConsumeFromWarehouseAsync(db, world, quantity: OnHand);
        Assert.IsType<BadRequestObjectResult>(second.Result);

        Assert.Equal(0m, await TestDb.WarehouseQuantityAsync(db, world));
        Assert.Equal(0m, await TestDb.ProductQuantityAsync(db, world.ProductId));
        Assert.Equal(OnHand, await TestDb.ConsumptionQuantityAsync(db, world.ProjectId));
        Assert.Equal(OnHand * UnitCost, await TestDb.ProjectCostAsync(db, world.ProjectId));
        Assert.Equal(OnHand * UnitCost, await TestDb.ReportCostAsync(db, world.ProjectId));
        Assert.Equal(OnHand * UnitCost, await TestDb.PhaseCostAsync(db, world.PhaseId));
        Assert.Equal(0, await db.StockMovements.CountAsync(m => m.ProjectId == world.ProjectId) - 1);
        await TestDb.AssertBalancesMatchAsync(db, world);
    }

    [Fact]
    public async Task WarehouseIssueThenWithdrawal_ChargesTheJobOnceAndClearsBothBalances()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: OnHand, warehouseQty: OnHand, unitCost: UnitCost);

        var first = await TestDb.ConsumeFromWarehouseAsync(db, world, quantity: OnHand);
        Assert.IsType<OkObjectResult>(first.Result);
        Assert.Equal(0m, await TestDb.WarehouseQuantityAsync(db, world));
        Assert.Equal(0m, await TestDb.ProductQuantityAsync(db, world.ProductId));

        var withdraw = await TestDb.WithdrawAsync(db, world, quantity: OnHand, approver: null);
        Assert.IsType<BadRequestObjectResult>(withdraw);

        Assert.Equal(0m, await TestDb.WarehouseQuantityAsync(db, world));
        Assert.Equal(0m, await TestDb.ProductQuantityAsync(db, world.ProductId));
        Assert.Equal(0, await db.StockWithdrawals.CountAsync());
        Assert.Equal(OnHand, await TestDb.ConsumptionQuantityAsync(db, world.ProjectId));
        Assert.Equal(OnHand * UnitCost, await TestDb.ProjectCostAsync(db, world.ProjectId));
        Assert.Equal(OnHand * UnitCost, await TestDb.ReportCostAsync(db, world.ProjectId));
        Assert.InRange(await TestDb.PhaseCostAsync(db, world.PhaseId), 0m, OnHand * UnitCost);
        await TestDb.AssertBalancesMatchAsync(db, world);
    }

    [Fact]
    public async Task CallerSuppliedApprover_DoesNotWithdrawFromAnEmptyWarehouse()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: OnHand, warehouseQty: 0m, unitCost: UnitCost, requiresControl: true);

        var withdraw = await TestDb.WithdrawAsync(db, world, quantity: OnHand, approver: Guid.NewGuid());

        Assert.IsType<BadRequestObjectResult>(withdraw);
        Assert.Equal(OnHand, await TestDb.ProductQuantityAsync(db, world.ProductId));
        Assert.Equal(0m, await TestDb.WarehouseQuantityAsync(db, world));
        Assert.Equal(0, await db.StockMovements.CountAsync(m => m.MovementType == StockMovementType.ProjectConsumption));
        Assert.Equal(0, await db.StockWithdrawals.CountAsync());
        Assert.Equal(0m, await TestDb.PhaseCostAsync(db, world.PhaseId));
    }

    [Fact]
    public async Task DispatchThenWarehouseIssue_CannotChargeTheSameUnitsTwice()
    {
        await using var db = await TestDb.CreateAsync();
        var world = await TestDb.SeedAsync(db, productStock: OnHand, warehouseQty: OnHand, unitCost: UnitCost);

        var dispatch = await new DispatchController(db).PostDispatch(new Dispatch
        {
            ProjectId = world.ProjectId,
            Note = "site delivery",
            Items =
            {
                new DispatchItem
                {
                    ProductId = world.ProductId,
                    ProductName = "Cement",
                    Quantity = (double)OnHand,
                    ProjectPhaseId = world.PhaseId,
                    ProjectPhaseName = "Structure"
                }
            }
        });

        var warehouseIssue = await TestDb.ConsumeFromWarehouseAsync(db, world, quantity: OnHand);

        var consumed = await TestDb.ConsumptionQuantityAsync(db, world.ProjectId);
        Assert.True(consumed <= OnHand, $"Project consumption quantity was {consumed}, above the {OnHand} units on hand.");
        Assert.True(await TestDb.ProjectCostAsync(db, world.ProjectId) <= OnHand * UnitCost);
        Assert.True(await TestDb.ReportCostAsync(db, world.ProjectId) <= OnHand * UnitCost);
        await TestDb.AssertBalancesMatchAsync(db, world);
        Assert.True(await TestDb.ProductQuantityAsync(db, world.ProductId) >= 0m);
        Assert.True(await TestDb.WarehouseQuantityAsync(db, world) >= 0m);

        if (dispatch.Result is not OkObjectResult)
        {
            Assert.Equal(OnHand, await TestDb.ProductQuantityAsync(db, world.ProductId) + consumed);
        }

        _ = warehouseIssue;
    }

    [Fact]
    public async Task ConcurrentWithdrawals_CannotConsumeTheSameUnitsTwice()
    {
        var gate = new BalanceReadGate();
        World world;
        await using (var setup = await TestDb.CreateAsync())
            world = await TestDb.SeedAsync(setup, productStock: OnHand, warehouseQty: OnHand, unitCost: UnitCost);

        var results = await Task.WhenAll(
            WithdrawOnNewConnectionAsync(world, gate),
            WithdrawOnNewConnectionAsync(world, gate));

        await using var verify = TestDb.Open();
        var consumed = await TestDb.ConsumptionQuantityAsync(verify, world.ProjectId);
        Assert.True(consumed <= OnHand, $"Concurrent withdrawals recorded {consumed} units from {OnHand} on hand. Results: {Describe(results)}");
        Assert.True(await TestDb.ProjectCostAsync(verify, world.ProjectId) <= OnHand * UnitCost);
        Assert.True(await TestDb.ReportCostAsync(verify, world.ProjectId) <= OnHand * UnitCost);
        Assert.InRange(await TestDb.ProductQuantityAsync(verify, world.ProductId), 0m, OnHand);
        Assert.InRange(await TestDb.WarehouseQuantityAsync(verify, world), 0m, OnHand);
        await TestDb.AssertBalancesMatchAsync(verify, world);
        Assert.Equal(1, results.Count(r => r is OkObjectResult));
    }

    [Fact]
    public async Task ConcurrentWarehouseIssues_CannotConsumeTheSameUnitsTwice()
    {
        var gate = new BalanceReadGate();
        World world;
        await using (var setup = await TestDb.CreateAsync())
            world = await TestDb.SeedAsync(setup, productStock: OnHand, warehouseQty: OnHand, unitCost: UnitCost);

        var results = await Task.WhenAll(
            IssueOnNewConnectionAsync(world, gate),
            IssueOnNewConnectionAsync(world, gate));

        await using var verify = TestDb.Open();
        var consumed = await TestDb.ConsumptionQuantityAsync(verify, world.ProjectId);
        Assert.True(consumed <= OnHand, $"Concurrent warehouse issues recorded {consumed} units from {OnHand} on hand. Results: {Describe(results)}");
        Assert.True(await TestDb.ProjectCostAsync(verify, world.ProjectId) <= OnHand * UnitCost);
        Assert.InRange(await TestDb.WarehouseQuantityAsync(verify, world), 0m, OnHand);
        Assert.InRange(await TestDb.ProductQuantityAsync(verify, world.ProductId), 0m, OnHand);
        await TestDb.AssertBalancesMatchAsync(verify, world);
        Assert.Equal(1, results.Count(r => r is OkObjectResult));
    }

    [Fact]
    public async Task UnauthenticatedAndSelfRegisteredCallersReachTheStockEndpoints()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(TestDb.ConnectionString));
        builder.Services.AddScoped<LogisticsService>();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(PurchaseOrdersController).Assembly)
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            });

        var signingKey = ProductSigningKey();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.RequireHttpsMetadata = false;
                options.SaveToken = true;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(signingKey)),
                    ValidateIssuer = false,
                    ValidateAudience = false
                };
            });

        var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await TestDb.ResetSchemaAsync(db);
        var world = await TestDb.SeedAsync(db, productStock: OnHand, warehouseQty: OnHand, unitCost: UnitCost);
        var orderId = await TestDb.SavePendingOrderAsync(db, world, quantity: 1, unitPrice: UnitCost);

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            var receive = await client.PutAsync($"/api/PurchaseOrders/{orderId}/receive", content: null);
            Assert.NotEqual(HttpStatusCode.Unauthorized, receive.StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, receive.StatusCode);

            var inventory = await client.GetAsync($"/api/Logistics/warehouse-inventory/{world.WarehouseId}");
            Assert.True(inventory.StatusCode == HttpStatusCode.OK, await inventory.Content.ReadAsStringAsync());

            var costs = await client.GetAsync($"/api/projects/{world.ProjectId}/costs");
            Assert.Equal(HttpStatusCode.OK, costs.StatusCode);

            var movement = await client.PostAsJsonAsync("/api/StockMovements", new StockMovementDto
            {
                ProductId = world.ProductId,
                BranchId = world.BranchId,
                SourceWarehouseId = world.WarehouseId,
                ProjectId = world.ProjectId,
                ProjectPhaseId = world.PhaseId,
                MovementType = "ProjectConsumption",
                Quantity = 1m,
                UnitCost = UnitCost,
                Date = DateTime.UtcNow,
                Description = "issue",
                Reference = "ISSUE-1"
            });
            Assert.NotEqual(HttpStatusCode.Unauthorized, movement.StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, movement.StatusCode);

            var dispatch = await client.PostAsJsonAsync("/api/Dispatch", new Dispatch
            {
                ProjectId = world.ProjectId,
                Note = "delivery",
                Items =
                {
                    new DispatchItem
                    {
                        ProductId = world.ProductId,
                        Quantity = 1,
                        ProjectPhaseName = "Structure"
                    }
                }
            });
            Assert.NotEqual(HttpStatusCode.Unauthorized, dispatch.StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, dispatch.StatusCode);

            var anonymousWithdraw = await client.PostAsJsonAsync("/api/Inventory/withdraw", WithdrawalBody(world, 1m, null));
            Assert.Equal(HttpStatusCode.Unauthorized, anonymousWithdraw.StatusCode);

            const string username = "clerk-under-test";
            const string password = "placeholder-password";
            var registered = await client.PostAsJsonAsync("/api/Auth/register", new User
            {
                Username = username,
                Password = password,
                Role = "Clerk"
            });
            Assert.Equal(HttpStatusCode.OK, registered.StatusCode);

            var loggedIn = await client.PostAsJsonAsync("/api/Auth/login", new LoginDto
            {
                Username = username,
                Password = password
            });
            Assert.Equal(HttpStatusCode.OK, loggedIn.StatusCode);
            using var payload = JsonDocument.Parse(await loggedIn.Content.ReadAsStringAsync());
            var token = payload.RootElement.GetProperty("token").GetString();
            Assert.False(string.IsNullOrEmpty(token));

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var signedInWithdraw = await client.PostAsJsonAsync("/api/Inventory/withdraw", WithdrawalBody(world, 1m, null));
            Assert.NotEqual(HttpStatusCode.Unauthorized, signedInWithdraw.StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, signedInWithdraw.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static string Describe(IActionResult[] results)
        => string.Join(", ", results.Select(r => r.GetType().Name));

    private static async Task<IActionResult> WithdrawOnNewConnectionAsync(World world, BalanceReadGate gate)
    {
        await using var db = TestDb.Open(gate);
        return await TestDb.WithdrawAsync(db, world, OnHand, approver: null);
    }

    private static async Task<IActionResult> IssueOnNewConnectionAsync(World world, BalanceReadGate gate)
    {
        await using var db = TestDb.Open(gate);
        var result = await TestDb.ConsumeFromWarehouseAsync(db, world, OnHand);
        return result.Result!;
    }

    private static StockWithdrawal WithdrawalBody(World world, decimal quantity, Guid? approver) => new()
    {
        ProjectId = world.ProjectId,
        ProjectPhaseId = world.PhaseId,
        WarehouseId = world.WarehouseId,
        RequestedByUserId = Guid.NewGuid(),
        ApprovedByUserId = approver,
        WithdrawalNumber = "VALE-HTTP",
        Description = "consumption",
        WithdrawalDate = DateTime.UtcNow,
        Items =
        {
            new StockWithdrawalItem
            {
                ProductId = world.ProductId,
                Quantity = quantity
            }
        }
    };

    private static string ProductSigningKey()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SoctechERP.API", "Controllers", "AuthController.cs")))
            dir = dir.Parent;
        if (dir == null)
            throw new InvalidOperationException("Could not locate AuthController.cs to configure the test host.");

        var source = File.ReadAllText(Path.Combine(dir.FullName, "SoctechERP.API", "Controllers", "AuthController.cs"));
        const string marker = "Encoding.ASCII.GetBytes(\"";
        var start = source.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException("AuthController signing-key initializer was not found.");
        start += marker.Length;
        var end = source.IndexOf('"', start);
        if (end < 0)
            throw new InvalidOperationException("AuthController signing-key initializer was not closed.");
        return source[start..end];
    }
}

internal sealed record World(
    Guid CompanyId,
    Guid BranchId,
    Guid WarehouseId,
    Guid ProductId,
    Guid ProjectId,
    Guid PhaseId,
    Guid ProviderId);

internal static class TestDb
{
    internal const string ConnectionString =
        "Host=127.0.0.1;Port=5432;Database=soctech_balance_tests;Username=soctech_test;Password=placeholder";

    public static async Task<AppDbContext> CreateAsync()
    {
        var db = Open();
        await ResetSchemaAsync(db);
        return db;
    }

    public static AppDbContext Open(BalanceReadGate? gate = null)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString);
        if (gate != null)
            builder.AddInterceptors(new HoldFirstBalanceReadInterceptor(gate));
        return new AppDbContext(builder.Options);
    }

    public static async Task ResetSchemaAsync(AppDbContext db)
    {
        await db.Database.EnsureDeletedAsync();
        NpgsqlConnection.ClearAllPools();
        await db.Database.EnsureCreatedAsync();
    }

    public static async Task<World> SeedAsync(
        AppDbContext db,
        decimal productStock,
        decimal warehouseQty,
        decimal unitCost,
        bool requiresControl = false)
    {
        var company = new Company { Name = "Test Co", Cuit = Guid.NewGuid().ToString("N")[..11] };
        var branch = new Branch { Id = Guid.NewGuid(), Name = "Site", Location = "Yard", IsActive = true };
        var warehouse = new Warehouse
        {
            Name = "Site warehouse",
            Location = "Yard",
            BranchId = branch.Id,
            IsMain = true,
            IsActive = true
        };
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Cement",
            Sku = Guid.NewGuid().ToString("N"),
            CostPrice = unitCost,
            Stock = productStock,
            IsActive = true,
            RequiresConsumptionControl = requiresControl
        };
        var project = new Project { Name = "Job 1", Address = "Street" };
        var phase = new ProjectPhase { ProjectId = project.Id, Name = "Structure", Budget = 1000m };
        var provider = new Provider { Name = "Supplier", Cuit = Guid.NewGuid().ToString("N")[..11] };

        db.AddRange(company, branch, warehouse, product, project, phase, provider);
        if (warehouseQty != 0m)
        {
            db.ProductStocks.Add(new ProductStock
            {
                ProductId = product.Id,
                WarehouseId = warehouse.Id,
                Quantity = warehouseQty
            });
        }
        await db.SaveChangesAsync();

        return new World(company.Id, branch.Id, warehouse.Id, product.Id, project.Id, phase.Id, provider.Id);
    }

    public static async Task<Guid> SavePendingOrderAsync(AppDbContext db, World world, double quantity, decimal unitPrice)
    {
        var order = new PurchaseOrder
        {
            ProviderId = world.ProviderId,
            ProjectId = world.ProjectId,
            Status = "Pending",
            Items =
            {
                new PurchaseOrderItem
                {
                    ProductId = world.ProductId,
                    Quantity = quantity,
                    UnitPrice = unitPrice
                }
            }
        };
        db.PurchaseOrders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    public static Task<IActionResult> WithdrawAsync(AppDbContext db, World world, decimal quantity, Guid? approver)
    {
        var controller = new InventoryController(new LogisticsService(db), db);
        return controller.CreateWithdrawal(new StockWithdrawal
        {
            ProjectId = world.ProjectId,
            ProjectPhaseId = world.PhaseId,
            WarehouseId = world.WarehouseId,
            RequestedByUserId = Guid.NewGuid(),
            ApprovedByUserId = approver,
            WithdrawalNumber = "VALE-1",
            Description = "consumption",
            WithdrawalDate = DateTime.UtcNow,
            Items =
            {
                new StockWithdrawalItem
                {
                    ProductId = world.ProductId,
                    Quantity = quantity
                }
            }
        });
    }

    public static Task<ActionResult<StockMovement>> ConsumeFromWarehouseAsync(AppDbContext db, World world, decimal quantity)
        => PostMovementAsync(db, world, StockMovementType.ProjectConsumption, quantity, source: true, target: false);

    public static Task<ActionResult<StockMovement>> PostMovementAsync(
        AppDbContext db,
        World world,
        StockMovementType type,
        decimal quantity,
        bool source,
        bool target)
    {
        return new StockMovementsController(db).PostStockMovement(new StockMovementDto
        {
            ProductId = world.ProductId,
            BranchId = world.BranchId,
            SourceWarehouseId = source ? world.WarehouseId : null,
            TargetWarehouseId = target ? world.WarehouseId : null,
            ProjectId = world.ProjectId,
            ProjectPhaseId = world.PhaseId,
            MovementType = type.ToString(),
            Quantity = quantity,
            UnitCost = 5m,
            Date = DateTime.UtcNow,
            Description = type.ToString(),
            Reference = "REF"
        });
    }

    public static async Task<decimal> WarehouseQuantityAsync(AppDbContext db, World world)
    {
        var result = await new LogisticsController(db).GetWarehouseInventory(world.WarehouseId);
        var ok = Assert.IsType<OkObjectResult>(result);
        var rows = Assert.IsAssignableFrom<System.Collections.IEnumerable>(ok.Value);
        decimal total = 0m;
        foreach (var row in rows)
        {
            var type = row.GetType();
            var productId = (Guid)type.GetProperty("ProductId")!.GetValue(row)!;
            if (productId == world.ProductId)
                total += (decimal)type.GetProperty("Quantity")!.GetValue(row)!;
        }
        return total;
    }

    public static Task<decimal> ProductQuantityAsync(AppDbContext db, Guid productId)
        => db.Products.AsNoTracking().Where(p => p.Id == productId).Select(p => p.Stock).SingleAsync();

    public static async Task AssertBalancesMatchAsync(AppDbContext db, World world)
    {
        var product = await ProductQuantityAsync(db, world.ProductId);
        var warehouses = await db.ProductStocks.AsNoTracking()
            .Where(s => s.ProductId == world.ProductId)
            .SumAsync(s => s.Quantity);
        Assert.Equal(warehouses, product);
    }

    public static async Task<decimal> ConsumptionQuantityAsync(AppDbContext db, Guid projectId)
    {
        var quantities = await db.StockMovements.AsNoTracking()
            .Where(m => m.ProjectId == projectId && m.MovementType == StockMovementType.ProjectConsumption)
            .Select(m => m.Quantity)
            .ToListAsync();
        return quantities.Sum(q => Math.Abs(q));
    }

    public static async Task<decimal> ProjectCostAsync(AppDbContext db, Guid projectId)
    {
        var result = await new ProjectsController(db).GetProjectCosts(projectId);
        var ok = Assert.IsType<OkObjectResult>(result);
        return (decimal)ok.Value!.GetType().GetProperty("totalSpent")!.GetValue(ok.Value)!;
    }

    public static async Task<decimal> ReportCostAsync(AppDbContext db, Guid projectId)
    {
        var result = await new ReportsController(db).GetProjectCosts(projectId);
        var ok = Assert.IsType<OkObjectResult>(result);
        return (decimal)ok.Value!.GetType().GetProperty("TotalSpent")!.GetValue(ok.Value)!;
    }

    public static Task<decimal> PhaseCostAsync(AppDbContext db, Guid phaseId)
        => db.ProjectPhases.AsNoTracking().Where(p => p.Id == phaseId).Select(p => p.ActualMaterialCost).SingleAsync();

    public static async Task<decimal> WarehouseIssuedCeilingAsync(AppDbContext db, World world)
    {
        var onHand = await db.ProductStocks.AsNoTracking()
            .Where(s => s.ProductId == world.ProductId)
            .SumAsync(s => (decimal?)s.Quantity) ?? 0m;
        var consumed = await ConsumptionQuantityAsync(db, world.ProjectId);
        return onHand + consumed;
    }
}

/// <summary>
/// After a balance row is read, waits briefly for the paired request to read it too.
/// A second lookup of the same row still observes the pre-update value unless the
/// write itself is conditional or holds a lock across the check and the update.
/// A locked read does not have to arrive: the first request continues and commits.
/// </summary>
internal sealed class BalanceReadGate
{
    private int _arrived;
    private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task ArriveAsync()
    {
        if (Interlocked.Increment(ref _arrived) >= 2)
            _bothArrived.TrySetResult();
        else
            await Task.WhenAny(_bothArrived.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
    }
}

internal sealed class HoldFirstBalanceReadInterceptor : DbCommandInterceptor
{
    private readonly BalanceReadGate _gate;
    private int _held;

    public HoldFirstBalanceReadInterceptor(BalanceReadGate gate) => _gate = gate;

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        if (IsBalanceRead(command.CommandText) && Interlocked.Exchange(ref _held, 1) == 0)
            await _gate.ArriveAsync();
        return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    private static bool IsBalanceRead(string sql)
        => sql.Contains("\"Products\"", StringComparison.Ordinal)
           || sql.Contains("\"ProductStocks\"", StringComparison.Ordinal);
}

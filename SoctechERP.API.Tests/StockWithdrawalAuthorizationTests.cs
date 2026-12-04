using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for the stock-withdrawal approver check.
/// A caller who is not the signed-in SuperAdmin must not withdraw a product whose
/// RequiresConsumptionControl flag is true, no matter what ApprovedByUserId the body carries.
/// SuperAdmin is the only privileged role this product defines (see AuthController login).
/// The server must record that signed-in user as the approver and ignore the client field.
/// These tests fail while any non-supervisor token plus a client-supplied id still moves stock.
/// </summary>
public class StockWithdrawalAuthorizationTests : IClassFixture<ErpApiFactory>
{
    private const string PlaceholderPassword = "placeholder-password";
    private const string SupervisorRole = "SuperAdmin";

    private readonly ErpApiFactory _factory;
    private readonly HttpClient _client;

    public StockWithdrawalAuthorizationTests(ErpApiFactory factory)
    {
        _factory = factory;
        _factory.EnsureDatabase();
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task SelfRegisteredUser_ArbitraryApproverId_DoesNotWithdrawControlledProduct()
    {
        var caller = await RegisterAndLoginAsync("User");
        var world = await CreateWorldAsync();
        var forgedApprover = Guid.NewGuid();

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Controlled, 2m)
        }, forgedApprover);

        await AssertRejectedWithoutTouchingControlledStock(response, world);
    }

    [Fact]
    public async Task SelfRegisteredUser_RealSupervisorIdInBody_DoesNotWithdrawControlledProduct()
    {
        var supervisor = await RegisterAndLoginAsync(SupervisorRole);
        var caller = await RegisterAndLoginAsync("User");
        var world = await CreateWorldAsync();

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Controlled, 2m)
        }, supervisor.UserId);

        await AssertRejectedWithoutTouchingControlledStock(response, world);
        await AssertUserStillExistsWithRole(supervisor.UserId, SupervisorRole);
    }

    [Fact]
    public async Task SelfRegisteredUser_OwnUserIdAsApprover_DoesNotWithdrawControlledProduct()
    {
        var caller = await RegisterAndLoginAsync("User");
        var world = await CreateWorldAsync();

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Controlled, 2m)
        }, caller.UserId);

        await AssertRejectedWithoutTouchingControlledStock(response, world);
    }

    [Fact]
    public async Task SelfRegisteredDefaultAdmin_ArbitraryApproverId_DoesNotWithdrawControlledProduct()
    {
        var caller = await RegisterAndLoginAsync(role: null);
        Assert.Equal("Admin", caller.Role);
        var world = await CreateWorldAsync();

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Controlled, 2m)
        }, Guid.NewGuid());

        await AssertRejectedWithoutTouchingControlledStock(response, world);
    }

    [Fact]
    public async Task SelfRegisteredUser_EmptyGuidApprover_DoesNotWithdrawControlledProduct()
    {
        var caller = await RegisterAndLoginAsync("User");
        var world = await CreateWorldAsync();

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Controlled, 2m)
        }, Guid.Empty);

        await AssertRejectedWithoutTouchingControlledStock(response, world);
    }

    [Fact]
    public async Task SelfRegisteredUser_UncontrolledItemBeforeControlledItem_LeavesBothStocksAndPhaseCostUnchanged()
    {
        var caller = await RegisterAndLoginAsync("User");
        var world = await CreateWorldAsync();

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Bulk, 1m),
            Line(world.Controlled, 2m)
        }, Guid.NewGuid());

        Assert.False(response.IsSuccessStatusCode, await DescribeAsync(response));
        await AssertStock(world.Bulk.Id, world.Bulk.Stock);
        await AssertStock(world.Controlled.Id, world.Controlled.Stock);
        await AssertStock(world.Bystander.Id, world.Bystander.Stock);
        await AssertPhaseCost(world.PhaseId, world.PhaseCost);
        await AssertNoMovementOrWithdrawalItem(world.Bulk.Id);
        await AssertNoMovementOrWithdrawalItem(world.Controlled.Id);
        await AssertNoMovementOrWithdrawalItem(world.Bystander.Id);
    }

    [Fact]
    public async Task SuperAdmin_OmittingApprover_WithdrawsControlledProduct_AndRecordsOwnUserId()
    {
        var supervisor = await RegisterAndLoginAsync(SupervisorRole);
        var world = await CreateWorldAsync();
        const decimal quantity = 2m;

        var response = await PostWithdrawalAsync(supervisor.Token, world, new[]
        {
            Line(world.Controlled, quantity)
        }, approvedByUserId: null);

        await AssertSupervisorWithdrawal(response, supervisor.UserId, clientSuppliedApprover: null, world, quantity);
    }

    [Fact]
    public async Task SuperAdmin_ClientSuppliedApprover_IsIgnored_AndOwnUserIdIsRecorded()
    {
        var supervisor = await RegisterAndLoginAsync(SupervisorRole);
        var world = await CreateWorldAsync();
        var clientSupplied = Guid.NewGuid();
        const decimal quantity = 2m;

        var response = await PostWithdrawalAsync(supervisor.Token, world, new[]
        {
            Line(world.Controlled, quantity)
        }, clientSupplied);

        await AssertSupervisorWithdrawal(response, supervisor.UserId, clientSupplied, world, quantity);
    }

    [Fact]
    public async Task SelfRegisteredUser_OmittingApprover_ControlledWithdrawalIsRejectedWithoutSideEffects()
    {
        var caller = await RegisterAndLoginAsync("User");
        var world = await CreateWorldAsync();

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Controlled, 2m)
        }, approvedByUserId: null);

        await AssertRejectedWithoutTouchingControlledStock(response, world);
    }

    [Fact]
    public async Task SelfRegisteredUser_ProductWithoutConsumptionControl_WithdrawsWithoutApprover()
    {
        var caller = await RegisterAndLoginAsync("User");
        var world = await CreateWorldAsync();
        const decimal quantity = 4m;

        var response = await PostWithdrawalAsync(caller.Token, world, new[]
        {
            Line(world.Bulk, quantity)
        }, approvedByUserId: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertStock(world.Bulk.Id, world.Bulk.Stock - quantity);
        await AssertPhaseCost(world.PhaseId, world.PhaseCost + (world.Bulk.Cost * quantity));
        await AssertStock(world.Controlled.Id, world.Controlled.Stock);
        await AssertStock(world.Bystander.Id, world.Bystander.Stock);
        await AssertNoMovementOrWithdrawalItem(world.Controlled.Id);
        await AssertNoMovementOrWithdrawalItem(world.Bystander.Id);

        var movement = await SingleMovementAsync(world.Bulk.Id);
        Assert.Equal(StockMovementType.ProjectConsumption, movement.MovementType);
        Assert.Equal(-quantity, movement.Quantity);
        Assert.Equal(world.ProjectId, movement.ProjectId);
        Assert.Equal(world.PhaseId, movement.ProjectPhaseId);
    }

    [Fact]
    public async Task AnonymousCaller_CannotWithdrawControlledProduct()
    {
        var world = await CreateWorldAsync();

        var response = await PostWithdrawalAsync(token: null, world, new[]
        {
            Line(world.Controlled, 2m)
        }, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertRejectedWithoutTouchingControlledStock(response, world);
    }

    private async Task AssertRejectedWithoutTouchingControlledStock(HttpResponseMessage response, World world)
    {
        Assert.False(response.IsSuccessStatusCode, await DescribeAsync(response));
        await AssertStock(world.Controlled.Id, world.Controlled.Stock);
        await AssertStock(world.Bulk.Id, world.Bulk.Stock);
        await AssertStock(world.Bystander.Id, world.Bystander.Stock);
        await AssertPhaseCost(world.PhaseId, world.PhaseCost);
        await AssertNoMovementOrWithdrawalItem(world.Controlled.Id);
        await AssertNoMovementOrWithdrawalItem(world.Bulk.Id);
        await AssertNoMovementOrWithdrawalItem(world.Bystander.Id);
    }

    private async Task AssertSupervisorWithdrawal(
        HttpResponseMessage response,
        Guid supervisorId,
        Guid? clientSuppliedApprover,
        World world,
        decimal quantity)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertStock(world.Controlled.Id, world.Controlled.Stock - quantity);
        await AssertPhaseCost(world.PhaseId, world.PhaseCost + (world.Controlled.Cost * quantity));
        await AssertStock(world.Bulk.Id, world.Bulk.Stock);
        await AssertStock(world.Bystander.Id, world.Bystander.Stock);
        await AssertNoMovementOrWithdrawalItem(world.Bystander.Id);

        var movement = await SingleMovementAsync(world.Controlled.Id);
        Assert.Equal(StockMovementType.ProjectConsumption, movement.MovementType);
        Assert.Equal(-quantity, movement.Quantity);
        Assert.Equal(world.Controlled.Cost, movement.UnitCost);
        Assert.Equal(world.ProjectId, movement.ProjectId);
        Assert.Equal(world.PhaseId, movement.ProjectPhaseId);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var item = await db.StockWithdrawalItems.AsNoTracking().SingleAsync(i => i.ProductId == world.Controlled.Id);
        Assert.Equal(quantity, item.Quantity);
        Assert.Equal(world.Controlled.Cost, item.UnitCostSnapshot);
        Assert.Equal(world.Controlled.Cost * quantity, item.TotalCost);
        var withdrawal = await db.StockWithdrawals.AsNoTracking().SingleAsync(w => w.Id == item.StockWithdrawalId);
        Assert.Equal(supervisorId, withdrawal.ApprovedByUserId);
        Assert.Equal(world.ProjectId, withdrawal.ProjectId);
        Assert.Equal(world.PhaseId, withdrawal.ProjectPhaseId);
        Assert.NotEqual(clientSuppliedApprover, withdrawal.ApprovedByUserId);
    }

    private async Task<HttpResponseMessage> PostWithdrawalAsync(
        string? token,
        World world,
        IEnumerable<object> items,
        Guid? approvedByUserId)
    {
        var payload = new Dictionary<string, object?>
        {
            ["projectId"] = world.ProjectId,
            ["projectPhaseId"] = world.PhaseId,
            ["warehouseId"] = world.WarehouseId,
            ["requestedByUserId"] = Guid.NewGuid(),
            ["withdrawalNumber"] = "VALE-" + Guid.NewGuid().ToString("N")[..12],
            ["description"] = "Materiales para hormigonado",
            ["items"] = items.ToArray()
        };
        if (approvedByUserId.HasValue)
            payload["approvedByUserId"] = approvedByUserId.Value;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Inventory/withdraw")
        {
            Content = JsonContent.Create(payload)
        };
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return await _client.SendAsync(request);
    }

    private static object Line(StockedProduct product, decimal quantity) => new
    {
        productId = product.Id,
        productName = product.Name,
        quantity
    };

    private async Task<RegisteredCaller> RegisterAndLoginAsync(string? role)
    {
        var username = "user-" + Guid.NewGuid().ToString("N");
        var registerBody = new Dictionary<string, object?>
        {
            ["username"] = username,
            ["password"] = PlaceholderPassword
        };
        if (role != null)
            registerBody["role"] = role;

        var register = await _client.PostAsJsonAsync("/api/Auth/register", registerBody);
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);
        var registered = await register.Content.ReadFromJsonAsync<UserIdentity>();
        Assert.NotNull(registered);
        Assert.NotEqual(Guid.Empty, registered.Id);

        var login = await _client.PostAsJsonAsync("/api/Auth/login", new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = PlaceholderPassword
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = await login.Content.ReadFromJsonAsync<LoginSession>();
        Assert.NotNull(session);
        Assert.False(string.IsNullOrWhiteSpace(session.Token));
        Assert.Equal(registered.Role, session.Role);

        return new RegisteredCaller(session.Token, registered.Id, registered.Role ?? "");
    }

    private async Task<World> CreateWorldAsync()
    {
        var branchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var phaseId = Guid.NewGuid();
        const decimal phaseCost = 15.50m;

        var controlled = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Cemento",
            Sku = "SKU-" + Guid.NewGuid().ToString("N"),
            Description = "Alto valor",
            UnitPrice = 40m,
            CostPrice = 25m,
            Stock = 10m,
            IsActive = true,
            RequiresConsumptionControl = true
        };
        var bulk = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Arena",
            Sku = "SKU-" + Guid.NewGuid().ToString("N"),
            Description = "Granel",
            UnitPrice = 5m,
            CostPrice = 2m,
            Stock = 30m,
            IsActive = true,
            RequiresConsumptionControl = false
        };
        var bystander = new Product
        {
            Id = Guid.NewGuid(),
            Name = "Griferia",
            Sku = "SKU-" + Guid.NewGuid().ToString("N"),
            Description = "No pedido",
            UnitPrice = 200m,
            CostPrice = 100m,
            Stock = 8m,
            IsActive = true,
            RequiresConsumptionControl = true
        };

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Branches.Add(new Branch { Id = branchId, Name = "Sucursal", Location = "Test", IsActive = true });
        db.Warehouses.Add(new Warehouse
        {
            Id = warehouseId,
            Name = "Panol",
            Location = "Nave",
            BranchId = branchId,
            IsMain = false,
            IsActive = true
        });
        db.Projects.Add(new Project
        {
            Id = projectId,
            Name = "Obra",
            Address = "Calle",
            IsActive = true
        });
        db.ProjectPhases.Add(new ProjectPhase
        {
            Id = phaseId,
            ProjectId = projectId,
            Name = "Losa",
            Description = "Fase",
            ActualMaterialCost = phaseCost,
            IsActive = true
        });
        db.Products.AddRange(controlled, bulk, bystander);
        await db.SaveChangesAsync();

        return new World(
            projectId,
            phaseId,
            warehouseId,
            phaseCost,
            new StockedProduct(controlled.Id, controlled.Name, controlled.Stock, controlled.CostPrice),
            new StockedProduct(bulk.Id, bulk.Name, bulk.Stock, bulk.CostPrice),
            new StockedProduct(bystander.Id, bystander.Name, bystander.Stock, bystander.CostPrice));
    }

    private async Task AssertStock(Guid productId, decimal expected)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stock = await db.Products.AsNoTracking().Where(p => p.Id == productId).Select(p => p.Stock).SingleAsync();
        Assert.Equal(expected, stock);
    }

    private async Task AssertPhaseCost(Guid phaseId, decimal expected)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cost = await db.ProjectPhases.AsNoTracking()
            .Where(p => p.Id == phaseId)
            .Select(p => p.ActualMaterialCost)
            .SingleAsync();
        Assert.Equal(expected, cost);
    }

    private async Task AssertNoMovementOrWithdrawalItem(Guid productId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.StockMovements.AnyAsync(m => m.ProductId == productId));
        Assert.False(await db.StockWithdrawalItems.AnyAsync(i => i.ProductId == productId));
    }

    private async Task<StockMovement> SingleMovementAsync(Guid productId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.StockMovements.AsNoTracking().SingleAsync(m => m.ProductId == productId);
    }

    private async Task AssertUserStillExistsWithRole(Guid userId, string role)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        Assert.Equal(role, user.Role);
    }

    private static async Task<string> DescribeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return $"status {(int)response.StatusCode}: {body}";
    }

    private sealed record RegisteredCaller(string Token, Guid UserId, string Role);

    private sealed class UserIdentity
    {
        public Guid Id { get; set; }
        public string? Role { get; set; }
    }

    private sealed class LoginSession
    {
        public string Token { get; set; } = "";
        public string? Role { get; set; }
    }

    private sealed record StockedProduct(Guid Id, string Name, decimal Stock, decimal Cost);

    private sealed record World(
        Guid ProjectId,
        Guid PhaseId,
        Guid WarehouseId,
        decimal PhaseCost,
        StockedProduct Controlled,
        StockedProduct Bulk,
        StockedProduct Bystander);
}

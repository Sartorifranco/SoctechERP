using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Xunit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Tests;

[Collection(DispatchApprovalCollection.Name)]
public sealed class DispatchApprovalTests
{
    private static readonly Guid SeedBranchId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid SeedWarehouseId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private const string SupervisorRole = "Supervisor";
    private const string NonSupervisorRole = "Admin";
    private const string PlaceholderPassword = "placeholder-not-a-secret";

    private readonly DispatchApprovalFixture _fixture;
    private readonly HttpClient _client;

    public DispatchApprovalTests(DispatchApprovalFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreateClient();
    }

    [Fact]
    public async Task Anonymous_dispatch_of_controlled_product_does_not_reduce_on_hand_or_book_consumption()
    {
        var projectId = await SeedProjectAsync("Obra controlada");
        var product = await SeedProductAsync("Cemento", stock: 10m, cost: 25.50m, requiresControl: true);
        var forgedApprover = Guid.NewGuid();

        _fixture.Divergence.Reset();
        _fixture.Divergence.Arm = true;
        try
        {
            var response = await PostDispatchAsync(token: null, projectId, new[]
            {
                Line(product.Id, quantity: 4)
            }, forgedApprover);

            await AssertControlledStockHeldAsync(product.Id, expectedStock: 10m, response);
        }
        finally
        {
            _fixture.Divergence.Arm = false;
        }
    }

    [Fact]
    public async Task Default_control_flag_blocks_anonymous_dispatch()
    {
        var projectId = await SeedProjectAsync("Obra default");
        var product = await SeedProductAsync("Griferia", stock: 8m, cost: 40m, requiresControl: null);

        await using (var scope = _fixture.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var flag = await db.Products.Where(p => p.Id == product.Id)
                .Select(p => p.RequiresConsumptionControl)
                .SingleAsync();
            Assert.True(flag);
        }

        _fixture.Divergence.Reset();
        _fixture.Divergence.Arm = true;
        try
        {
            var response = await PostDispatchAsync(token: null, projectId, new[] { Line(product.Id, 2) }, Guid.NewGuid());
            await AssertControlledStockHeldAsync(product.Id, expectedStock: 8m, response);
        }
        finally
        {
            _fixture.Divergence.Arm = false;
        }
    }

    [Fact]
    public async Task Authenticated_non_supervisor_cannot_dispatch_controlled_product_even_with_forged_approver()
    {
        var projectId = await SeedProjectAsync("Obra admin");
        var product = await SeedProductAsync("Hierro", stock: 15m, cost: 18m, requiresControl: true);
        var token = await LoginAsync("capataz", NonSupervisorRole);

        _fixture.Divergence.Reset();
        _fixture.Divergence.Arm = true;
        try
        {
            var response = await PostDispatchAsync(token, projectId, new[] { Line(product.Id, 5) }, Guid.NewGuid());
            await AssertControlledStockHeldAsync(product.Id, expectedStock: 15m, response);
        }
        finally
        {
            _fixture.Divergence.Arm = false;
        }
    }

    [Fact]
    public async Task Mixed_dispatch_does_not_reduce_the_controlled_line_or_an_unrelated_product()
    {
        var projectId = await SeedProjectAsync("Obra mixta");
        var bulk = await SeedProductAsync("Arena", stock: 100m, cost: 3m, requiresControl: false);
        var controlled = await SeedProductAsync("Cobre", stock: 6m, cost: 90m, requiresControl: true);
        var decoy = await SeedProductAsync("Decoy", stock: 7m, cost: 11m, requiresControl: true);

        _fixture.Divergence.Reset();
        _fixture.Divergence.Arm = true;
        try
        {
            var response = await PostDispatchAsync(token: null, projectId, new[]
            {
                Line(bulk.Id, 10),
                Line(controlled.Id, 2)
            }, Guid.NewGuid());

            await AssertControlledStockHeldAsync(controlled.Id, expectedStock: 6m, response);
            var decoyStock = await ReadStockAsync(decoy.Id);
            Assert.Equal(7m, decoyStock);
            Assert.Equal(0, await CountConsumptionAsync(decoy.Id));
        }
        finally
        {
            _fixture.Divergence.Arm = false;
        }
    }

    [Fact]
    public async Task Supervisor_dispatch_reduces_on_hand_and_books_consumption_at_current_cost()
    {
        var projectId = await SeedProjectAsync("Obra supervisor");
        var product = await SeedProductAsync("Valvula", stock: 9m, cost: 12.50m, requiresControl: true);
        var token = await LoginAsync("supervisor-obra", SupervisorRole);

        var response = await PostDispatchAsync(token, projectId, new[] { Line(product.Id, 3) }, forgedApprover: null);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);

        Assert.Equal(6m, await ReadStockAsync(product.Id));
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var movement = await db.StockMovements.SingleAsync(m =>
            m.ProductId == product.Id && m.MovementType == StockMovementType.ProjectConsumption);
        Assert.Equal(-3m, movement.Quantity);
        Assert.Equal(12.50m, movement.UnitCost);
        Assert.Equal(projectId, movement.ProjectId);
    }

    [Fact]
    public async Task Anonymous_dispatch_of_uncontrolled_product_still_reduces_on_hand()
    {
        var projectId = await SeedProjectAsync("Obra granel");
        var product = await SeedProductAsync("Agua", stock: 50m, cost: 1m, requiresControl: false);

        var response = await PostDispatchAsync(token: null, projectId, new[] { Line(product.Id, 5) }, forgedApprover: null);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        Assert.Equal(45m, await ReadStockAsync(product.Id));
        Assert.Equal(1, await CountConsumptionAsync(product.Id));
    }

    [Fact]
    public async Task Withdrawal_of_controlled_product_without_approver_does_not_reduce_on_hand()
    {
        var product = await SeedProductAsync("Porcelanato", stock: 12m, cost: 30m, requiresControl: true);
        var token = await LoginAsync("retiros", NonSupervisorRole);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await _client.PostAsJsonAsync("/api/Inventory/withdraw", new
        {
            projectId = Guid.NewGuid(),
            projectPhaseId = Guid.NewGuid(),
            warehouseId = SeedWarehouseId,
            requestedByUserId = Guid.NewGuid(),
            withdrawalNumber = "VALE-TEST-1",
            description = "retiro sin supervisor",
            items = new[]
            {
                new { productId = product.Id, quantity = 2m }
            }
        }, RequestJson);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(12m, await ReadStockAsync(product.Id));
        Assert.Equal(0, await CountConsumptionAsync(product.Id));
        Assert.Contains("Supervisor", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Anonymous_project_consumption_movement_does_not_reduce_controlled_warehouse_quantity()
    {
        var projectId = await SeedProjectAsync("Obra movimiento");
        var product = await SeedProductAsync("Cable", stock: 20m, cost: 8m, requiresControl: true);
        await SeedWarehouseQuantityAsync(product.Id, 20m);

        _fixture.Divergence.Reset();
        _fixture.Divergence.Arm = true;
        HttpResponseMessage response;
        try
        {
            response = await _client.PostAsJsonAsync("/api/StockMovements", new
            {
                productId = product.Id,
                branchId = SeedBranchId,
                sourceWarehouseId = SeedWarehouseId,
                projectId,
                movementType = "ProjectConsumption",
                quantity = 4m,
                unitCost = 8m,
                date = DateTime.UtcNow,
                description = "salida directa",
                reference = "SM-1"
            }, RequestJson);
        }
        finally
        {
            _fixture.Divergence.Arm = false;
        }

        Assert.Equal(20m, await ReadStockAsync(product.Id));
        Assert.Equal(20m, await ReadWarehouseQuantityAsync(product.Id));
        Assert.Equal(0, await CountConsumptionAsync(product.Id));
        Assert.Contains(response.StatusCode, new[]
        {
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden
        });
    }

    private async Task AssertControlledStockHeldAsync(Guid productId, decimal expectedStock, HttpResponseMessage response)
    {
        Assert.Equal(expectedStock, await ReadStockAsync(productId));
        Assert.Equal(0, await CountConsumptionAsync(productId));
        Assert.Equal(0, await CountDispatchLinesAsync(productId));
        Assert.Contains(response.StatusCode, new[]
        {
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden
        });
    }

    private async Task<HttpResponseMessage> PostDispatchAsync(
        string? token,
        Guid projectId,
        IEnumerable<object> items,
        Guid? forgedApprover)
    {
        if (token == null)
            _client.DefaultRequestHeaders.Authorization = null;
        else
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var payload = new Dictionary<string, object?>
        {
            ["projectId"] = projectId,
            ["note"] = "despacho",
            ["items"] = items.ToArray()
        };
        if (forgedApprover.HasValue)
            payload["approvedByUserId"] = forgedApprover.Value;

        return await _client.PostAsJsonAsync("/api/Dispatch", payload, RequestJson);
    }

    private static object Line(Guid productId, double quantity) => new
    {
        id = Guid.NewGuid(),
        productId,
        quantity,
        projectPhaseName = "General"
    };

    private async Task<string> LoginAsync(string username, string role)
    {
        var password = PlaceholderPassword;
        await using (var scope = _fixture.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.Users.AnyAsync(u => u.Username == username))
            {
                db.Users.Add(new User
                {
                    Id = Guid.NewGuid(),
                    Username = username,
                    Password = password,
                    Role = role
                });
                await db.SaveChangesAsync();
            }
        }

        var response = await _client.PostAsJsonAsync("/api/Auth/login", new
        {
            username,
            password
        }, RequestJson);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("token").GetString()
            ?? throw new InvalidOperationException("Login did not return a token.");
    }

    private async Task<Guid> SeedProjectAsync(string name)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = new Project { Id = Guid.NewGuid(), Name = name };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project.Id;
    }

    private async Task<Product> SeedProductAsync(string name, decimal stock, decimal cost, bool? requiresControl)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = name,
            Sku = "SKU-" + Guid.NewGuid().ToString("N"),
            Stock = stock,
            CostPrice = cost,
            IsActive = true
        };
        if (requiresControl.HasValue)
            product.RequiresConsumptionControl = requiresControl.Value;

        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    private async Task SeedWarehouseQuantityAsync(Guid productId, decimal quantity)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ProductStocks.Add(new ProductStock
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            WarehouseId = SeedWarehouseId,
            Quantity = quantity
        });
        await db.SaveChangesAsync();
    }

    private async Task<decimal> ReadStockAsync(Guid productId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Products.Where(p => p.Id == productId).Select(p => p.Stock).SingleAsync();
    }

    private async Task<decimal> ReadWarehouseQuantityAsync(Guid productId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ProductStocks
            .Where(p => p.ProductId == productId && p.WarehouseId == SeedWarehouseId)
            .Select(p => p.Quantity)
            .SingleAsync();
    }

    private async Task<int> CountConsumptionAsync(Guid productId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.StockMovements.CountAsync(m =>
            m.ProductId == productId && m.MovementType == StockMovementType.ProjectConsumption);
    }

    private async Task<int> CountDispatchLinesAsync(Guid productId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.DispatchItems.CountAsync(i => i.ProductId == productId);
    }

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);
}

public sealed class DispatchApprovalFixture : WebApplicationFactory<DispatchController>, IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=file:dispatch-approval?mode=memory&cache=shared");

    public SecondProductLookupDivergenceInterceptor Divergence { get; } = new();

    public DispatchApprovalFixture()
    {
        _connection.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(
            "ConnectionStrings:DefaultConnection",
            "Data Source=file:dispatch-approval?mode=memory&cache=shared");

        builder.ConfigureTestServices(services =>
        {
            var optionsDescriptors = services
                .Where(d => d.ServiceType == typeof(DbContextOptions<AppDbContext>)
                    || d.ServiceType == typeof(DbContextOptions))
                .ToList();
            foreach (var descriptor in optionsDescriptors)
                services.Remove(descriptor);

            services.AddDbContext<AppDbContext>(options =>
            {
                options.UseSqlite(_connection);
                options.AddInterceptors(Divergence);
            });
        });
    }

    public async Task InitializeAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureDeletedAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _connection.DisposeAsync();
    }
}

[CollectionDefinition(DispatchApprovalCollection.Name)]
public sealed class DispatchApprovalCollection : ICollectionFixture<DispatchApprovalFixture>
{
    public const string Name = "Dispatch approval";
}

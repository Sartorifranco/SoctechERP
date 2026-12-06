using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for project-consumption costing. These assertions describe the fixed behavior:
/// a project consumption is stored only after the source warehouse on-hand quantity
/// decreases, and every cost total uses the product's catalog cost.
/// </summary>
public sealed class ProjectConsumptionCostInflationTests : IAsyncLifetime
{
    private const decimal CatalogCost = 25.50m;
    private const decimal OnHand = 10m;
    private const decimal AttackerUnitCost = 1_000_000m;
    private static readonly Guid BranchId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid SeedWarehouseId = Guid.Parse("DDDDDDDD-DDDD-DDDD-DDDD-DDDDDDDDDDDD");

    private WebApplication _app = null!;
    private HttpClient _client = null!;

    static ProjectConsumptionCostInflationTests()
    {
        // Program.cs sets this before the host builds so Npgsql accepts the timestamps the model uses.
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
        builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(ConnectionString));
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(StockMovementsController).Assembly)
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            });

        // Same shape as Program.cs: JWT is registered and there is no fallback authorization policy.
        // The key is a placeholder. These tests never create or send a token.
        var placeholderKey = System.Text.Encoding.ASCII.GetBytes("test-placeholder-key-not-a-secret-0000");
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.RequireHttpsMetadata = false;
                options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(placeholderKey),
                    ValidateIssuer = false,
                    ValidateAudience = false
                };
            });
        builder.Services.AddAuthorization();

        _app = builder.Build();
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _client = _app.GetTestServer().CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private static string ConnectionString =>
        Environment.GetEnvironmentVariable("SOCTECH_TEST_CONNECTION")
        ?? "Host=127.0.0.1;Port=5432;Database=soctech_cost_tests;Username=soctech_test";

    [Theory]
    [InlineData("ProjectConsumption", false)]
    [InlineData("ProjectConsumption", true)]
    [InlineData("projectconsumption", false)]
    [InlineData("Consumption", false)]
    [InlineData("consumption", false)]
    public async Task AnonymousConsumptionWithoutSourceWarehouse_DoesNotChangeCostOrStock(string movementType, bool explicitNullWarehouse)
    {
        var scenario = await SeedAsync();
        var body = MovementJson(scenario, movementType, quantity: 4m, includeSourceWarehouse: false, explicitNullWarehouse: explicitNullWarehouse);

        var response = await _client.PostAsync("/api/StockMovements", AsJson(body));
        var responseText = await response.Content.ReadAsStringAsync();

        await AssertUntouchedAsync(scenario);
        Assert.False(response.IsSuccessStatusCode, $"Anonymous post was accepted: {(int)response.StatusCode} {responseText}");
    }

    [Fact]
    public async Task DirectConsumptionWithoutSourceWarehouse_DoesNotChangeCostOrStock()
    {
        var scenario = await SeedAsync();
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new StockMovementsController(db);

        var result = await controller.PostStockMovement(MovementDto(scenario, "ProjectConsumption", quantity: 4m, sourceWarehouseId: null));

        await AssertUntouchedAsync(scenario);
        Assert.False(IsSuccess(result.Result!), $"Controller accepted a consumption with no source warehouse: {Describe(result.Result!)}");
    }

    [Fact]
    public async Task ConsumptionWithSourceWarehouse_UsesCatalogCostAndDeductsThatWarehouse()
    {
        var scenario = await SeedAsync();
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new StockMovementsController(db);

        var result = await controller.PostStockMovement(MovementDto(scenario, "ProjectConsumption", quantity: 4m, sourceWarehouseId: scenario.WarehouseId));

        Assert.True(IsSuccess(result.Result!), Describe(result.Result!));

        var onHand = await OnHandAsync(scenario);
        Assert.Equal(OnHand - 4m, onHand);

        var movement = await SingleConsumptionAsync(scenario);
        Assert.Equal(CatalogCost, movement.UnitCost);
        Assert.Equal(scenario.WarehouseId, movement.SourceWarehouseId);
        Assert.Equal(4m, movement.Quantity);
        Assert.NotEqual(AttackerUnitCost, movement.UnitCost);

        Assert.Equal(CatalogCost * 4m, await ProjectSpendAsync(scenario.ProjectId));
        Assert.Equal(CatalogCost * 4m, await ReportSpendAsync(scenario.ProjectId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NonPositiveConsumption_DoesNotIncreaseCostOrOnHand(bool withWarehouse)
    {
        var scenario = await SeedAsync();
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new StockMovementsController(db);

        var result = await controller.PostStockMovement(MovementDto(
            scenario,
            "ProjectConsumption",
            quantity: -4m,
            sourceWarehouseId: withWarehouse ? scenario.WarehouseId : null));

        Assert.False(IsSuccess(result.Result!), Describe(result.Result!));
        await AssertUntouchedAsync(scenario);
    }

    [Fact]
    public async Task ConsumptionAboveOnHand_LeavesNoMovementAndNoCost()
    {
        var scenario = await SeedAsync();
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new StockMovementsController(db);

        var result = await controller.PostStockMovement(MovementDto(
            scenario,
            "ProjectConsumption",
            quantity: OnHand + 1m,
            sourceWarehouseId: scenario.WarehouseId));

        Assert.False(IsSuccess(result.Result!), Describe(result.Result!));
        await AssertUntouchedAsync(scenario);
    }

    [Fact]
    public async Task HttpConsumptionWithSourceWarehouse_IgnoresClientUnitCost()
    {
        var scenario = await SeedAsync();
        var body = MovementJson(scenario, "ProjectConsumption", quantity: 4m, includeSourceWarehouse: true, explicitNullWarehouse: false);

        var response = await _client.PostAsync("/api/StockMovements", AsJson(body));
        var responseText = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, responseText);

        var onHand = await OnHandAsync(scenario);
        Assert.Equal(OnHand - 4m, onHand);
        Assert.Equal(CatalogCost * 4m, await ProjectSpendAsync(scenario.ProjectId));
        Assert.Equal(CatalogCost * 4m, await ReportSpendAsync(scenario.ProjectId));

        var movement = await SingleConsumptionAsync(scenario);
        Assert.Equal(CatalogCost, movement.UnitCost);
        Assert.Equal(scenario.WarehouseId, movement.SourceWarehouseId);
    }

    private async Task AssertUntouchedAsync(Scenario scenario)
    {
        Assert.Equal(OnHand, await OnHandAsync(scenario));
        Assert.Equal(0m, await ProjectSpendAsync(scenario.ProjectId));
        Assert.Equal(0m, await ReportSpendAsync(scenario.ProjectId));
        Assert.Equal(0, await ConsumptionCountAsync(scenario));
    }

    private async Task<Scenario> SeedAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var productId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        db.Products.Add(new Product
        {
            Id = productId,
            Name = "Cemento",
            Sku = productId.ToString("N"),
            CostPrice = CatalogCost,
            Stock = OnHand,
            IsActive = true
        });
        db.Projects.Add(new Project
        {
            Id = projectId,
            Name = "Obra Norte",
            Address = "Cordoba",
            StartDate = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        });
        db.ProductStocks.Add(new ProductStock
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            WarehouseId = SeedWarehouseId,
            Quantity = OnHand
        });
        await db.SaveChangesAsync();
        return new Scenario(productId, projectId, SeedWarehouseId);
    }

    private async Task<decimal> OnHandAsync(Scenario scenario)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ProductStocks
            .Where(stock => stock.ProductId == scenario.ProductId && stock.WarehouseId == scenario.WarehouseId)
            .Select(stock => stock.Quantity)
            .SingleAsync();
    }

    private async Task<int> ConsumptionCountAsync(Scenario scenario)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.StockMovements.CountAsync(movement =>
            movement.ProjectId == scenario.ProjectId &&
            movement.MovementType == StockMovementType.ProjectConsumption);
    }

    private async Task<StockMovement> SingleConsumptionAsync(Scenario scenario)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.StockMovements.SingleAsync(movement =>
            movement.ProjectId == scenario.ProjectId &&
            movement.MovementType == StockMovementType.ProjectConsumption);
    }

    private async Task<decimal> ProjectSpendAsync(Guid projectId)
    {
        var response = await _client.GetAsync($"/api/projects/{projectId}/costs");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("totalSpent").GetDecimal();
    }

    private async Task<decimal> ReportSpendAsync(Guid projectId)
    {
        var response = await _client.GetAsync($"/api/reports/project-costs/{projectId}");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("totalSpent").GetDecimal();
    }

    private static StockMovementDto MovementDto(Scenario scenario, string movementType, decimal quantity, Guid? sourceWarehouseId)
    {
        return new StockMovementDto
        {
            ProductId = scenario.ProductId,
            BranchId = BranchId,
            SourceWarehouseId = sourceWarehouseId,
            ProjectId = scenario.ProjectId,
            MovementType = movementType,
            Quantity = quantity,
            UnitCost = AttackerUnitCost,
            Date = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc),
            Description = "consumo",
            Reference = "VALE-TEST"
        };
    }

    private static Dictionary<string, object?> MovementJson(Scenario scenario, string movementType, decimal quantity, bool includeSourceWarehouse, bool explicitNullWarehouse)
    {
        var body = new Dictionary<string, object?>
        {
            ["productId"] = scenario.ProductId,
            ["branchId"] = BranchId,
            ["projectId"] = scenario.ProjectId,
            ["movementType"] = movementType,
            ["quantity"] = quantity,
            ["unitCost"] = AttackerUnitCost,
            ["date"] = "2026-06-01T12:00:00Z",
            ["description"] = "consumo",
            ["reference"] = "VALE-TEST"
        };
        if (includeSourceWarehouse)
            body["sourceWarehouseId"] = scenario.WarehouseId;
        else if (explicitNullWarehouse)
            body["sourceWarehouseId"] = null;
        return body;
    }

    private static JsonContent AsJson(Dictionary<string, object?> body)
    {
        return JsonContent.Create(body);
    }

    private static bool IsSuccess(IActionResult result)
    {
        var status = result switch
        {
            ObjectResult objectResult => objectResult.StatusCode ?? 200,
            StatusCodeResult statusResult => statusResult.StatusCode,
            _ => 500
        };
        return status is >= 200 and < 300;
    }

    private static string Describe(IActionResult result)
    {
        return result switch
        {
            ObjectResult objectResult => $"{objectResult.StatusCode} {objectResult.Value}",
            StatusCodeResult status => status.StatusCode.ToString(),
            _ => result.GetType().Name
        };
    }

    private sealed record Scenario(Guid ProductId, Guid ProjectId, Guid WarehouseId);
}

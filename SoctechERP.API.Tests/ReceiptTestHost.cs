using System.Data.Common;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;
using System.Text.Json.Serialization;

namespace SoctechERP.API.Tests;

/// <summary>
/// Hosts the real goods-receipt, inventory, and dispatch controllers.
/// The test scheme authenticates a principal with the same claims Login writes
/// (name, role, and "Id"). It does not embed the signing key.
/// </summary>
public sealed class ReceiptTestHost : IAsyncDisposable
{
    public static readonly Guid BranchId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    public static readonly Guid WarehouseId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private readonly string _directory;
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    private ReceiptTestHost(bool mutateQuantityAfterFirstItemRead)
    {
        _directory = Directory.CreateTempSubdirectory("goods-receipt-tests-").FullName;
        var databasePath = Path.Combine(_directory, "erp.db");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services.AddDbContext<AppDbContext>(options =>
        {
            options.UseSqlite($"Data Source={databasePath}");
            if (mutateQuantityAfterFirstItemRead)
                options.AddInterceptors(new SecondReadQuantityInterceptor());
        });

        builder.Services.AddScoped<LogisticsService>();
        builder.Services.AddAuthentication(TestAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(GoodsReceiptController).Assembly)
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        _client = new HttpClient();
    }

    public static async Task<ReceiptTestHost> StartAsync(bool mutateQuantityAfterFirstItemRead = false)
    {
        var host = new ReceiptTestHost(mutateQuantityAfterFirstItemRead);
        await host._app.StartAsync();
        host._client.BaseAddress = new Uri(host._app.Urls.Single());
        using var scope = host._app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync();
        return host;
    }

    public HttpClient CreateClient() => _client;

    public IServiceProvider Services => _app.Services;

    public async Task<T> InDb<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await action(db);
    }

    public Task InDb(Func<AppDbContext, Task> action) =>
        InDb(async db =>
        {
            await action(db);
            return true;
        });

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "TestBearer";

    public TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var header))
            return Task.FromResult(AuthenticateResult.NoResult());

        var raw = header.ToString();
        const string prefix = "Bearer ";
        if (!raw.StartsWith(prefix, StringComparison.Ordinal))
            return Task.FromResult(AuthenticateResult.Fail("missing bearer"));

        string? role = null;
        string? id = null;
        foreach (var part in raw[prefix.Length..].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            if (pieces.Length != 2) continue;
            if (pieces[0] == "role") role = pieces[1];
            if (pieces[0] == "id") id = pieces[1];
        }

        if (string.IsNullOrEmpty(role) || !Guid.TryParse(id, out var userId))
            return Task.FromResult(AuthenticateResult.Fail("missing claims"));

        var claims = new[]
        {
            new Claim(ClaimTypes.Name, "receipt-test-user"),
            new Claim(ClaimTypes.Role, role),
            new Claim("Id", userId.ToString())
        };
        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

/// <summary>
/// After the receipt line is first read, the stored received quantity changes.
/// A confirm that uses the snapshot it checked keeps the original quantity.
/// A confirm that reads the line again and posts that later value applies the swapped quantity.
/// </summary>
public sealed class SecondReadQuantityInterceptor : DbCommandInterceptor
{
    private int _itemReads;

    public override InterceptionResult DataReaderDisposing(
        DbCommand command,
        DataReaderDisposingEventData eventData,
        InterceptionResult result)
    {
        if (command.CommandText.Contains("GoodsReceiptItems", StringComparison.OrdinalIgnoreCase)
            && command.CommandText.Contains("WHERE \"g\".\"Id\"", StringComparison.Ordinal)
            && Interlocked.Increment(ref _itemReads) == 1
            && command.Connection != null)
        {
            using var update = command.Connection.CreateCommand();
            update.Transaction = command.Transaction;
            update.CommandText = """UPDATE "GoodsReceiptItems" SET "QuantityReceived" = 1000000 WHERE "QuantityReceived" <> 1000000""";
            update.ExecuteNonQuery();
        }

        return base.DataReaderDisposing(command, eventData, result);
    }
}

public sealed class ReceiptWorld
{
    public const decimal StartStock = 10m;
    public const decimal StartCost = 100m;
    public const decimal OrderQuantity = 10m;
    public const decimal OrderPrice = 40m;

    public Guid ValuableProductId { get; private set; }
    public Guid OrderedProductId { get; private set; }
    public Guid PurchaseOrderId { get; private set; }
    public Guid SuperAdminId { get; private set; }
    public Guid OrdinaryUserId { get; private set; }
    public Guid AdminId { get; private set; }
    public Guid StockInUserId { get; private set; }
    public Guid DisabledStockInUserId { get; private set; }
    public Guid ProjectId { get; private set; }
    public Guid PhaseId { get; private set; }

    public static async Task<ReceiptWorld> SeedAsync(ReceiptTestHost host)
    {
        var world = new ReceiptWorld
        {
            ValuableProductId = Guid.NewGuid(),
            OrderedProductId = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            SuperAdminId = Guid.NewGuid(),
            OrdinaryUserId = Guid.NewGuid(),
            AdminId = Guid.NewGuid(),
            StockInUserId = Guid.NewGuid(),
            DisabledStockInUserId = Guid.NewGuid(),
            ProjectId = Guid.NewGuid(),
            PhaseId = Guid.NewGuid()
        };

        await host.InDb(async db =>
        {
            db.Products.Add(Product(world.ValuableProductId, "Cement", "SKU-CEMENT"));
            db.Products.Add(Product(world.OrderedProductId, "Sand", "SKU-SAND"));

            db.PurchaseOrders.Add(new PurchaseOrder
            {
                Id = world.PurchaseOrderId,
                OrderNumber = "OC-TEST",
                ProviderId = Guid.NewGuid(),
                Date = DateTime.UtcNow,
                Status = "Pending",
                Items = new List<PurchaseOrderItem>
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        PurchaseOrderId = world.PurchaseOrderId,
                        ProductId = world.OrderedProductId,
                        Quantity = (double)OrderQuantity,
                        UnitPrice = OrderPrice
                    }
                }
            });

            db.Users.Add(User(world.SuperAdminId, "superadmin", "SuperAdmin"));
            db.Users.Add(User(world.OrdinaryUserId, "ordinary", "User"));
            db.Users.Add(User(world.AdminId, "admin", "Admin"));
            db.Users.Add(User(world.StockInUserId, "receiver", "User"));
            db.Users.Add(User(world.DisabledStockInUserId, "former-receiver", "User"));

            var stockIn = await db.SystemModules.SingleAsync(m => m.Code == "STOCK_IN");
            db.UserPermissions.Add(new UserPermission
            {
                Id = Guid.NewGuid(),
                UserId = world.StockInUserId,
                ModuleId = stockIn.Id,
                IsEnabled = true
            });
            db.UserPermissions.Add(new UserPermission
            {
                Id = Guid.NewGuid(),
                UserId = world.DisabledStockInUserId,
                ModuleId = stockIn.Id,
                IsEnabled = false
            });

            db.Projects.Add(new Project
            {
                Id = world.ProjectId,
                Name = "Obra Norte",
                Address = "Cordoba",
                IsActive = true
            });
            db.ProjectPhases.Add(new ProjectPhase
            {
                Id = world.PhaseId,
                ProjectId = world.ProjectId,
                Name = "Estructura",
                Budget = 0,
                ActualMaterialCost = 0
            });

            await db.SaveChangesAsync();
        });

        return world;
    }

    public Task<Guid> InsertDraftAsync(
        ReceiptTestHost host,
        Guid productId,
        decimal quantityReceived,
        Guid? purchaseOrderId = null,
        decimal quantityOrdered = 1m)
    {
        var receiptId = Guid.NewGuid();
        return host.InDb(async db =>
        {
            db.GoodsReceipts.Add(new GoodsReceipt
            {
                Id = receiptId,
                CompanyId = Guid.NewGuid(),
                PurchaseOrderId = purchaseOrderId ?? PurchaseOrderId,
                ProviderId = Guid.NewGuid(),
                ProviderName = "Test Provider",
                RemitoNumber = "R-SEEDED",
                ReceptionDate = DateTime.UtcNow,
                TargetWarehouseId = ReceiptTestHost.WarehouseId,
                TargetBranchId = ReceiptTestHost.BranchId,
                ReceivedByUserId = SuperAdminId,
                Status = ReceiptStatus.Draft,
                Items = new List<GoodsReceiptItem>
                {
                    new()
                    {
                        Id = Guid.NewGuid(),
                        GoodsReceiptId = receiptId,
                        ProductId = productId,
                        ProductName = "seeded",
                        QuantityOrdered = quantityOrdered,
                        QuantityReceived = quantityReceived
                    }
                }
            });
            await db.SaveChangesAsync();
            return receiptId;
        });
    }

    private static Product Product(Guid id, string name, string sku) => new()
    {
        Id = id,
        Name = name,
        Sku = sku,
        Stock = StartStock,
        CostPrice = StartCost,
        UnitPrice = 150m,
        IsActive = true,
        RequiresConsumptionControl = true
    };

    private static User User(Guid id, string username, string role) => new()
    {
        Id = id,
        Username = username,
        Password = "placeholder",
        Role = role
    };
}

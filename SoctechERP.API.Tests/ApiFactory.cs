using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Tests;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public SaveGateInterceptor Gate { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
        {
            RemoveEfRegistrations(services);

            services.AddSingleton(Gate);
            services.AddDbContext<AppDbContext>((sp, options) =>
            {
                options.UseInMemoryDatabase("PurchaseOrderReceiptTests");
                options.AddInterceptors(sp.GetRequiredService<SaveGateInterceptor>());
            });

            services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
            });
        });
    }

    public HttpClient CreateAnonymousClient() => CreateClient();

    public HttpClient CreateReceiverClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.HeaderName, "receiver");
        return client;
    }

    public async Task<Product> SeedProductAsync(decimal stock, decimal cost, string name)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = name,
            Sku = Guid.NewGuid().ToString("N"),
            Stock = stock,
            CostPrice = cost,
            UnitPrice = cost,
            IsActive = true,
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product;
    }

    public async Task<Guid> SeedPendingOrderAsync(Guid productId, double quantity, decimal unitPrice)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var order = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            OrderNumber = "OC-SEED",
            ProviderId = Guid.NewGuid(),
            Status = "Pending",
            Date = DateTime.UtcNow,
            TotalAmount = 0,
            Items =
            [
                new PurchaseOrderItem
                {
                    ProductId = productId,
                    Quantity = quantity,
                    UnitPrice = unitPrice,
                },
            ],
        };
        db.PurchaseOrders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    public async Task<Guid> SeedProjectConsumptionAsync(Guid productId, decimal quantity)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = "Obra " + Guid.NewGuid().ToString("N")[..8],
            Address = "Sitio",
        };
        db.Projects.Add(project);
        db.StockMovements.Add(new StockMovement
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            ProjectId = project.Id,
            BranchId = Guid.NewGuid(),
            Quantity = quantity,
            UnitCost = 1m,
            MovementType = StockMovementType.ProjectConsumption,
            Date = DateTime.UtcNow,
            Description = "Consumo de prueba",
        });
        await db.SaveChangesAsync();
        return project.Id;
    }

    public async Task<Product> ReloadProductAsync(Guid id)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Products.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    public async Task<int> ReceiptMovementsAsync(Guid productId)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.StockMovements.CountAsync(m =>
            m.ProductId == productId && m.MovementType == StockMovementType.PurchaseReception);
    }

    public async Task<int> PurchaseOrderCountAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.PurchaseOrders.CountAsync();
    }

    private static void RemoveEfRegistrations(IServiceCollection services)
    {
        var remove = services.Where(descriptor =>
        {
            var serviceName = descriptor.ServiceType.FullName ?? string.Empty;
            var implementationName = descriptor.ImplementationType?.FullName ?? string.Empty;
            return serviceName.Contains("DbContext", StringComparison.Ordinal)
                || serviceName.Contains("Npgsql", StringComparison.Ordinal)
                || implementationName.Contains("Npgsql", StringComparison.Ordinal)
                || implementationName.Contains("DbContext", StringComparison.Ordinal);
        }).ToList();

        foreach (var descriptor in remove)
            services.Remove(descriptor);
    }
}

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Hosts the real API and replaces only the database provider so the tests
/// do not need a PostgreSQL server. Authentication, controllers, and services
/// stay the ones the product registers.
/// </summary>
public sealed class ErpApiFactory : WebApplicationFactory<GoodsReceiptController>
{
    private readonly string _databaseName = "session-identity-" + Guid.NewGuid().ToString("N");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureServices(services =>
        {
            var registrations = services.Where(descriptor =>
                descriptor.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                descriptor.ServiceType == typeof(DbContextOptions) ||
                descriptor.ServiceType == typeof(AppDbContext)).ToList();

            foreach (var registration in registrations)
                services.Remove(registration);

            services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(_databaseName));
        });
    }

    public async Task EnsureDatabaseAsync()
    {
        using var scope = Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await context.Database.EnsureCreatedAsync();
    }
}

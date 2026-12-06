using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Boots the real API entry point. The database is PostgreSQL, which is what
/// Program.cs migrates and what the dashboard aggregate runs on.
/// </summary>
public sealed class ErpApplication : WebApplicationFactory<TreasuryController>
{
    public const string ConnectionString =
        "Host=localhost;Port=5432;Database=soctech_payable_tests;Username=soctech_test;Password=test-password";

    static ErpApplication()
    {
        // Program.cs reads this before the host is built. The value is a
        // local test login, not a credential from the application.
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", ConnectionString);
    }

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            var remove = services.Where(d =>
                d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                d.ServiceType == typeof(DbContextOptions) ||
                d.ServiceType == typeof(AppDbContext) ||
                (d.ServiceType.IsGenericType &&
                 d.ServiceType.Name.Contains("IDbContextOptionsConfiguration", StringComparison.Ordinal))).ToList();

            foreach (var descriptor in remove)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<AppDbContext>(options => options.UseNpgsql(ConnectionString));
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.Migrate();
        return host;
    }
}

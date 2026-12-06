using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Boots the real API host and points its database at a local SQLite file.
/// Program.cs registers PostgreSQL first; that registration is removed so
/// product creation and dispatch run through the same controllers against a
/// database the test can create.
/// </summary>
public sealed class ErpAppFactory : WebApplicationFactory<ProductsController>
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"soctech-erp-stock-{Guid.NewGuid():N}.db");

    public string DatabasePath => _databasePath;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services =>
        {
            // Program.cs registers PostgreSQL. Replace that registration so the
            // same controllers run against a local file the test can create.
            var existing = services.Where(d =>
                d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                d.ServiceType == typeof(DbContextOptions) ||
                d.ServiceType == typeof(AppDbContext)).ToList();
            foreach (var descriptor in existing)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<AppDbContext>(options =>
                options.UseSqlite($"Data Source={_databasePath}"));
        });
    }

    public async Task ResetDatabaseAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureDeletedAsync();
        await db.Database.EnsureCreatedAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        TryDelete(_databasePath);
        TryDelete(_databasePath + "-journal");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}

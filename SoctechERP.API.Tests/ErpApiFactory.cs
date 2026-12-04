using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Hosts the real API. The product database provider is replaced with SQLite so the
/// withdrawal transaction can commit and roll back without a PostgreSQL server.
/// Schema comes from the EF model (EnsureCreated), not the Npgsql migrations.
/// </summary>
public sealed class ErpApiFactory : WebApplicationFactory<InventoryController>
{
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), $"soctech-wd-{Guid.NewGuid():N}.db");
    private bool _ready;

    public string ConnectionString => $"Data Source={_dbFile}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Do not use the developer connection string. The placeholder never authenticates anywhere.
        builder.UseSetting(
            "ConnectionStrings:DefaultConnection",
            "Host=127.0.0.1;Port=9;Timeout=1;Username=placeholder;Password=placeholder;Database=placeholder");

        builder.ConfigureServices(services =>
        {
            var registrations = services.Where(d =>
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>)
                    || d.ServiceType == typeof(DbContextOptions)
                    || d.ServiceType == typeof(AppDbContext))
                .ToList();
            foreach (var registration in registrations)
                services.Remove(registration);

            services.AddDbContext<AppDbContext>(options => options.UseSqlite(ConnectionString));
        });
    }

    public void EnsureDatabase()
    {
        if (_ready)
            return;

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureDeleted();
        db.Database.EnsureCreated();
        _ready = true;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        TryDelete(_dbFile);
        TryDelete(_dbFile + "-journal");
        TryDelete(_dbFile + "-wal");
        TryDelete(_dbFile + "-shm");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}

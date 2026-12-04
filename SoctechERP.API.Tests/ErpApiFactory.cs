using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

public sealed class ErpApiFactory : WebApplicationFactory<AuthController>
{
    public const string SqliteConnectionString = "Data Source=file:soctech-auth-tests?mode=memory&cache=shared";

    private readonly SqliteConnection _keepAlive;

    public ErpApiFactory()
    {
        // Override the committed connection string before the host reads configuration.
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__DefaultConnection",
            "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1;Command Timeout=1");
        Environment.SetEnvironmentVariable("Jwt__SigningKey", TestTokens.ConfiguredSigningKey);
        Environment.SetEnvironmentVariable("Jwt__Issuer", TestTokens.Issuer);
        Environment.SetEnvironmentVariable("Jwt__Audience", TestTokens.Audience);

        _keepAlive = new SqliteConnection(SqliteConnectionString);
        _keepAlive.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(TestTokens.FindApiDirectory());
        builder.UseEnvironment("Development");
        builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1;Command Timeout=1",
                ["Jwt:SigningKey"] = TestTokens.ConfiguredSigningKey,
                ["Jwt:Issuer"] = TestTokens.Issuer,
                ["Jwt:Audience"] = TestTokens.Audience,
            });
        });

        builder.ConfigureServices(services =>
        {
            RemoveDbContextRegistrations(services);
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(SqliteConnectionString));
        });
    }

    public DbScope OpenDb()
    {
        var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        return new DbScope(db, scope);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _keepAlive.Dispose();
    }

    private static void RemoveDbContextRegistrations(IServiceCollection services)
    {
        var descriptors = services.Where(d =>
                d.ServiceType == typeof(DbContextOptions<AppDbContext>)
                || d.ServiceType == typeof(DbContextOptions)
                || d.ServiceType == typeof(AppDbContext))
            .ToList();
        foreach (var descriptor in descriptors)
            services.Remove(descriptor);
    }
}

public sealed class DbScope : IDisposable
{
    private readonly IServiceScope _scope;

    public DbScope(AppDbContext db, IServiceScope scope)
    {
        Db = db;
        _scope = scope;
    }

    public AppDbContext Db { get; }

    public void Dispose() => _scope.Dispose();
}

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

public sealed class ErpApiFactory : WebApplicationFactory<AuthController>
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"soctech-erp-auth-{Guid.NewGuid():N}.db");
    private bool _schemaReady;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));

        // Placeholders for a fix that loads the signing key, issuer, and audience from configuration.
        // They are not the attacker key and they are not read from product source.
        builder.UseSetting("Jwt:Key", "test-host-signing-key-placeholder");
        builder.UseSetting("Jwt:Issuer", "test-issuer");
        builder.UseSetting("Jwt:Audience", "test-audience");
        builder.UseSetting("Authentication:Jwt:Key", "test-host-signing-key-placeholder");
        builder.UseSetting("Authentication:Jwt:Issuer", "test-issuer");
        builder.UseSetting("Authentication:Jwt:Audience", "test-audience");
        builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused");

        builder.ConfigureServices(services =>
        {
            var descriptors = services.Where(d =>
                    (d.ServiceType.FullName?.Contains("AppDbContext", StringComparison.Ordinal) ?? false) ||
                    (d.ImplementationType?.FullName?.Contains("AppDbContext", StringComparison.Ordinal) ?? false))
                .ToList();
            foreach (var descriptor in descriptors)
                services.Remove(descriptor);

            services.AddDbContext<AppDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        });
    }

    public AppDbContext CreateDb()
    {
        var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!_schemaReady)
        {
            // Startup Migrate() targets PostgreSQL migrations and can leave a partial schema.
            // Rebuild from the current model so the actions under test persist the same entities.
            db.Database.EnsureDeleted();
            db.Database.EnsureCreated();
            _schemaReady = TableExists(db, "Products");
            if (!_schemaReady)
                throw new InvalidOperationException("The test host did not create the Products table.");
        }

        return db;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (File.Exists(_databasePath))
                    File.Delete(_databasePath);
            }
            catch (IOException)
            {
            }
        }
    }

    private static bool TableExists(AppDbContext db, string table)
    {
        var connection = db.Database.GetDbConnection();
        var openedHere = connection.State != System.Data.ConnectionState.Open;
        if (openedHere)
            connection.Open();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "$name";
            parameter.Value = table;
            command.Parameters.Add(parameter);
            var count = Convert.ToInt32(command.ExecuteScalar());
            return count > 0;
        }
        finally
        {
            if (openedHere)
                connection.Close();
        }
    }
}

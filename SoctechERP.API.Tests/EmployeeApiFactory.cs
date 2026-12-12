using System.Reflection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Hosts the real API entry point. Program is internal, so the factory is constructed by reflection.
/// </summary>
public sealed class EmployeeApiFactory : IDisposable
{
    private readonly IDisposable _factory;
    private readonly string _databasePath;
    public HttpClient Client { get; }
    public IServiceProvider Services { get; }
    public EmployeeQueryGuard QueryGuard { get; } = new();

    public EmployeeApiFactory()
    {
        var programType = typeof(SoctechERP.API.Controllers.EmployeesController).Assembly.GetType("Program")
            ?? throw new InvalidOperationException("The API entry point Program was not found.");

        var factoryType = typeof(WebApplicationFactory<>).MakeGenericType(programType);
        var created = Activator.CreateInstance(factoryType)
            ?? throw new InvalidOperationException("Could not create the web application factory.");

        _databasePath = Path.Combine(Path.GetTempPath(), $"soctech-employee-import-{Guid.NewGuid():N}.db");
        var guard = QueryGuard;

        var withBuilder = factoryType.GetMethod("WithWebHostBuilder", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException("WithWebHostBuilder was not found.");

        var configured = withBuilder.Invoke(created, new object[]
        {
            (Action<IWebHostBuilder>)(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureTestServices(services =>
                {
                    var remove = services.Where(d =>
                        d.ServiceType == typeof(DbContextOptions<AppDbContext>)
                        || d.ServiceType == typeof(DbContextOptions)
                        || d.ServiceType == typeof(AppDbContext)).ToList();
                    foreach (var descriptor in remove)
                    {
                        services.Remove(descriptor);
                    }

                    services.AddDbContext<AppDbContext>(options =>
                        options.UseSqlite($"Data Source={_databasePath}").AddInterceptors(guard));
                });
            })
        }) ?? throw new InvalidOperationException("WithWebHostBuilder returned null.");

        _factory = (IDisposable)configured;
        var configuredType = configured.GetType();
        Client = (HttpClient)configuredType.GetMethod("CreateClient", Type.EmptyTypes)!
            .Invoke(configured, null)!;
        Services = (IServiceProvider)configuredType.GetProperty("Services")!.GetValue(configured)!;
        Client.Timeout = TimeSpan.FromMinutes(2);

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureDeleted();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
        try
        {
            if (File.Exists(_databasePath))
            {
                File.Delete(_databasePath);
            }
        }
        catch (IOException)
        {
        }
    }
}

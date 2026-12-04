using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Boots the real API host and swaps only the database for an in-memory store.
/// TreasuryController is the marker type in the entry assembly; the generated Program entry point still runs.
/// </summary>
public sealed class TreasuryApiFactory : WebApplicationFactory<TreasuryController>
{
    public const string DatabaseName = "TreasuryNegativeAmountTests";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
        {
            var registrations = services.Where(descriptor =>
                descriptor.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                descriptor.ServiceType == typeof(DbContextOptions) ||
                descriptor.ServiceType == typeof(AppDbContext)).ToList();

            foreach (var registration in registrations)
                services.Remove(registration);

            services.AddDbContext<AppDbContext>(options =>
                options.UseInMemoryDatabase(DatabaseName));
        });
    }
}

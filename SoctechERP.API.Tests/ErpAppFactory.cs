using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

public sealed class ErpAppFactory : WebApplicationFactory<ProjectCertificatesController>
{
    public const string DefaultConnectionString =
        "Host=127.0.0.1;Port=5432;Database=soctech_cert_test;Username=soctech_test;Password=placeholder";

    public CertificateReadBarrier Barrier { get; } = new();

    public string ConnectionString { get; }

    public ErpAppFactory()
    {
        var configured = Environment.GetEnvironmentVariable("SOCTECH_TEST_CONNECTION");
        ConnectionString = string.IsNullOrWhiteSpace(configured) ? DefaultConnectionString : configured;
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", ConnectionString);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:DefaultConnection", ConnectionString);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(Barrier);

            var optionsDescriptors = services
                .Where(d => d.ServiceType == typeof(DbContextOptions<AppDbContext>))
                .ToList();
            foreach (var descriptor in optionsDescriptors)
            {
                services.Remove(descriptor);
            }

            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(ConnectionString).AddInterceptors(Barrier));
        });
    }
}

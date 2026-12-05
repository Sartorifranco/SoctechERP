using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;

namespace SoctechERP.API.Tests;

/// <summary>
/// Hosts the real API pipeline. Each request's client address is
/// Connection.RemoteIpAddress, taken from the X-Test-Client header and then
/// removed so production code must use the connection address.
/// </summary>
public sealed class SignInApiFactory : WebApplicationFactory<Program>
{
    public const string ClientAddressHeader = "X-Test-Client";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(
            "ConnectionStrings:DefaultConnection",
            "Host=127.0.0.1;Port=1;Database=unused;Username=placeholder;Password=placeholder-not-a-secret");

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, ClientAddressStartupFilter>();
            ReplaceDatabase(services);
        });
    }

    private static void ReplaceDatabase(IServiceCollection services)
    {
        var removed = services.Where(descriptor =>
            descriptor.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
            descriptor.ServiceType == typeof(DbContextOptions) ||
            descriptor.ServiceType == typeof(AppDbContext) ||
            (descriptor.ServiceType.IsGenericType &&
             descriptor.ServiceType.GetGenericTypeDefinition().FullName ==
                "Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration`1" &&
             descriptor.ServiceType.GenericTypeArguments[0] == typeof(AppDbContext)) ||
            (descriptor.ServiceType.FullName?.Contains("Npgsql", StringComparison.Ordinal) ?? false) ||
            (descriptor.ImplementationType?.FullName?.Contains("Npgsql", StringComparison.Ordinal) ?? false))
            .ToList();

        foreach (var descriptor in removed)
            services.Remove(descriptor);

        services.AddDbContext<AppDbContext>(options =>
            options.UseInMemoryDatabase("SignInSecurityTests"));
    }

    private sealed class ClientAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Headers.TryGetValue(ClientAddressHeader, out var raw)
                        && IPAddress.TryParse(raw.ToString(), out var address))
                    {
                        context.Connection.RemoteIpAddress = address;
                        context.Request.Headers.Remove(ClientAddressHeader);
                    }

                    await nextMiddleware();
                });
                next(app);
            };
        }
    }
}

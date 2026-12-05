using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using Xunit;

namespace SoctechERP.Tests;

public sealed class ReceiptRaceFixture : IAsyncLifetime
{
    public const string ViewerUsername = "receipt-race-viewer";
    public const string ViewerPassword = "placeholder";

    private readonly string _databaseName = "soctechrace" + Guid.NewGuid().ToString("N");

    public string ConnectionString { get; }
    public OverlapGate Gate { get; } = new();
    public WebApplicationFactory<PurchaseOrdersController> Factory { get; private set; } = null!;
    public string ViewerToken { get; private set; } = "";

    public ReceiptRaceFixture()
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
        ConnectionString = $"Host=/var/run/postgresql;Database={_databaseName};Username={Environment.UserName}";
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", ConnectionString);
    }

    public async Task InitializeAsync()
    {
        var admin = $"Host=/var/run/postgresql;Database=postgres;Username={Environment.UserName}";
        await using (var connection = new NpgsqlConnection(admin))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"""CREATE DATABASE "{_databaseName}" """, connection);
            await create.ExecuteNonQueryAsync();
        }

        Factory = new ReceiptRaceFactory(ConnectionString, Gate);
        using var client = Factory.CreateClient();
        ViewerToken = await RegisterViewerAsync(client);
    }

    public async Task DisposeAsync()
    {
        if (Factory != null)
            await Factory.DisposeAsync();

        var admin = $"Host=/var/run/postgresql;Database=postgres;Username={Environment.UserName}";
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using (var stop = new NpgsqlCommand(
            """
            SELECT pg_terminate_backend(pid)
            FROM pg_stat_activity
            WHERE datname = @db AND pid <> pg_backend_pid()
            """, connection))
        {
            stop.Parameters.AddWithValue("db", _databaseName);
            await stop.ExecuteNonQueryAsync();
        }

        await using var drop = new NpgsqlCommand($"""DROP DATABASE IF EXISTS "{_databaseName}" """, connection);
        await drop.ExecuteNonQueryAsync();
    }

    public HttpClient CreateAnonymousClient() => Factory.CreateClient();

    public HttpClient CreateViewerClient()
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ViewerToken);
        return client;
    }

    public AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        return new AppDbContext(options);
    }

    private static async Task<string> RegisterViewerAsync(HttpClient client)
    {
        var register = await client.PostAsJsonAsync("/api/Auth/register", new
        {
            Username = ViewerUsername,
            Password = ViewerPassword,
            Role = "Viewer"
        });
        register.EnsureSuccessStatusCode();

        var login = await client.PostAsJsonAsync("/api/Auth/login", new
        {
            Username = ViewerUsername,
            Password = ViewerPassword
        });
        login.EnsureSuccessStatusCode();
        using var body = await login.Content.ReadFromJsonAsync<JsonDocument>();
        var token = body!.RootElement.GetProperty("token").GetString();
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Login did not return a token.");
        return token;
    }

    private sealed class ReceiptRaceFactory : WebApplicationFactory<PurchaseOrdersController>
    {
        private readonly string _connectionString;
        private readonly OverlapGate _gate;

        public ReceiptRaceFactory(string connectionString, OverlapGate gate)
        {
            _connectionString = connectionString;
            _gate = gate;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", _connectionString);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(_gate);
                services.AddSingleton<OverlapInterceptor>();

                var existing = services.Where(d =>
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    d.ServiceType == typeof(DbContextOptions) ||
                    d.ServiceType == typeof(AppDbContext)).ToList();
                foreach (var descriptor in existing)
                    services.Remove(descriptor);

                services.AddDbContext<AppDbContext>((sp, options) =>
                {
                    options.UseNpgsql(_connectionString);
                    options.AddInterceptors(sp.GetRequiredService<OverlapInterceptor>());
                });
            });
        }
    }
}

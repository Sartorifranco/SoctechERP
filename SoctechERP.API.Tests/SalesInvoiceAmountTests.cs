using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for sales-invoice amount handling. Requests go through the real API host
/// with no credentials. The tests fail while unchecked amounts are stored and
/// summed into monthly sales and retained balance.
///
/// The VAT rates the product offers on a sales invoice are 0, 10.5, and 21.
/// Retainage must be from 0 through 100. The server sets the invoice date and
/// the Issued status, then recomputes every derived amount.
/// </summary>
[Collection("sales-invoice-api")]
public class SalesInvoiceAmountTests
{
    private readonly SalesInvoiceApiFactory _factory;

    public SalesInvoiceAmountTests(SalesInvoiceApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task LegitimateInvoice_IsStoredWithServerTotals_AndMovesDashboard()
    {
        await _factory.ResetInvoicesAsync();
        var client = _factory.CreateClient();
        var beforeSales = await SalesMonth(client);
        var beforeRetained = await RetainedBalance(client);

        var response = await PostInvoice(client, new
        {
            clientName = "Cliente Legitimo",
            clientCuit = "30-00000000-1",
            projectId = _factory.ProjectId,
            concept = "Certificado",
            netAmount = 1000.00m,
            vatPercentage = 21.0m,
            retainagePercentage = 5.0m,
            invoiceDate = "1999-01-01T00:00:00Z",
            status = "Void",
            vatAmount = 1.0m,
            grossTotal = -999999.99m,
            retainageAmount = 1.0m,
            collectibleAmount = 1.0m
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);

        using var doc = JsonDocument.Parse(body);
        var stored = doc.RootElement;
        Assert.Equal(1000.00m, stored.GetProperty("netAmount").GetDecimal());
        Assert.Equal(21.0m, stored.GetProperty("vatPercentage").GetDecimal());
        Assert.Equal(210.00m, stored.GetProperty("vatAmount").GetDecimal());
        Assert.Equal(1210.00m, stored.GetProperty("grossTotal").GetDecimal());
        Assert.Equal(5.0m, stored.GetProperty("retainagePercentage").GetDecimal());
        Assert.Equal(50.00m, stored.GetProperty("retainageAmount").GetDecimal());
        Assert.Equal(1160.00m, stored.GetProperty("collectibleAmount").GetDecimal());
        Assert.Equal("Issued", stored.GetProperty("status").GetString());
        var storedDate = stored.GetProperty("invoiceDate").GetDateTime().ToUniversalTime();
        Assert.True(DateTime.UtcNow - storedDate < TimeSpan.FromMinutes(2),
            $"Invoice date {storedDate:o} was taken from the request instead of the server clock.");

        Assert.Equal(beforeSales + 1210.00m, await SalesMonth(client));
        Assert.Equal(beforeRetained + 50.00m, await RetainedBalance(client));
    }

    [Theory]
    [MemberData(nameof(AcceptedRates))]
    public async Task LegalVatAndRetainageRates_AreAccepted(decimal vat, decimal retainage)
    {
        await _factory.ResetInvoicesAsync();
        var client = _factory.CreateClient();

        var response = await PostInvoice(client, new
        {
            clientName = $"Cliente Tasa {vat}-{retainage}",
            projectId = _factory.ProjectId,
            netAmount = 200.00m,
            vatPercentage = vat,
            retainagePercentage = retainage
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body);

        var net = 200.00m;
        var vatAmount = net * (vat / 100m);
        var gross = net + vatAmount;
        var retainageAmount = retainage > 0 ? net * (retainage / 100m) : 0m;

        using var doc = JsonDocument.Parse(body);
        Assert.Equal(vatAmount, doc.RootElement.GetProperty("vatAmount").GetDecimal());
        Assert.Equal(gross, doc.RootElement.GetProperty("grossTotal").GetDecimal());
        Assert.Equal(retainageAmount, doc.RootElement.GetProperty("retainageAmount").GetDecimal());
        Assert.Equal(gross - retainageAmount, doc.RootElement.GetProperty("collectibleAmount").GetDecimal());
    }

    public static IEnumerable<object[]> AcceptedRates() =>
    [
        [0.0m, 0.0m],
        [10.5m, 5.0m],
        [21.0m, 10.0m],
        [21.0m, 100.0m]
    ];

    [Theory]
    [MemberData(nameof(RejectedInvoices))]
    public async Task UncheckedAmounts_AreRejected_AndDoNotMoveSalesOrRetainedBalance(
        string clientName,
        decimal net,
        decimal vat,
        decimal retainage)
    {
        await _factory.ResetInvoicesAsync();
        var client = _factory.CreateClient();
        var beforeSales = await SalesMonth(client);
        var beforeRetained = await RetainedBalance(client);
        var beforeCount = await InvoiceCount(client);

        // No Authorization header: the caller is anonymous.
        var response = await PostInvoice(client, new
        {
            clientName,
            clientCuit = "30-00000000-1",
            projectId = _factory.ProjectId,
            concept = "Certificado manipulado",
            netAmount = net,
            vatPercentage = vat,
            retainagePercentage = retainage,
            invoiceDate = DateTime.UtcNow.ToString("o"),
            status = "Issued",
            vatAmount = -1.0m,
            grossTotal = -1.0m,
            retainageAmount = -1.0m,
            collectibleAmount = -1.0m
        });

        var body = await response.Content.ReadAsStringAsync();
        var afterSales = await SalesMonth(client);
        var afterRetained = await RetainedBalance(client);
        Assert.True(
            response.StatusCode == HttpStatusCode.BadRequest
            && afterSales == beforeSales
            && afterRetained == beforeRetained,
            $"status={(int)response.StatusCode} sales {beforeSales} -> {afterSales} retained {beforeRetained} -> {afterRetained} body={body}");
        Assert.Equal(beforeCount, await InvoiceCount(client));
        Assert.DoesNotContain(await InvoiceNames(client), name => name == clientName);
    }

    public static IEnumerable<object[]> RejectedInvoices() =>
    [
        // Negative net makes the gross total negative. With a positive retainage rate the
        // derived retainage amount is negative too, so both dashboard sums move.
        ["Cliente Neto Negativo", -1000.00m, 21.0m, 5.0m],
        ["Cliente Neto Cero", 0.0m, 21.0m, 5.0m],
        // Tax outside the rates the product offers (0, 10.5, 21).
        ["Cliente IVA Extremo", 1000.00m, 1000.0m, 5.0m],
        ["Cliente IVA Negativo", 1000.00m, -150.0m, 5.0m],
        ["Cliente IVA Ajeno", 1000.00m, 27.0m, 5.0m],
        // Retainage outside 0 through 100.
        ["Cliente Retencion Negativa", 1000.00m, 21.0m, -10.0m],
        ["Cliente Retencion Sobre 100", 1000.00m, 21.0m, 150.0m]
    ];

    private static async Task<HttpResponseMessage> PostInvoice(HttpClient client, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/SalesInvoices")
        {
            Content = JsonContent.Create(payload)
        };
        return await client.SendAsync(request);
    }

    private static async Task<decimal> SalesMonth(HttpClient client)
    {
        var response = await client.GetAsync("/api/Dashboard/kpi");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("salesMonth").GetDecimal();
    }

    private static async Task<decimal> RetainedBalance(HttpClient client)
    {
        var response = await client.GetAsync("/api/SalesInvoices/retained-balance");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetDecimal();
    }

    private static async Task<int> InvoiceCount(HttpClient client)
    {
        return (await InvoiceNames(client)).Count;
    }

    private static async Task<List<string>> InvoiceNames(HttpClient client)
    {
        var response = await client.GetAsync("/api/SalesInvoices");
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("clientName").GetString() ?? "")
            .ToList();
    }
}

[CollectionDefinition("sales-invoice-api")]
public class SalesInvoiceApiCollection : ICollectionFixture<SalesInvoiceApiFactory>
{
}

/// <summary>
/// Starts the real API Program (internal top-level entry point) so requests
/// pass through the same middleware and controllers the product ships.
/// The database provider is swapped for an in-memory store so the test does
/// not need the configured PostgreSQL server. Invoice math and the dashboard
/// sums still run in the product's controllers.
/// </summary>
public sealed class SalesInvoiceApiFactory : IDisposable
{
    private readonly object _inner;
    private readonly Type _innerType;
    private readonly MethodInfo _createClient;

    public Guid ProjectId { get; } = Guid.NewGuid();

    public SalesInvoiceApiFactory()
    {
        var programType = typeof(SalesInvoicesController).Assembly.GetType("Program")
            ?? throw new InvalidOperationException("The API Program type was not found.");
        _innerType = typeof(ErpWebApplicationFactory<>).MakeGenericType(programType);
        _inner = Activator.CreateInstance(_innerType, ProjectId)
            ?? throw new InvalidOperationException("Could not create the API host.");
        _createClient = _innerType.GetMethod("CreateClient", Type.EmptyTypes)
            ?? throw new InvalidOperationException("CreateClient was not found.");

        using var warmup = CreateClient();
        warmup.GetAsync("/api/SalesInvoices").GetAwaiter().GetResult();
    }

    public HttpClient CreateClient() => (HttpClient)_createClient.Invoke(_inner, null)!;

    public async Task ResetInvoicesAsync()
    {
        var services = (IServiceProvider)_innerType.GetProperty("Services")!.GetValue(_inner)!;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.SalesInvoices.RemoveRange(db.SalesInvoices);
        await db.SaveChangesAsync();
    }

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}

public class ErpWebApplicationFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint> where TEntryPoint : class
{
    private readonly Guid _projectId;
    private readonly string _databaseName = "sales-invoices-" + Guid.NewGuid().ToString("N");

    public ErpWebApplicationFactory(Guid projectId)
    {
        _projectId = projectId;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(
            "ConnectionStrings:DefaultConnection",
            "Host=127.0.0.1;Port=1;Database=none;Username=postgres;Password=placeholder;Timeout=1");

        builder.ConfigureServices(services =>
        {
            var remove = services.Where(d =>
                d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                d.ServiceType == typeof(DbContextOptions) ||
                d.ServiceType == typeof(AppDbContext) ||
                (d.ServiceType.IsGenericType &&
                 d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration", StringComparison.Ordinal))
            ).ToList();

            foreach (var descriptor in remove)
                services.Remove(descriptor);

            services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(_databaseName));
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        if (!db.Projects.Any(p => p.Id == _projectId))
        {
            db.Projects.Add(new Project
            {
                Id = _projectId,
                Name = "Obra Test",
                IsActive = true
            });
        }
        if (!db.Wallets.Any())
        {
            db.Wallets.Add(new Wallet
            {
                Name = "Caja Test",
                Balance = 0,
                IsActive = true
            });
        }
        db.SaveChanges();
        return host;
    }
}

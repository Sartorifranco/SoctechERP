using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Controllers;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using SoctechERP.API.Services;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// The signed-in account must be the receiver, invoice creator, and exception
/// approver that gets stored. A user id in the request body must not survive,
/// and a session that does not carry an account id must be refused before any
/// receipt, invoice, or approval is written.
/// </summary>
public class SessionIdentityBindingTests : IClassFixture<ErpApiFactory>
{
    private const string PlaceholderPassword = "placeholder-password";

    private readonly ErpApiFactory _factory;

    public SessionIdentityBindingTests(ErpApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Goods_receipt_stores_the_authenticated_user_as_receiver()
    {
        await _factory.EnsureDatabaseAsync();
        using var client = _factory.CreateClient();

        var caller = await RegisterAsync(client, "receiver-caller");
        var victim = await RegisterAsync(client, "receiver-victim");
        await AuthenticateAsync(client, caller.Username);

        var purchaseOrderId = Guid.NewGuid();
        var remitoNumber = "R-" + Guid.NewGuid().ToString("N");
        var response = await client.PostAsJsonAsync("/api/GoodsReceipt", new
        {
            companyId = Guid.NewGuid(),
            purchaseOrderId,
            providerId = Guid.NewGuid(),
            providerName = "Proveedor de prueba",
            remitoNumber,
            targetWarehouseId = Guid.NewGuid(),
            targetBranchId = Guid.NewGuid(),
            receivedByUserId = victim.Id,
            items = new[]
            {
                new
                {
                    productId = Guid.NewGuid(),
                    productName = "Cemento",
                    quantityOrdered = 2m,
                    quantityReceived = 2m,
                    quantityRejected = 0m
                }
            }
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, "Creating a draft receipt as a signed-in user failed: " + (int)response.StatusCode + " " + body);

        var receiptId = JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
        var stored = await ReadAsync(context => context.GoodsReceipts.AsNoTracking().SingleAsync(receipt => receipt.Id == receiptId));

        Assert.Equal(caller.Id, stored.ReceivedByUserId);
        Assert.NotEqual(victim.Id, stored.ReceivedByUserId);
        Assert.Equal(ReceiptStatus.Draft, stored.Status);
    }

    [Fact]
    public async Task Supplier_invoice_stores_the_authenticated_user_as_creator()
    {
        await _factory.EnsureDatabaseAsync();
        using var client = _factory.CreateClient();

        var caller = await RegisterAsync(client, "invoice-caller");
        var victim = await RegisterAsync(client, "invoice-victim");
        await AuthenticateAsync(client, caller.Username);

        var invoiceNumber = "A-" + Guid.NewGuid().ToString("N")[..12];
        var response = await client.PostAsJsonAsync("/api/SupplierInvoices", new
        {
            invoiceNumber,
            invoiceType = "A",
            invoiceDate = DateTime.UtcNow,
            dueDate = DateTime.UtcNow.AddDays(15),
            providerId = Guid.NewGuid(),
            providerName = "Proveedor de prueba",
            netAmount = 100m,
            vatAmount = 21m,
            otherTaxes = 0m,
            totalAmount = 121m,
            createdByUserId = victim.Id,
            items = Array.Empty<object>()
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, "Creating a supplier invoice as a signed-in user failed: " + (int)response.StatusCode + " " + body);

        var invoiceId = JsonDocument.Parse(body).RootElement.GetProperty("invoiceId").GetGuid();
        var stored = await ReadAsync(context => context.SupplierInvoices.AsNoTracking().SingleAsync(invoice => invoice.Id == invoiceId));

        Assert.Equal(caller.Id, stored.CreatedByUserId);
        Assert.NotEqual(victim.Id, stored.CreatedByUserId);
    }

    [Fact]
    public async Task Exception_approval_records_the_authenticated_user()
    {
        await _factory.EnsureDatabaseAsync();
        using var client = _factory.CreateClient();

        var caller = await RegisterAsync(client, "approver-caller");
        var victim = await RegisterAsync(client, "approver-victim");
        await AuthenticateAsync(client, caller.Username);

        var exceptionId = await SeedOpenExceptionAsync(victim.Id);
        var response = await client.PostAsJsonAsync("/api/SupplierInvoices/approve-exception/" + exceptionId, "variance accepted");

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, "Approving an exception as a signed-in user failed: " + (int)response.StatusCode + " " + body);

        var stored = await ReadAsync(context => context.InvoiceExceptions.AsNoTracking().SingleAsync(exception => exception.Id == exceptionId));

        Assert.True(stored.IsResolved);
        Assert.Equal(caller.Id, stored.ResolvedByUserId);
        Assert.NotEqual(victim.Id, stored.ResolvedByUserId);
    }

    [Fact]
    public async Task Goods_receipt_without_an_account_id_is_refused_and_not_stored()
    {
        await _factory.EnsureDatabaseAsync();
        var remitoNumber = "R-anon-" + Guid.NewGuid().ToString("N");
        var receipt = DraftReceipt(remitoNumber, receivedByUserId: Guid.NewGuid());

        using var scope = _factory.Services.CreateScope();
        var controller = CreateReceiptController(scope, principalWithoutAccountId: true);
        var result = await controller.CreateDraft(receipt);

        Assert.False(IsSuccess(result), "A receipt session with no account id was accepted.");
        var stored = await ReadAsync(context => context.GoodsReceipts.AsNoTracking().AnyAsync(item => item.RemitoNumber == remitoNumber));
        Assert.False(stored, "A receipt was stored before the missing account id was refused.");
    }

    [Fact]
    public async Task Supplier_invoice_without_an_account_id_is_refused_and_not_stored()
    {
        await _factory.EnsureDatabaseAsync();
        var invoiceNumber = "A-anon-" + Guid.NewGuid().ToString("N")[..18];
        var invoice = DraftInvoice(invoiceNumber, createdByUserId: Guid.NewGuid());

        using var scope = _factory.Services.CreateScope();
        var controller = CreateInvoiceController(scope, principalWithoutAccountId: true);
        var result = await controller.Create(invoice);

        Assert.False(IsSuccess(result), "An invoice session with no account id was accepted.");
        var stored = await ReadAsync(context => context.SupplierInvoices.AsNoTracking().AnyAsync(item => item.InvoiceNumber == invoiceNumber));
        Assert.False(stored, "An invoice was stored before the missing account id was refused.");
    }

    [Fact]
    public async Task Exception_approval_without_an_account_id_is_refused_and_leaves_the_exception_open()
    {
        await _factory.EnsureDatabaseAsync();
        var exceptionId = await SeedOpenExceptionAsync(createdByUserId: Guid.NewGuid());

        using var scope = _factory.Services.CreateScope();
        var controller = CreateInvoiceController(scope, principalWithoutAccountId: true);
        var result = await controller.ApproveVariance(exceptionId, "variance accepted");

        Assert.False(IsSuccess(result), "An approval session with no account id was accepted.");
        var stored = await ReadAsync(context => context.InvoiceExceptions.AsNoTracking().SingleAsync(exception => exception.Id == exceptionId));
        Assert.False(stored.IsResolved, "The exception was resolved before the missing account id was refused.");
        Assert.Null(stored.ResolvedByUserId);
    }

    private async Task<RegisteredUser> RegisterAsync(HttpClient client, string namePrefix)
    {
        var username = namePrefix + "-" + Guid.NewGuid().ToString("N");
        var response = await client.PostAsJsonAsync("/api/Auth/register", new
        {
            username,
            password = PlaceholderPassword,
            role = "Operario"
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, "Registering a test user failed: " + (int)response.StatusCode);

        var id = JsonDocument.Parse(body).RootElement.GetProperty("id").GetGuid();
        return new RegisteredUser(id, username);
    }

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/Auth/login", new
        {
            username,
            password = PlaceholderPassword
        });

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, "Login failed: " + (int)response.StatusCode);

        var token = JsonDocument.Parse(body).RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private async Task<Guid> SeedOpenExceptionAsync(Guid createdByUserId)
    {
        var invoiceId = Guid.NewGuid();
        var exceptionId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        context.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = invoiceId,
            InvoiceNumber = "SEED-" + invoiceId.ToString("N")[..12],
            InvoiceType = "A",
            InvoiceDate = DateTime.UtcNow,
            DueDate = DateTime.UtcNow.AddDays(10),
            ProviderName = "Proveedor de prueba",
            CreatedByUserId = createdByUserId,
            Status = InvoiceStatus.BlockedByVariance
        });
        context.InvoiceExceptions.Add(new InvoiceException
        {
            Id = exceptionId,
            SupplierInvoiceId = invoiceId,
            Type = VarianceType.Price,
            ItemName = "Cemento",
            ExpectedValue = 100m,
            ActualValue = 140m,
            VarianceTotalAmount = 40m,
            Description = "Precio fuera de tolerancia",
            IsResolved = false
        });
        await context.SaveChangesAsync();
        return exceptionId;
    }

    private GoodsReceiptController CreateReceiptController(IServiceScope scope, bool principalWithoutAccountId)
    {
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new GoodsReceiptController(context, new LogisticsService(context));
        AttachPrincipal(controller, principalWithoutAccountId);
        return controller;
    }

    private SupplierInvoicesController CreateInvoiceController(IServiceScope scope, bool principalWithoutAccountId)
    {
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var controller = new SupplierInvoicesController(context, new PurchaseValidationService(context));
        AttachPrincipal(controller, principalWithoutAccountId);
        return controller;
    }

    private static void AttachPrincipal(ControllerBase controller, bool principalWithoutAccountId)
    {
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.Name, "session-without-account-id"),
                new Claim(ClaimTypes.Role, "Operario")
            },
            authenticationType: "Bearer");

        if (!principalWithoutAccountId)
            throw new InvalidOperationException("This helper only builds a session that has no account id.");

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };
    }

    private static GoodsReceipt DraftReceipt(string remitoNumber, Guid receivedByUserId)
    {
        return new GoodsReceipt
        {
            CompanyId = Guid.NewGuid(),
            PurchaseOrderId = Guid.NewGuid(),
            ProviderId = Guid.NewGuid(),
            ProviderName = "Proveedor de prueba",
            RemitoNumber = remitoNumber,
            TargetWarehouseId = Guid.NewGuid(),
            TargetBranchId = Guid.NewGuid(),
            ReceivedByUserId = receivedByUserId,
            Items = new List<GoodsReceiptItem>
            {
                new()
                {
                    ProductId = Guid.NewGuid(),
                    ProductName = "Cemento",
                    QuantityOrdered = 1m,
                    QuantityReceived = 1m,
                    QuantityRejected = 0m
                }
            }
        };
    }

    private static SupplierInvoice DraftInvoice(string invoiceNumber, Guid createdByUserId)
    {
        return new SupplierInvoice
        {
            InvoiceNumber = invoiceNumber,
            InvoiceType = "A",
            InvoiceDate = DateTime.UtcNow,
            DueDate = DateTime.UtcNow.AddDays(15),
            ProviderId = Guid.NewGuid(),
            ProviderName = "Proveedor de prueba",
            NetAmount = 10m,
            VatAmount = 2m,
            TotalAmount = 12m,
            CreatedByUserId = createdByUserId,
            Items = new List<SupplierInvoiceItem>()
        };
    }

    private async Task<T> ReadAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await query(context);
    }

    private static bool IsSuccess(IActionResult result)
    {
        return result switch
        {
            ObjectResult objectResult => (objectResult.StatusCode ?? StatusCodes.Status200OK) is >= 200 and < 300,
            StatusCodeResult statusResult => statusResult.StatusCode is >= 200 and < 300,
            _ => false
        };
    }

    private sealed record RegisteredUser(Guid Id, string Username);
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;
using Xunit;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for supplier-bill and sales-invoice settlement inside
/// POST /api/Treasury/transactions.
///
/// A movement may mark a supplier bill Posted only when it is an expense,
/// the amount is positive, the bill is MatchedOK or ApprovedByManager, and
/// the sum of positive expenses already applied to that same bill, including
/// this movement, covers TotalAmount. Blocked, draft, matching-pending, and
/// voided bills stay in their current status.
///
/// A movement may mark a sales invoice Paid only when it is income, the
/// amount is positive, and the sum of positive income applied to that same
/// invoice covers CollectibleAmount.
///
/// The caller sends no credential. These tests fail while a linked id alone
/// is enough to settle the document.
/// </summary>
public sealed class PayableWriteOffTests : IClassFixture<ErpApplication>, IAsyncLifetime
{
    private const string Password = "test-password";

    private readonly ErpApplication _app;
    private readonly HttpClient _client;
    private string _token = "";

    public PayableWriteOffTests(ErpApplication app)
    {
        _app = app;
        _client = app.CreateClient();
    }

    public async Task InitializeAsync()
    {
        var username = "clerk-" + Guid.NewGuid().ToString("N");
        var register = await _client.PostAsJsonAsync("/api/Auth/register", new
        {
            username,
            password = Password,
            role = "User"
        });
        Assert.True(register.IsSuccessStatusCode, $"Register failed: {(int)register.StatusCode}");

        var login = await _client.PostAsJsonAsync("/api/Auth/login", new
        {
            username,
            password = Password
        });
        Assert.True(login.IsSuccessStatusCode, $"Login failed: {(int)login.StatusCode}");
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        _token = body.GetProperty("token").GetString() ?? "";
        Assert.False(string.IsNullOrWhiteSpace(_token));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Unauthenticated_blocked_list_is_rejected()
    {
        var response = await _client.GetAsync("/api/SupplierInvoices/blocked");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Zero_amount_expense_leaves_matched_bill_in_dashboard_debt()
    {
        var walletId = await CreateWallet(0);
        var billId = await CreateMatchedBill(1500m, "FAC-ZERO");
        var debtBefore = await DebtPending();

        await PostMovement(walletId, "EXPENSE", 0m, supplierInvoiceId: billId);

        Assert.Equal(InvoiceStatus.MatchedOK, await SupplierStatus(billId));
        Assert.Equal(debtBefore, await DebtPending());
        Assert.Equal(0m, await WalletBalance(walletId));
    }

    [Fact]
    public async Task Income_does_not_post_a_supplier_bill()
    {
        var walletId = await CreateWallet(0);
        var billId = await CreateMatchedBill(800m, "FAC-IN");
        var debtBefore = await DebtPending();

        await PostMovement(walletId, "INCOME", 800m, supplierInvoiceId: billId);

        Assert.Equal(InvoiceStatus.MatchedOK, await SupplierStatus(billId));
        Assert.Equal(debtBefore, await DebtPending());
        Assert.Equal(800m, await WalletBalance(walletId));
    }

    [Fact]
    public async Task Non_positive_expense_does_not_change_wallet_balance_or_post_bill()
    {
        var walletId = await CreateWallet(1000m);
        var billId = await CreateMatchedBill(500m, "FAC-NEG");

        await PostMovement(walletId, "EXPENSE", -10m, supplierInvoiceId: billId);

        Assert.Equal(InvoiceStatus.MatchedOK, await SupplierStatus(billId));
        Assert.Equal(1000m, await WalletBalance(walletId));
    }

    [Fact]
    public async Task Unknown_movement_type_does_not_post_supplier_bill()
    {
        var walletId = await CreateWallet(5000m);
        var billId = await CreateMatchedBill(400m, "FAC-TYPE");
        var otherId = await CreateMatchedBill(400m, "FAC-TYPE-OTHER");

        await PostMovement(walletId, "TRANSFER", 400m, supplierInvoiceId: billId);

        Assert.Equal(InvoiceStatus.MatchedOK, await SupplierStatus(billId));
        Assert.Equal(InvoiceStatus.MatchedOK, await SupplierStatus(otherId));
    }

    [Fact]
    public async Task Partial_expenses_post_supplier_bill_only_when_sum_covers_open_balance()
    {
        var walletId = await CreateWallet(10000m);
        var billId = await CreateMatchedBill(100m, "FAC-PART");
        var debtBefore = await DebtPending();

        await PostMovement(walletId, "INCOME", 100m, supplierInvoiceId: billId);
        await PostMovement(walletId, "EXPENSE", 0m, supplierInvoiceId: billId);
        await PostMovement(walletId, "EXPENSE", 40m, supplierInvoiceId: billId);

        Assert.Equal(InvoiceStatus.MatchedOK, await SupplierStatus(billId));
        Assert.Equal(debtBefore, await DebtPending());

        await PostMovement(walletId, "EXPENSE", 60m, supplierInvoiceId: billId);

        Assert.Equal(InvoiceStatus.Posted, await SupplierStatus(billId));
        Assert.Equal(debtBefore - 100m, await DebtPending());
    }

    [Fact]
    public async Task Covering_expense_posts_matched_bill_and_removes_it_from_debt()
    {
        var walletId = await CreateWallet(10000m);
        var billId = await CreateMatchedBill(250m, "FAC-FULL");
        var debtBefore = await DebtPending();

        await PostMovement(walletId, "EXPENSE", 250m, supplierInvoiceId: billId);

        Assert.Equal(InvoiceStatus.Posted, await SupplierStatus(billId));
        Assert.Equal(debtBefore - 250m, await DebtPending());
        Assert.Equal(10000m - 250m, await WalletBalance(walletId));
    }

    [Fact]
    public async Task Blocked_bill_stays_on_approval_queue_until_manager_approval()
    {
        var walletId = await CreateWallet(10000m);
        var (blockedId, _) = await CreateBlockedBill(900m, "FAC-BLOCK");
        Assert.Contains(blockedId, await BlockedIds());

        await PostMovement(walletId, "EXPENSE", 900m, supplierInvoiceId: blockedId);

        Assert.Equal(InvoiceStatus.BlockedByVariance, await SupplierStatus(blockedId));
        Assert.Contains(blockedId, await BlockedIds());

        var (approvedId, exceptionId) = await CreateBlockedBill(640m, "FAC-APPROVE");
        var approve = await SendAsync(HttpMethod.Post, $"/api/SupplierInvoices/approve-exception/{exceptionId}", "price exception accepted", authorize: true);
        Assert.True(approve.IsSuccessStatusCode, $"Approve failed: {(int)approve.StatusCode} {await approve.Content.ReadAsStringAsync()}");
        Assert.Equal(InvoiceStatus.ApprovedByManager, await SupplierStatus(approvedId));
        Assert.DoesNotContain(approvedId, await BlockedIds());

        var debtBefore = await DebtPending();
        await PostMovement(walletId, "EXPENSE", 0m, supplierInvoiceId: approvedId);
        Assert.Equal(InvoiceStatus.ApprovedByManager, await SupplierStatus(approvedId));
        Assert.Equal(debtBefore, await DebtPending());

        await PostMovement(walletId, "EXPENSE", 640m, supplierInvoiceId: approvedId);
        Assert.Equal(InvoiceStatus.Posted, await SupplierStatus(approvedId));
        Assert.Equal(debtBefore - 640m, await DebtPending());
    }

    [Fact]
    public async Task Draft_matching_pending_and_voided_bills_are_not_posted_by_a_covering_expense()
    {
        var walletId = await CreateWallet(10000m);
        var draftId = await SeedSupplier(InvoiceStatus.Draft, 300m, "FAC-DRAFT");
        var pendingId = await SeedSupplier(InvoiceStatus.MatchingPending, 300m, "FAC-PEND");
        var voidedId = await SeedSupplier(InvoiceStatus.Voided, 300m, "FAC-VOID");

        await PostMovement(walletId, "EXPENSE", 300m, supplierInvoiceId: draftId);
        await PostMovement(walletId, "EXPENSE", 300m, supplierInvoiceId: pendingId);
        await PostMovement(walletId, "EXPENSE", 300m, supplierInvoiceId: voidedId);

        Assert.Equal(InvoiceStatus.Draft, await SupplierStatus(draftId));
        Assert.Equal(InvoiceStatus.MatchingPending, await SupplierStatus(pendingId));
        Assert.Equal(InvoiceStatus.Voided, await SupplierStatus(voidedId));
    }

    [Fact]
    public async Task Zero_or_expense_movement_does_not_mark_sales_invoice_paid()
    {
        var walletId = await CreateWallet(10000m);
        var salesId = await CreateSalesInvoice(100m);

        await PostMovement(walletId, "INCOME", 0m, salesInvoiceId: salesId);
        Assert.Equal("Issued", await SalesStatus(salesId));

        await PostMovement(walletId, "EXPENSE", 100m, salesInvoiceId: salesId);
        Assert.Equal("Issued", await SalesStatus(salesId));
    }

    [Fact]
    public async Task Sales_invoice_is_paid_only_when_income_sum_covers_collectible()
    {
        var walletId = await CreateWallet(0);
        var salesId = await CreateSalesInvoice(100m);

        await PostMovement(walletId, "INCOME", 40m, salesInvoiceId: salesId);
        Assert.Equal("Issued", await SalesStatus(salesId));

        await PostMovement(walletId, "EXPENSE", 60m, salesInvoiceId: salesId);
        Assert.Equal("Issued", await SalesStatus(salesId));

        await PostMovement(walletId, "INCOME", 60m, salesInvoiceId: salesId);
        Assert.Equal("Paid", await SalesStatus(salesId));
    }

    [Fact]
    public async Task Expense_that_posts_supplier_bill_does_not_mark_linked_sales_invoice_paid()
    {
        var walletId = await CreateWallet(10000m);
        var billId = await CreateMatchedBill(125m, "FAC-BOTH-EXP");
        var salesId = await CreateSalesInvoice(125m);

        await PostMovement(walletId, "EXPENSE", 125m, supplierInvoiceId: billId, salesInvoiceId: salesId);

        Assert.Equal(InvoiceStatus.Posted, await SupplierStatus(billId));
        Assert.Equal("Issued", await SalesStatus(salesId));
    }

    [Fact]
    public async Task Income_that_pays_sales_invoice_does_not_post_linked_supplier_bill()
    {
        var walletId = await CreateWallet(0);
        var billId = await CreateMatchedBill(125m, "FAC-BOTH-INC");
        var salesId = await CreateSalesInvoice(125m);
        var debtBefore = await DebtPending();

        await PostMovement(walletId, "INCOME", 125m, supplierInvoiceId: billId, salesInvoiceId: salesId);

        Assert.Equal("Paid", await SalesStatus(salesId));
        Assert.Equal(InvoiceStatus.MatchedOK, await SupplierStatus(billId));
        Assert.Equal(debtBefore, await DebtPending());
    }

    private async Task<Guid> CreateWallet(decimal balance)
    {
        var response = await _client.PostAsJsonAsync("/api/Treasury/wallets", new
        {
            name = "Caja test",
            type = "CASH",
            currency = "ARS",
            balance,
            isActive = true
        });
        Assert.True(response.IsSuccessStatusCode, $"Create wallet failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetGuid();
    }

    private async Task<Guid> CreateMatchedBill(decimal total, string number)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/SupplierInvoices", new
        {
            invoiceNumber = number,
            invoiceType = "A",
            invoiceDate = DateTime.UtcNow,
            dueDate = DateTime.UtcNow.AddDays(30),
            providerId = Guid.NewGuid(),
            providerName = "Proveedor test",
            netAmount = total,
            vatAmount = 0m,
            otherTaxes = 0m,
            totalAmount = total,
            status = "Draft",
            items = Array.Empty<object>()
        }, authorize: true);

        Assert.True(response.IsSuccessStatusCode, $"Create bill failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MatchedOK", body.GetProperty("status").GetString());
        return body.GetProperty("invoiceId").GetGuid();
    }

    private async Task<(Guid BillId, Guid ExceptionId)> CreateBlockedBill(decimal total, string number)
    {
        var productId = Guid.NewGuid();
        var order = await _client.PostAsJsonAsync("/api/PurchaseOrders", new
        {
            providerId = Guid.NewGuid(),
            totalAmount = 100m,
            items = new[]
            {
                new { productId, quantity = 1d, unitPrice = 100m }
            }
        });
        Assert.True(order.IsSuccessStatusCode, $"Create order failed: {(int)order.StatusCode} {await order.Content.ReadAsStringAsync()}");
        var orderBody = await order.Content.ReadFromJsonAsync<JsonElement>();
        var orderId = orderBody.GetProperty("id").GetGuid();

        var invoice = await SendAsync(HttpMethod.Post, "/api/SupplierInvoices", new
        {
            invoiceNumber = number,
            invoiceType = "A",
            invoiceDate = DateTime.UtcNow,
            dueDate = DateTime.UtcNow.AddDays(30),
            providerId = Guid.NewGuid(),
            providerName = "Proveedor bloqueado",
            relatedPurchaseOrderId = orderId,
            netAmount = total,
            vatAmount = 0m,
            otherTaxes = 0m,
            totalAmount = total,
            status = "Draft",
            items = new[]
            {
                new
                {
                    productId,
                    description = "Precio excedido",
                    quantity = 1m,
                    unitPrice = 200m,
                    totalLineAmount = total
                }
            }
        }, authorize: true);

        Assert.True(invoice.IsSuccessStatusCode, $"Create blocked bill failed: {(int)invoice.StatusCode} {await invoice.Content.ReadAsStringAsync()}");
        var invoiceBody = await invoice.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("BlockedByVariance", invoiceBody.GetProperty("status").GetString());
        var billId = invoiceBody.GetProperty("invoiceId").GetGuid();

        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var exceptionId = await db.InvoiceExceptions
            .Where(e => e.SupplierInvoiceId == billId)
            .Select(e => e.Id)
            .SingleAsync();
        return (billId, exceptionId);
    }

    private async Task<Guid> CreateSalesInvoice(decimal net)
    {
        var response = await _client.PostAsJsonAsync("/api/SalesInvoices", new
        {
            invoiceType = "A",
            clientName = "Cliente test",
            clientCuit = "20-00000000-0",
            projectId = Guid.NewGuid(),
            concept = "Certificado",
            netAmount = net,
            vatPercentage = 0m,
            retainagePercentage = 0m,
            status = "Issued"
        });
        Assert.True(response.IsSuccessStatusCode, $"Create sales invoice failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal(net, body.GetProperty("collectibleAmount").GetDecimal());
        Assert.Equal("Issued", await SalesStatus(id));
        return id;
    }

    private async Task<Guid> SeedSupplier(InvoiceStatus status, decimal total, string number)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = id,
            InvoiceNumber = number,
            InvoiceType = "A",
            InvoiceDate = DateTime.UtcNow,
            DueDate = DateTime.UtcNow.AddDays(10),
            ProviderId = Guid.NewGuid(),
            ProviderName = "Seed",
            NetAmount = total,
            VatAmount = 0,
            OtherTaxes = 0,
            TotalAmount = total,
            Status = status,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task PostMovement(
        Guid walletId,
        string type,
        decimal amount,
        Guid? supplierInvoiceId = null,
        Guid? salesInvoiceId = null)
    {
        var response = await _client.PostAsJsonAsync("/api/Treasury/transactions", new
        {
            walletId,
            type,
            amount,
            description = "mov-" + Guid.NewGuid().ToString("N"),
            relatedSupplierInvoiceId = supplierInvoiceId,
            relatedSalesInvoiceId = salesInvoiceId
        });

        // A refusal is a successful fix. A stored movement must be the one this
        // request named, and must not have settled a document the rules reject.
        if (response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (supplierInvoiceId is Guid supplier)
            {
                Assert.Equal(supplier, body.GetProperty("relatedSupplierInvoiceId").GetGuid());
            }
            if (salesInvoiceId is Guid sales)
            {
                Assert.Equal(sales, body.GetProperty("relatedSalesInvoiceId").GetGuid());
            }
        }
        else
        {
            Assert.True(
                (int)response.StatusCode is >= 400 and < 500,
                $"Movement failed closed with {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object payload, bool authorize)
    {
        var request = new HttpRequestMessage(method, url)
        {
            Content = JsonContent.Create(payload)
        };
        if (authorize)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }
        return await _client.SendAsync(request);
    }

    private async Task<InvoiceStatus> SupplierStatus(Guid id)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.SupplierInvoices.AsNoTracking().Where(i => i.Id == id).Select(i => i.Status).SingleAsync();
    }

    private async Task<string> SalesStatus(Guid id)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.SalesInvoices.AsNoTracking().Where(i => i.Id == id).Select(i => i.Status).SingleAsync();
    }

    private async Task<decimal> WalletBalance(Guid id)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Wallets.AsNoTracking().Where(w => w.Id == id).Select(w => w.Balance).SingleAsync();
    }

    private async Task<decimal> DebtPending()
    {
        var response = await _client.GetAsync("/api/Dashboard/kpi");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("debtPending").GetDecimal();
    }

    private async Task<List<Guid>> BlockedIds()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/SupplierInvoices/blocked");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToList();
    }

}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.Tests;

[Collection("erp")]
public class DuplicateSupplierInvoiceTests
{
    private const string PlaceholderPassword = "placeholder-password";
    private readonly ErpFactory _factory;

    public DuplicateSupplierInvoiceTests(ErpFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Anonymous_request_is_rejected_and_a_guest_with_no_permissions_cannot_book_the_same_bill_twice()
    {
        await _factory.ResetAsync();
        var providerId = Guid.NewGuid();
        const string number = "0001-00045822";
        const decimal firstAmount = 1500m;
        const decimal secondAmount = 9999m;

        using var anonymous = _factory.CreateClient();
        var unsigned = await anonymous.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, firstAmount));
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        Assert.Empty(await _factory.BillsAsync(providerId, number));

        using var client = await GuestClientAsync();
        var first = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, firstAmount));
        var firstBody = await ReadBodyAsync(first);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("MatchedOK", firstBody.GetProperty("status").GetString());
        var firstId = firstBody.GetProperty("invoiceId").GetGuid();

        var second = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, secondAmount));
        await AssertSinglePayableAsync(providerId, number, firstId, firstAmount, second.StatusCode);
    }

    [Fact]
    public async Task Purchase_order_price_inside_tolerance_still_cannot_be_booked_twice()
    {
        await _factory.ResetAsync();
        var providerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        const string number = "0002-00010001";
        const decimal unitPrice = 101m;
        const decimal total = 202m;

        using var client = await GuestClientAsync();
        var purchaseOrderId = await CreatePurchaseOrderAsync(client, providerId, productId, agreedUnitPrice: 100m);

        var first = await client.PostAsJsonAsync(
            "/api/SupplierInvoices",
            Bill(providerId, number, total, purchaseOrderId, productId, unitPrice));
        var firstBody = await ReadBodyAsync(first);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("MatchedOK", firstBody.GetProperty("status").GetString());
        var firstId = firstBody.GetProperty("invoiceId").GetGuid();

        var stored = await _factory.BillsAsync(providerId, number);
        var booked = Assert.Single(stored);
        Assert.Equal(InvoiceStatus.MatchedOK, booked.Status);
        Assert.Single(booked.Items);
        Assert.Equal(unitPrice, booked.Items.Single().UnitPrice);

        var second = await client.PostAsJsonAsync(
            "/api/SupplierInvoices",
            Bill(providerId, number, total, purchaseOrderId, productId, unitPrice));
        await AssertSinglePayableAsync(providerId, number, firstId, total, second.StatusCode);
    }

    [Fact]
    public async Task Concurrent_posts_of_the_same_bill_leave_one_payable()
    {
        await _factory.ResetAsync();
        var providerId = Guid.NewGuid();
        const string number = "0001-00045823";
        const decimal amount = 1500m;

        using var client = await GuestClientAsync();
        _factory.InsertGate.Arm();
        HttpResponseMessage[] responses;
        try
        {
            responses = await Task.WhenAll(
                client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount)),
                client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount)));
        }
        finally
        {
            _factory.InsertGate.Disarm();
        }

        var successes = responses.Count(r => r.IsSuccessStatusCode);
        var bills = await _factory.BillsAsync(providerId, number);
        var debt = await DebtAsync(client);
        var inserts = await _factory.CommittedInsertsAsync(providerId, number);
        Assert.True(
            successes == 1
            && bills.Count == 1
            && bills[0].TotalAmount == amount
            && bills[0].Status == InvoiceStatus.MatchedOK
            && debt == amount
            && inserts == 1
            && _factory.InsertGate.DelayedInserts == 1,
            $"successes={successes} rows={bills.Count} debt={debt} inserts={inserts} delayed={_factory.InsertGate.DelayedInserts} " +
            $"statuses={string.Join(",", responses.Select(r => (int)r.StatusCode))} commands={_factory.InsertGate.ObservedCommands.Count}");
    }

    [Fact]
    public async Task Blocked_bill_keeps_its_number_and_a_manager_approval_is_still_only_one_payable()
    {
        await _factory.ResetAsync();
        var providerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        const string number = "0003-00020002";
        const decimal total = 220m;

        using var client = await GuestClientAsync();
        var purchaseOrderId = await CreatePurchaseOrderAsync(client, providerId, productId, agreedUnitPrice: 100m);

        var blocked = await client.PostAsJsonAsync(
            "/api/SupplierInvoices",
            Bill(providerId, number, total, purchaseOrderId, productId, unitPrice: 110m));
        var blockedBody = await ReadBodyAsync(blocked);
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);
        Assert.Equal("BlockedByVariance", blockedBody.GetProperty("status").GetString());
        var invoiceId = blockedBody.GetProperty("invoiceId").GetGuid();
        Assert.Equal(0m, await DebtAsync(client));

        var repeatWhileBlocked = await client.PostAsJsonAsync(
            "/api/SupplierInvoices",
            Bill(providerId, number, total, purchaseOrderId, productId, unitPrice: 100m));
        await AssertSinglePayableAsync(providerId, number, invoiceId, total, repeatWhileBlocked.StatusCode, debtIncludesAmount: false);

        var exceptionId = await _factory.SingleExceptionIdAsync(invoiceId);
        var approval = await client.PostAsJsonAsync($"/api/SupplierInvoices/approve-exception/{exceptionId}", "manager approved the variance");
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var approved = Assert.Single(await _factory.BillsAsync(providerId, number));
        Assert.Equal(InvoiceStatus.ApprovedByManager, approved.Status);
        Assert.Equal(total, await DebtAsync(client));

        var repeatAfterApproval = await client.PostAsJsonAsync(
            "/api/SupplierInvoices",
            Bill(providerId, number, total, purchaseOrderId, productId, unitPrice: 100m));
        await AssertSinglePayableAsync(providerId, number, invoiceId, total, repeatAfterApproval.StatusCode);
    }

    [Fact]
    public async Task Paying_a_bill_does_not_free_its_number_for_a_second_booking()
    {
        await _factory.ResetAsync();
        var providerId = Guid.NewGuid();
        const string number = "0004-00030003";
        const decimal amount = 800m;

        using var client = await GuestClientAsync();
        var created = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount));
        var createdBody = await ReadBodyAsync(created);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var invoiceId = createdBody.GetProperty("invoiceId").GetGuid();

        var wallet = await client.PostAsJsonAsync("/api/Treasury/wallets", new { name = "Caja test", balance = amount });
        Assert.Equal(HttpStatusCode.Created, wallet.StatusCode);
        var walletId = (await ReadBodyAsync(wallet)).GetProperty("id").GetGuid();

        var payment = await client.PostAsJsonAsync("/api/Treasury/transactions", new
        {
            walletId,
            type = "EXPENSE",
            amount,
            description = "Pago factura",
            relatedSupplierInvoiceId = invoiceId
        });
        Assert.Equal(HttpStatusCode.OK, payment.StatusCode);
        var paid = Assert.Single(await _factory.BillsAsync(providerId, number));
        Assert.Equal(InvoiceStatus.Posted, paid.Status);
        Assert.Equal(0m, await DebtAsync(client));

        var second = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount));
        await AssertSinglePayableAsync(providerId, number, invoiceId, amount, second.StatusCode, debtIncludesAmount: false);
    }

    [Theory]
    [InlineData(InvoiceStatus.Draft)]
    [InlineData(InvoiceStatus.MatchingPending)]
    public async Task Non_voided_status_still_occupies_the_bill_number(InvoiceStatus status)
    {
        await _factory.ResetAsync();
        var providerId = Guid.NewGuid();
        var number = "0005-" + status;
        const decimal amount = 400m;

        using var client = await GuestClientAsync();
        var created = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount));
        var createdBody = await ReadBodyAsync(created);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var invoiceId = createdBody.GetProperty("invoiceId").GetGuid();
        await _factory.SetStatusAsync(invoiceId, status);

        var second = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount));
        await AssertSinglePayableAsync(providerId, number, invoiceId, amount, second.StatusCode, debtIncludesAmount: false);
    }

    [Fact]
    public async Task Voided_bill_can_be_entered_again_and_only_the_open_copy_is_debt()
    {
        await _factory.ResetAsync();
        var providerId = Guid.NewGuid();
        const string number = "0006-00040004";
        const decimal amount = 640m;

        using var client = await GuestClientAsync();
        var created = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount));
        var createdBody = await ReadBodyAsync(created);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var voidedId = createdBody.GetProperty("invoiceId").GetGuid();
        await _factory.SetStatusAsync(voidedId, InvoiceStatus.Voided);

        var again = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerId, number, amount));
        var againBody = await ReadBodyAsync(again);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("MatchedOK", againBody.GetProperty("status").GetString());
        var openId = againBody.GetProperty("invoiceId").GetGuid();
        Assert.NotEqual(voidedId, openId);

        var bills = await _factory.BillsAsync(providerId, number);
        Assert.Equal(2, bills.Count);
        Assert.Equal(InvoiceStatus.Voided, bills.Single(b => b.Id == voidedId).Status);
        Assert.Equal(InvoiceStatus.MatchedOK, bills.Single(b => b.Id == openId).Status);
        Assert.Equal(amount, await DebtAsync(client));
        Assert.Equal(2, await _factory.CommittedInsertsAsync(providerId, number));
    }

    [Fact]
    public async Task Same_number_for_another_provider_and_another_number_for_the_same_provider_both_count()
    {
        await _factory.ResetAsync();
        var providerA = Guid.NewGuid();
        var providerB = Guid.NewGuid();
        const string sharedNumber = "0007-00050005";

        using var client = await GuestClientAsync();
        var first = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerA, sharedNumber, 100m));
        var otherProvider = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerB, sharedNumber, 50m));
        var otherNumber = await client.PostAsJsonAsync("/api/SupplierInvoices", Bill(providerA, "0007-00050006", 40m));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherProvider.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherNumber.StatusCode);
        Assert.Single(await _factory.BillsAsync(providerA, sharedNumber));
        Assert.Single(await _factory.BillsAsync(providerB, sharedNumber));
        Assert.Equal(190m, await DebtAsync(client));
    }

    private async Task AssertSinglePayableAsync(
        Guid providerId,
        string number,
        Guid originalId,
        decimal originalAmount,
        HttpStatusCode secondStatus,
        bool debtIncludesAmount = true)
    {
        var bills = await _factory.BillsAsync(providerId, number);
        var bill = Assert.Single(bills);
        Assert.Equal(originalId, bill.Id);
        Assert.Equal(originalAmount, bill.TotalAmount);
        Assert.NotEqual(HttpStatusCode.OK, secondStatus);
        Assert.False(((int)secondStatus >= 200 && (int)secondStatus <= 299), $"second status {(int)secondStatus}");
        Assert.Equal(1, await _factory.CommittedInsertsAsync(providerId, number));

        using var client = _factory.CreateClient();
        var debt = await DebtAsync(client);
        Assert.Equal(debtIncludesAmount ? originalAmount : 0m, debt);
    }

    private async Task<HttpClient> GuestClientAsync()
    {
        var username = "guest-" + Guid.NewGuid().ToString("N");
        using var anonymous = _factory.CreateClient();
        var register = await anonymous.PostAsJsonAsync("/api/Auth/register", new
        {
            username,
            password = PlaceholderPassword,
            role = "Guest"
        });
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);

        var user = await _factory.UserAsync(username);
        Assert.Equal("Guest", user.Role);
        Assert.Equal(0, user.Permissions);

        var login = await anonymous.PostAsJsonAsync("/api/Auth/login", new
        {
            username,
            password = PlaceholderPassword
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await ReadBodyAsync(login)).GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<Guid> CreatePurchaseOrderAsync(HttpClient client, Guid providerId, Guid productId, decimal agreedUnitPrice)
    {
        var response = await client.PostAsJsonAsync("/api/PurchaseOrders", new
        {
            providerId,
            totalAmount = agreedUnitPrice * 2m,
            items = new[]
            {
                new { productId, quantity = 2d, unitPrice = agreedUnitPrice }
            }
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadBodyAsync(response)).GetProperty("id").GetGuid();
    }

    private static async Task<decimal> DebtAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/Dashboard/kpi");
        var body = await ReadBodyAsync(response);
        return body.GetProperty("debtPending").GetDecimal();
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new Xunit.Sdk.XunitException($"{(int)response.StatusCode} {text}");

        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static object Bill(
        Guid providerId,
        string invoiceNumber,
        decimal total,
        Guid? purchaseOrderId = null,
        Guid? productId = null,
        decimal? unitPrice = null)
    {
        var price = unitPrice ?? total;
        object[] items = productId is Guid pid
            ? new object[]
            {
                new
                {
                    productId = pid,
                    description = "Cemento",
                    quantity = 2m,
                    unitPrice = price,
                    totalLineAmount = price * 2m
                }
            }
            : new object[]
            {
                new
                {
                    productId = Guid.NewGuid(),
                    description = "Servicio",
                    quantity = 1m,
                    unitPrice = total,
                    totalLineAmount = total
                }
            };

        return new
        {
            invoiceNumber,
            invoiceType = "A",
            invoiceDate = "2026-03-01",
            dueDate = "2026-03-31",
            providerId,
            providerName = "Proveedor Norte",
            relatedPurchaseOrderId = purchaseOrderId,
            netAmount = total,
            vatAmount = 0m,
            otherTaxes = 0m,
            totalAmount = total,
            items
        };
    }
}

[CollectionDefinition("erp")]
public sealed class ErpCollection : ICollectionFixture<ErpFactory>
{
}

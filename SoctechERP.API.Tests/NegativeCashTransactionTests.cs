using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SoctechERP.API.Data;
using SoctechERP.API.Models;
using SoctechERP.API.Models.Enums;

namespace SoctechERP.API.Tests;

/// <summary>
/// Spec for the cash-transaction handler. These tests exercise POST /api/Treasury/transactions
/// through the running API. They fail while a non-positive amount, a type other than INCOME or
/// EXPENSE, an overdraft, or an unauthenticated or non-treasury caller can change a wallet
/// balance or an invoice status.
///
/// Authorized callers are the existing SuperAdmin role, and any other user with an enabled
/// permission for the system module whose code is TREASURY. The token is the one issued by
/// POST /api/Auth/login. A caller who is neither is rejected.
/// </summary>
[Collection("TreasuryPipeline")]
public sealed class NegativeCashTransactionTests
{
    public const decimal OpeningBalance = 1000m;
    public const string PlaceholderPassword = "placeholder-not-a-secret";

    private readonly TreasuryApiFactory _factory;
    private readonly HttpClient _client;

    public NegativeCashTransactionTests(TreasuryApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public static IEnumerable<object[]> MovementsThatMustNotChangeTheBooks()
    {
        // Non-positive income debits the wallet and skips the funds check.
        yield return new object[] { "INCOME", "-150.25" };
        yield return new object[] { "INCOME", "0" };
        yield return new object[] { "INCOME", "-0.01" };
        // Non-positive expense passes the balance comparison and then credits the wallet.
        yield return new object[] { "EXPENSE", "-80" };
        yield return new object[] { "EXPENSE", "0" };
        yield return new object[] { "EXPENSE", "-0.01" };
        // Anything other than the two known types takes the decrease branch and skips the funds check.
        yield return new object[] { "expense", "50" };
        yield return new object[] { "income", "50" };
        yield return new object[] { "INCOME ", "50" };
        yield return new object[] { "EXPENSE ", "50" };
        yield return new object[] { "TRANSFER", "5000" };
        yield return new object[] { "TRANSFER", "-25" };
        yield return new object[] { "WITHDRAWAL", "1000.01" };
        // Positive expense larger than the balance is a decrease and must be refused.
        yield return new object[] { "EXPENSE", "1000.01" };
    }

    [Theory]
    [MemberData(nameof(MovementsThatMustNotChangeTheBooks))]
    public async Task AuthorizedTreasury_RejectsMovementThatWouldCorruptTheBooks(string type, string amountLiteral)
    {
        var world = await Seed();
        var token = await Login(world.SuperAdminUsername);

        var response = await PostMovement(world, type, amountLiteral, token, linkSupplier: true, linkSales: true);

        await AssertRejectedWithoutTouchingBooks(response, HttpStatusCode.BadRequest, world);
    }

    [Theory]
    [InlineData("INCOME", "-150.25")]
    [InlineData("EXPENSE", "-80")]
    [InlineData("TRANSFER", "5000")]
    [InlineData("EXPENSE", "0")]
    public async Task AnonymousCaller_CannotMoveCashOrMarkInvoices(string type, string amountLiteral)
    {
        var world = await Seed();

        var response = await PostMovement(world, type, amountLiteral, bearer: null, linkSupplier: true, linkSales: true);

        await AssertRejectedWithoutTouchingBooks(response, null, world);
    }

    [Fact]
    public async Task AuthenticatedUserWithoutTreasuryAccess_CannotMoveCashOrMarkInvoices()
    {
        var world = await Seed();
        var token = await Login(world.OutsiderUsername);

        var response = await PostMovement(world, "INCOME", "10", token, linkSupplier: true, linkSales: true);

        await AssertRejectedWithoutTouchingBooks(response, null, world);
    }

    [Fact]
    public async Task OmittedAmount_IsRejectedAndDoesNotMarkInvoices()
    {
        var world = await Seed();
        var token = await Login(world.SuperAdminUsername);
        var json =
            $$"""{"walletId":"{{world.WalletId}}","type":"EXPENSE","description":"missing amount","relatedSupplierInvoiceId":"{{world.SupplierInvoiceId}}","relatedSalesInvoiceId":"{{world.SalesInvoiceId}}"}""";

        var response = await PostRaw(json, token);

        await AssertRejectedWithoutTouchingBooks(response, HttpStatusCode.BadRequest, world);
    }

    [Fact]
    public async Task SuperAdmin_ValidIncome_IncreasesBalanceAndMarksOnlyTheSalesInvoice()
    {
        var world = await Seed();
        var token = await Login(world.SuperAdminUsername);

        var response = await PostMovement(world, "INCOME", "40.50", token, linkSupplier: false, linkSales: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var books = await ReadBooks(world);
        Assert.Equal(OpeningBalance + 40.50m, books.Balance);
        Assert.Equal(InvoiceStatus.Draft, books.SupplierStatus);
        Assert.Equal("Paid", books.SalesStatus);
        Assert.Equal(1, books.Transactions);
        Assert.Equal(40.50m, books.StoredAmount);
        Assert.Equal("INCOME", books.StoredType);
    }

    [Fact]
    public async Task SuperAdmin_ValidExpense_DecreasesBalanceAndMarksOnlyTheSupplierInvoice()
    {
        var world = await Seed();
        var token = await Login(world.SuperAdminUsername);

        var response = await PostMovement(world, "EXPENSE", "100", token, linkSupplier: true, linkSales: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var books = await ReadBooks(world);
        Assert.Equal(OpeningBalance - 100m, books.Balance);
        Assert.Equal(InvoiceStatus.Posted, books.SupplierStatus);
        Assert.Equal("Issued", books.SalesStatus);
        Assert.Equal(1, books.Transactions);
        Assert.Equal(100m, books.StoredAmount);
        Assert.Equal("EXPENSE", books.StoredType);
    }

    [Fact]
    public async Task SuperAdmin_ExpenseForTheExactBalance_IsAcceptedAndAFurtherExpenseIsRejected()
    {
        var world = await Seed();
        var token = await Login(world.SuperAdminUsername);

        var first = await PostMovement(world, "EXPENSE", "1000", token, linkSupplier: false, linkSales: false);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await PostMovement(world, "EXPENSE", "0.01", token, linkSupplier: true, linkSales: true);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        var books = await ReadBooks(world);
        Assert.Equal(0m, books.Balance);
        Assert.Equal(InvoiceStatus.Draft, books.SupplierStatus);
        Assert.Equal("Issued", books.SalesStatus);
        Assert.Equal(1, books.Transactions);
    }

    [Fact]
    public async Task TreasuryModuleUser_ValidIncome_IsAccepted()
    {
        var world = await Seed();
        var token = await Login(world.TreasurerUsername);

        var response = await PostMovement(world, "INCOME", "15", token, linkSupplier: false, linkSales: false);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var books = await ReadBooks(world);
        Assert.Equal(OpeningBalance + 15m, books.Balance);
        Assert.Equal(InvoiceStatus.Draft, books.SupplierStatus);
        Assert.Equal("Issued", books.SalesStatus);
        Assert.Equal(1, books.Transactions);
    }

    private async Task<HttpResponseMessage> PostMovement(
        BooksWorld world,
        string type,
        string amountLiteral,
        string? bearer,
        bool linkSupplier,
        bool linkSales)
    {
        var links = new StringBuilder();
        if (linkSupplier)
            links.Append($",\"relatedSupplierInvoiceId\":\"{world.SupplierInvoiceId}\"");
        if (linkSales)
            links.Append($",\"relatedSalesInvoiceId\":\"{world.SalesInvoiceId}\"");
        var json =
            $$"""{"walletId":"{{world.WalletId}}","type":"{{type}}","amount":{{amountLiteral}},"description":"cash movement"{{links}}}""";
        return await PostRaw(json, bearer);
    }

    private async Task AssertRejectedWithoutTouchingBooks(
        HttpResponseMessage response,
        HttpStatusCode? requiredStatus,
        BooksWorld world)
    {
        var books = await ReadBooks(world);
        var statusOk = requiredStatus is null
            ? response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            : response.StatusCode == requiredStatus;
        Assert.True(
            statusOk
            && books.Balance == OpeningBalance
            && books.SupplierStatus == InvoiceStatus.Draft
            && books.SalesStatus == "Issued"
            && books.Transactions == 0,
            $"status={(int)response.StatusCode} {response.StatusCode}; balance={books.Balance}; supplier={books.SupplierStatus}; sales={books.SalesStatus}; transactions={books.Transactions}.");
    }

    private async Task<HttpResponseMessage> PostRaw(string json, string? bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/Treasury/transactions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await _client.SendAsync(request);
    }

    private async Task<string> Login(string username)
    {
        var payload = JsonSerializer.Serialize(new { username, password = PlaceholderPassword });
        var response = await _client.PostAsync(
            "/api/Auth/login",
            new StringContent(payload, Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Login for {username} returned {(int)response.StatusCode}: {body}");

        using var document = JsonDocument.Parse(body);
        var token = document.RootElement.EnumerateObject()
            .First(property => property.Name.Equals("token", StringComparison.OrdinalIgnoreCase))
            .Value.GetString();
        Assert.False(string.IsNullOrEmpty(token));
        return token!;
    }

    private async Task<BooksSnapshot> ReadBooks(BooksWorld world)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var wallet = await db.Wallets.AsNoTracking().SingleAsync(item => item.Id == world.WalletId);
        var supplier = await db.SupplierInvoices.AsNoTracking().SingleAsync(item => item.Id == world.SupplierInvoiceId);
        var sales = await db.SalesInvoices.AsNoTracking().SingleAsync(item => item.Id == world.SalesInvoiceId);
        var transactions = await db.FinancialTransactions.AsNoTracking()
            .Where(item => item.WalletId == world.WalletId)
            .ToListAsync();
        var stored = transactions.SingleOrDefault();
        return new BooksSnapshot(
            wallet.Balance,
            supplier.Status,
            sales.Status,
            transactions.Count,
            stored?.Amount,
            stored?.Type);
    }

    private async Task<BooksWorld> Seed()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync();

        db.FinancialTransactions.RemoveRange(await db.FinancialTransactions.ToListAsync());
        db.UserPermissions.RemoveRange(await db.UserPermissions.ToListAsync());
        db.Users.RemoveRange(await db.Users.ToListAsync());
        db.SupplierInvoices.RemoveRange(await db.SupplierInvoices.ToListAsync());
        db.SalesInvoices.RemoveRange(await db.SalesInvoices.ToListAsync());
        db.Wallets.RemoveRange(await db.Wallets.ToListAsync());
        db.SystemModules.RemoveRange(await db.SystemModules.Where(module => module.Code == "TREASURY").ToListAsync());
        await db.SaveChangesAsync();

        var walletId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var salesId = Guid.NewGuid();
        var moduleId = Guid.NewGuid();
        var superAdminId = Guid.NewGuid();
        var treasurerId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();

        db.Wallets.Add(new Wallet
        {
            Id = walletId,
            Name = "Caja chica",
            Type = "CASH",
            Currency = "ARS",
            Balance = OpeningBalance,
            IsActive = true
        });
        db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = supplierId,
            InvoiceNumber = "0001-00004582",
            InvoiceType = "A",
            InvoiceDate = new DateTime(2026, 1, 6),
            DueDate = new DateTime(2026, 2, 6),
            ProviderId = Guid.NewGuid(),
            ProviderName = "Proveedor",
            NetAmount = 100m,
            VatAmount = 21m,
            OtherTaxes = 0m,
            TotalAmount = 121m,
            Status = InvoiceStatus.Draft,
            CreatedAt = new DateTime(2026, 1, 6),
            CreatedByUserId = superAdminId
        });
        db.SalesInvoices.Add(new SalesInvoice
        {
            Id = salesId,
            InvoiceType = "A",
            SalePoint = "0001",
            InvoiceNumber = "00000010",
            InvoiceDate = new DateTime(2026, 1, 6),
            ClientName = "Cliente",
            ClientCuit = "20-12345678-9",
            ProjectId = Guid.NewGuid(),
            ProjectName = "Obra",
            Concept = "Certificado",
            NetAmount = 100m,
            VatPercentage = 21m,
            VatAmount = 21m,
            GrossTotal = 121m,
            RetainagePercentage = 0m,
            RetainageAmount = 0m,
            CollectibleAmount = 121m,
            Status = "Issued"
        });

        var module = new SystemModule
        {
            Id = moduleId,
            Name = "Tesorería (Caja)",
            Code = "TREASURY"
        };
        db.SystemModules.Add(module);
        db.Users.Add(new User
        {
            Id = superAdminId,
            Username = $"superadmin-{superAdminId:N}",
            Password = PlaceholderPassword,
            Role = "SuperAdmin"
        });
        db.Users.Add(new User
        {
            Id = treasurerId,
            Username = $"treasurer-{treasurerId:N}",
            Password = PlaceholderPassword,
            Role = "Admin"
        });
        db.Users.Add(new User
        {
            Id = outsiderId,
            Username = $"outsider-{outsiderId:N}",
            Password = PlaceholderPassword,
            Role = "Staff"
        });
        db.UserPermissions.Add(new UserPermission
        {
            Id = Guid.NewGuid(),
            UserId = treasurerId,
            ModuleId = moduleId,
            IsEnabled = true
        });
        await db.SaveChangesAsync();

        return new BooksWorld(
            walletId,
            supplierId,
            salesId,
            $"superadmin-{superAdminId:N}",
            $"treasurer-{treasurerId:N}",
            $"outsider-{outsiderId:N}");
    }

    public sealed record BooksWorld(
        Guid WalletId,
        Guid SupplierInvoiceId,
        Guid SalesInvoiceId,
        string SuperAdminUsername,
        string TreasurerUsername,
        string OutsiderUsername);

    public sealed record BooksSnapshot(
        decimal Balance,
        InvoiceStatus SupplierStatus,
        string SalesStatus,
        int Transactions,
        decimal? StoredAmount,
        string? StoredType);
}

[CollectionDefinition("TreasuryPipeline", DisableParallelization = true)]
public sealed class TreasuryPipelineCollection : ICollectionFixture<TreasuryApiFactory>
{
}

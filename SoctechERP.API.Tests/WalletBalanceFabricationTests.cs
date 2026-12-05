using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SoctechERP.API.Tests;

[CollectionDefinition(Name)]
public sealed class TreasuryCollection : ICollectionFixture<TreasuryApiFactory>
{
    public const string Name = "treasury-api";
}

/// <summary>
/// Spec for wallet cash integrity. These tests fail while a client can store an opening
/// balance or move cash with an amount that was not a positive, validated movement.
/// </summary>
[Collection(TreasuryCollection.Name)]
public sealed class WalletBalanceFabricationTests
{
    private const decimal FabricatedBalance = 1000000.55m;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TreasuryApiFactory _factory;
    private readonly HttpClient _anonymous;

    public WalletBalanceFabricationTests(TreasuryApiFactory factory)
    {
        _factory = factory;
        _anonymous = factory.CreateClient();
    }

    [Fact]
    public async Task AnonymousWalletCreate_IgnoresClientBalance_OnTreasuryAndDashboard()
    {
        var before = await _factory.TotalCashAsync();
        var name = UniqueName("visible");

        var created = await CreateWalletAsync(_anonymous, name, FabricatedBalance, isActive: true);

        Assert.Equal(0m, created.Balance);
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));
        Assert.Equal(before, await _factory.TotalCashAsync());

        var listed = await FindWalletAsync(_anonymous, created.Id);
        Assert.NotNull(listed);
        Assert.Equal(0m, listed!.Balance);

        var kpi = await GetKpiAsync(_anonymous);
        Assert.Equal(before, kpi.TotalCash);

        var replay = JsonSerializer.SerializeToElement(created, JsonOptions);
        var tampered = new
        {
            id = created.Id,
            name = UniqueName("replay"),
            type = replay.GetProperty("type").GetString(),
            currency = replay.GetProperty("currency").GetString(),
            balance = 5000000.00m,
            isActive = true
        };
        var replayed = await CreateWalletAsync(_anonymous, tampered.name, tampered.balance, tampered.isActive);
        Assert.Equal(0m, replayed.Balance);
        Assert.Equal(0m, await _factory.WalletBalanceAsync(replayed.Id));
        Assert.Equal(before, await _factory.TotalCashAsync());
    }

    [Fact]
    public async Task Expense_UpToClientSuppliedBalance_IsRejected_AndPersistsNothing()
    {
        var created = await CreateWalletAsync(_anonymous, UniqueName("spend"), FabricatedBalance, isActive: true);

        var expense = await PostAsync(_anonymous, "/api/Treasury/transactions", new
        {
            walletId = created.Id,
            type = "EXPENSE",
            amount = FabricatedBalance,
            description = "spend fabricated opening balance",
            balance = FabricatedBalance
        });

        var expenseBody = await expense.Content.ReadAsStringAsync();
        Assert.True(
            expense.StatusCode == HttpStatusCode.BadRequest,
            $"Spending the client-supplied balance returned {(int)expense.StatusCode}: {expenseBody}");
        Assert.Equal(0, await _factory.TransactionCountAsync(created.Id));
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));

        var listed = await FindWalletAsync(_anonymous, created.Id);
        Assert.NotNull(listed);
        Assert.Equal(0m, listed!.Balance);
    }

    [Fact]
    public async Task InactiveWallet_ClientBalance_IsNotCash()
    {
        var before = await _factory.TotalCashAsync();
        var created = await CreateWalletAsync(_anonymous, UniqueName("hidden"), 5000m, isActive: false);

        Assert.Equal(0m, created.Balance);
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));
        Assert.Equal(before, await _factory.TotalCashAsync());
        Assert.Equal(before, (await GetKpiAsync(_anonymous)).TotalCash);
        var listed = await FindWalletAsync(_anonymous, created.Id);
        if (listed is not null)
            Assert.Equal(0m, listed.Balance);
    }

    [Fact]
    public async Task CashMovements_ChangeBalance_OnlyByPositiveValidatedAmounts()
    {
        var created = await CreateWalletAsync(_anonymous, UniqueName("movements"), balance: 0m, isActive: true);
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));

        await AssertRejectedMovement(created.Id, "INCOME", -25m);
        await AssertRejectedMovement(created.Id, "INCOME", 0m);
        await AssertRejectedMovement(created.Id, "EXPENSE", -10m);
        await AssertRejectedMovement(created.Id, "EXPENSE", 0m);
        await AssertRejectedMovement(created.Id, "ADJUST", 25m);

        var income = await PostAsync(_anonymous, "/api/Treasury/transactions", new
        {
            walletId = created.Id,
            type = "INCOME",
            amount = 80.25m,
            description = "real deposit"
        });
        Assert.Equal(HttpStatusCode.OK, income.StatusCode);
        Assert.Equal(80.25m, await _factory.WalletBalanceAsync(created.Id));
        Assert.Equal(1, await _factory.TransactionCountAsync(created.Id));

        var spent = await PostAsync(_anonymous, "/api/Treasury/transactions", new
        {
            walletId = created.Id,
            type = "EXPENSE",
            amount = 80.25m,
            description = "real withdrawal"
        });
        Assert.Equal(HttpStatusCode.OK, spent.StatusCode);
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));
        Assert.Equal(2, await _factory.TransactionCountAsync(created.Id));

        await AssertRejectedMovement(created.Id, "EXPENSE", 0.01m);
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));
        Assert.Equal(2, await _factory.TransactionCountAsync(created.Id));
    }

    [Fact]
    public async Task RegisteredUser_CannotPersistClientSuppliedOpeningBalance()
    {
        var username = UniqueName("user");
        const string password = "placeholder-not-a-secret";

        var register = await PostAsync(_anonymous, "/api/Auth/register", new
        {
            username,
            password,
            role = "User"
        });
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);

        var login = await PostAsync(_anonymous, "/api/Auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginJson = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));

        var authed = _factory.CreateClient();
        authed.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var before = await _factory.TotalCashAsync();
        var created = await CreateWalletAsync(authed, UniqueName("authed"), FabricatedBalance, isActive: true);

        Assert.Equal(0m, created.Balance);
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));
        Assert.Equal(before, await _factory.TotalCashAsync());

        var expense = await PostAsync(authed, "/api/Treasury/transactions", new
        {
            walletId = created.Id,
            type = "EXPENSE",
            amount = FabricatedBalance,
            description = "authed spend"
        });
        Assert.Equal(HttpStatusCode.BadRequest, expense.StatusCode);
        Assert.Equal(0, await _factory.TransactionCountAsync(created.Id));
        Assert.Equal(0m, await _factory.WalletBalanceAsync(created.Id));
    }

    private async Task AssertRejectedMovement(Guid walletId, string type, decimal amount)
    {
        var balanceBefore = await _factory.WalletBalanceAsync(walletId);
        var countBefore = await _factory.TransactionCountAsync(walletId);

        var response = await PostAsync(_anonymous, "/api/Treasury/transactions", new
        {
            walletId,
            type,
            amount,
            description = "rejected movement"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(balanceBefore, await _factory.WalletBalanceAsync(walletId));
        Assert.Equal(countBefore, await _factory.TransactionCountAsync(walletId));
    }

    private async Task<WalletBody> CreateWalletAsync(HttpClient client, string name, decimal balance, bool isActive)
    {
        var response = await PostAsync(client, "/api/Treasury/wallets", new
        {
            name,
            type = "CASH",
            currency = "ARS",
            balance,
            isActive
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<WalletBody>(JsonOptions);
        Assert.NotNull(created);
        Assert.Equal(name, created!.Name);
        return created;
    }

    private async Task<WalletBody?> FindWalletAsync(HttpClient client, Guid walletId)
    {
        var response = await client.GetAsync("/api/Treasury/wallets");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var wallets = await response.Content.ReadFromJsonAsync<List<WalletBody>>(JsonOptions);
        Assert.NotNull(wallets);
        return wallets!.SingleOrDefault(wallet => wallet.Id == walletId);
    }

    private async Task<KpiBody> GetKpiAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/Dashboard/kpi");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var kpi = await response.Content.ReadFromJsonAsync<KpiBody>(JsonOptions);
        Assert.NotNull(kpi);
        return kpi!;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body)
    {
        var response = await client.PostAsJsonAsync(url, body, JsonOptions);
        return response;
    }

    private static string UniqueName(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    private sealed record WalletBody(Guid Id, string Name, string Type, string Currency, decimal Balance, bool IsActive);

    private sealed record KpiBody(decimal TotalCash, decimal SalesMonth, decimal DebtPending, int ActiveProjects);
}

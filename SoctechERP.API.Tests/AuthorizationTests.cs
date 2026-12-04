using System.Net;
using System.Text.Json;
using Xunit;

namespace SoctechERP.API.Tests;

[Collection("Api")]
public sealed class AuthorizationTests
{
    private readonly ApiHost _api;

    public AuthorizationTests(ApiHost api) => _api = api;

    [Fact]
    public async Task Login_without_a_token_succeeds_for_a_real_user_and_ignores_a_role_in_the_body()
    {
        await _api.ResetAsync();
        var body = JsonSerializer.Serialize(new
        {
            username = Markers.PlainUser,
            password = Markers.Password,
            role = "SuperAdmin"
        });
        var response = await _api.SendAsync("POST", "/api/Auth/login", body, null);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("User", ApiHost.FindString(doc.RootElement, "role"));
        Assert.False(string.IsNullOrEmpty(ApiHost.FindString(doc.RootElement, "token")));
    }

    [Fact]
    public async Task Anonymous_get_employees_does_not_return_address_or_salary()
    {
        await AssertDenied("GET", "/api/Employees", null, bearer: null, HttpStatusCode.Unauthorized, origin: "https://example.invalid");
    }

    [Fact]
    public async Task Anonymous_get_wallets_does_not_return_balances()
    {
        await AssertDenied("GET", "/api/Treasury/wallets", null, bearer: null, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Anonymous_delete_all_employees_leaves_the_roster_in_place()
    {
        await AssertDenied("DELETE", "/api/Employees/delete-all", null, bearer: null, HttpStatusCode.Unauthorized);
        Assert.Equal(Markers.Address, await ScalarAddress());
    }

    [Fact]
    public async Task Anonymous_expense_does_not_change_the_wallet_balance()
    {
        var json = JsonSerializer.Serialize(new
        {
            walletId = Markers.WalletId,
            type = "EXPENSE",
            amount = 15,
            description = "unauthorized"
        });
        await AssertDenied("POST", "/api/Treasury/transactions", json, bearer: null, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Anonymous_register_with_superadmin_role_creates_no_account_and_login_fails()
    {
        await _api.ResetAsync();
        var before = await _api.SnapshotAsync();
        var register = JsonSerializer.Serialize(new
        {
            username = "authz-attack-super",
            password = Markers.Password,
            role = "SuperAdmin"
        });
        var response = await _api.SendAsync("POST", "/api/Auth/register", register, null);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized,
            $"register returned {(int)response.StatusCode}: {ApiHost.Sanitize(text)}");
        Assert.Equal(before, await _api.SnapshotAsync());
        Assert.Null(await _api.RoleOfAsync("authz-attack-super"));

        var login = await _api.SendAsync("POST", "/api/Auth/login", JsonSerializer.Serialize(new
        {
            username = "authz-attack-super",
            password = Markers.Password
        }), null);
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    [Fact]
    public async Task Anonymous_register_without_a_role_does_not_store_the_default_admin()
    {
        await _api.ResetAsync();
        var before = await _api.SnapshotAsync();
        var register = JsonSerializer.Serialize(new
        {
            username = "authz-attack-default",
            password = Markers.Password
        });
        var response = await _api.SendAsync("POST", "/api/Auth/register", register, null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(before, await _api.SnapshotAsync());
        Assert.Null(await _api.RoleOfAsync("authz-attack-default"));
    }

    [Fact]
    public async Task Plain_user_cannot_register_a_superadmin_and_the_submitted_role_is_not_stored()
    {
        var token = await _api.TokenAsync(Markers.PlainUser);
        await _api.ResetAsync();
        var before = await _api.SnapshotAsync();
        var register = JsonSerializer.Serialize(new
        {
            username = "authz-attack-escalation",
            password = Markers.Password,
            role = "SuperAdmin"
        });
        var response = await _api.SendAsync("POST", "/api/Auth/register", register, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
            $"register returned {(int)response.StatusCode}: {ApiHost.Sanitize(text)}");
        Assert.Equal(before, await _api.SnapshotAsync());
        Assert.Null(await _api.RoleOfAsync("authz-attack-escalation"));
    }

    [Fact]
    public async Task Superadmin_register_stores_the_role_that_superadmin_submitted()
    {
        var token = await _api.TokenAsync(Markers.SuperAdmin);
        await _api.ResetAsync();
        var register = JsonSerializer.Serialize(new
        {
            username = "authz-attack-by-super",
            password = Markers.Password,
            role = "User"
        });
        var response = await _api.SendAsync("POST", "/api/Auth/register", register, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created,
            $"superadmin register returned {(int)response.StatusCode}: {ApiHost.Sanitize(text)}");
        Assert.Equal("User", await _api.RoleOfAsync("authz-attack-by-super"));
    }

    [Fact]
    public async Task Anonymous_permission_update_does_not_replace_the_module_list()
    {
        await AssertDenied("POST", $"/api/Auth/permissions/{Markers.HrUserId}", "[]", bearer: null, HttpStatusCode.Unauthorized);
        var login = await _api.SendAsync("POST", "/api/Auth/login", JsonSerializer.Serialize(new
        {
            username = Markers.HrUser,
            password = Markers.Password
        }), null);
        var text = await login.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var doc = JsonDocument.Parse(text);
        var codes = PermissionCodes(doc.RootElement);
        Assert.Contains(Markers.ModHr, codes);
    }

    [Fact]
    public async Task Plain_user_cannot_replace_another_users_modules_or_their_own()
    {
        var token = await _api.TokenAsync(Markers.PlainUser);
        await AssertDenied("POST", $"/api/Auth/permissions/{Markers.HrUserId}", "[]", token, HttpStatusCode.Forbidden);

        var treasury = _api.Modules[Markers.ModTreasury];
        await AssertDenied(
            "POST",
            $"/api/Auth/permissions/{Markers.PlainUserId}",
            JsonSerializer.Serialize(new[] { treasury }),
            token,
            HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Superadmin_permission_update_changes_only_the_user_in_the_route()
    {
        var token = await _api.TokenAsync(Markers.SuperAdmin);
        await _api.ResetAsync();
        var treasury = _api.Modules[Markers.ModTreasury];
        var response = await _api.SendAsync(
            "POST",
            $"/api/Auth/permissions/{Markers.HrUserId}",
            JsonSerializer.Serialize(new[] { treasury }),
            token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"permission update returned {(int)response.StatusCode}: {ApiHost.Sanitize(text)}");

        var hrLogin = await Login(Markers.HrUser);
        Assert.Equal(new[] { Markers.ModTreasury }, PermissionCodes(hrLogin).OrderBy(c => c).ToArray());

        var projectsLogin = await Login(Markers.ProjectsUser);
        Assert.Contains(Markers.ModProjects, PermissionCodes(projectsLogin));
        Assert.DoesNotContain(Markers.ModTreasury, PermissionCodes(projectsLogin));
    }

    [Fact]
    public async Task Role_admin_is_not_treated_as_superadmin()
    {
        var token = await _api.TokenAsync(Markers.RoleAdminUser);
        await AssertDenied("GET", "/api/Auth/users", null, token, HttpStatusCode.Forbidden);
        await AssertDenied("GET", "/api/Employees", null, token, HttpStatusCode.Forbidden);
        await AssertDenied("POST", "/api/Auth/register", JsonSerializer.Serialize(new
        {
            username = "authz-attack-from-admin",
            password = Markers.Password,
            role = "SuperAdmin"
        }), token, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Hr_user_can_read_employees_but_not_wallets_or_user_admin()
    {
        var token = await _api.TokenAsync(Markers.HrUser);
        await _api.ResetAsync();
        var employees = await _api.SendAsync("GET", "/api/Employees", null, token);
        var employeeBody = await employees.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, employees.StatusCode);
        Assert.Contains(Markers.Address, employeeBody);

        await AssertDenied("GET", "/api/Treasury/wallets", null, token, HttpStatusCode.Forbidden);
        await AssertDenied("GET", "/api/Auth/users", null, token, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Treasury_user_can_read_wallets_and_post_an_expense_but_cannot_delete_employees()
    {
        var token = await _api.TokenAsync(Markers.TreasuryUser);
        await _api.ResetAsync();
        var wallets = await _api.SendAsync("GET", "/api/Treasury/wallets", null, token);
        var walletBody = await wallets.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, wallets.StatusCode);
        Assert.Contains("424242", walletBody);

        var expense = await _api.SendAsync("POST", "/api/Treasury/transactions", JsonSerializer.Serialize(new
        {
            walletId = Markers.WalletId,
            type = "EXPENSE",
            amount = 15,
            description = "authorized"
        }), token);
        Assert.Equal(HttpStatusCode.OK, expense.StatusCode);
        var balance = await _api.ScalarBalance();
        Assert.Equal("424227.42", NormalizeDecimal(balance));

        await _api.ResetAsync();
        await AssertDenied("DELETE", "/api/Employees/delete-all", null, token, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Stock_in_cannot_consume_stock_and_stock_out_cannot_receive_stock()
    {
        var stockIn = await _api.TokenAsync(Markers.StockInUser);
        var stockOut = await _api.TokenAsync(Markers.StockOutUser);

        await AssertDenied("POST", "/api/StockMovements", StockBody("ProjectConsumption", source: true), stockIn, HttpStatusCode.Forbidden);
        await AssertDenied("POST", "/api/StockMovements", StockBody("PurchaseReception", source: false), stockOut, HttpStatusCode.Forbidden);

        await _api.ResetAsync();
        var received = await _api.SendAsync("POST", "/api/StockMovements", StockBody("PurchaseReception", source: false), stockIn);
        var receivedText = await received.Content.ReadAsStringAsync();
        Assert.True(received.StatusCode == HttpStatusCode.OK, ApiHost.Sanitize(receivedText));
        Assert.Equal("53", NormalizeDecimal(await QuantityAsync()));

        await _api.ResetAsync();
        var consumed = await _api.SendAsync("POST", "/api/StockMovements", StockBody("ProjectConsumption", source: true), stockOut);
        var consumedText = await consumed.Content.ReadAsStringAsync();
        Assert.True(consumed.StatusCode == HttpStatusCode.OK, ApiHost.Sanitize(consumedText));
        Assert.Equal("46", NormalizeDecimal(await QuantityAsync()));
    }

    [Fact]
    public async Task Dashboard_user_sees_kpis_and_no_other_module()
    {
        var token = await _api.TokenAsync(Markers.DashboardUser);
        await _api.ResetAsync();
        var kpi = await _api.SendAsync("GET", "/api/Dashboard/kpi", null, token);
        var body = await kpi.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, kpi.StatusCode);
        Assert.Contains("424242", body);

        await AssertDenied("GET", "/api/Employees", null, token, HttpStatusCode.Forbidden);
        await AssertDenied("GET", "/api/Projects", null, token, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Authenticated_chat_with_an_empty_question_is_rejected_by_the_action_not_by_authorization()
    {
        var token = await _api.TokenAsync(Markers.PlainUser);
        await _api.ResetAsync();
        var before = await _api.SnapshotAsync();
        var response = await _api.SendAsync("POST", "/api/Ai/chat", JsonSerializer.Serialize(new { question = "" }), token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await _api.SnapshotAsync());
        Assert.Contains("pregunta", text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(ApiRoute.AnonymousCases), MemberType = typeof(ApiRoute))]
    public Task Anonymous_call_is_unauthorized_and_changes_nothing(string name, string method, string path, string json)
        => AssertDenied(method, path, json, bearer: null, HttpStatusCode.Unauthorized, name: name);

    [Theory]
    [MemberData(nameof(ApiRoute.WrongModuleCases), MemberType = typeof(ApiRoute))]
    public async Task Dashboard_user_cannot_call_another_modules_route(string name, string method, string path, string json)
    {
        var token = await _api.TokenAsync(Markers.DashboardUser);
        await AssertDenied(method, path, json, token, HttpStatusCode.Forbidden, name: name);
    }

    private async Task AssertDenied(string method, string path, string? json, string? bearer, HttpStatusCode expected, string? origin = null, string? name = null)
    {
        await _api.ResetAsync();
        var before = await _api.SnapshotAsync();
        var response = await _api.SendAsync(method, path, string.IsNullOrEmpty(json) ? null : json, bearer, origin);
        var text = await response.Content.ReadAsStringAsync();
        var after = await _api.SnapshotAsync();
        var allowOrigin = response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values)
            ? string.Join(",", values)
            : "";
        Assert.True(response.StatusCode == expected,
            $"{name} {method} {path} expected {(int)expected} but {(int)response.StatusCode}. Origin header={allowOrigin}. Body={ApiHost.Sanitize(text)}");
        Assert.True(before == after, $"{method} {path} changed stored data.\nBefore: {before}\nAfter: {after}");
        Assert.DoesNotContain(Markers.Address, text);
        Assert.DoesNotContain("424242", text);
    }

    private async Task<JsonElement> Login(string username)
    {
        var response = await _api.SendAsync("POST", "/api/Auth/login", JsonSerializer.Serialize(new
        {
            username,
            password = Markers.Password
        }), null);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static string[] PermissionCodes(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals("permissions", StringComparison.OrdinalIgnoreCase))
                continue;
            return property.Value.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
        }
        return [];
    }

    private static string StockBody(string movementType, bool source)
    {
        return JsonSerializer.Serialize(new
        {
            productId = Markers.ProductId,
            branchId = Markers.BranchId,
            sourceWarehouseId = source ? Markers.WarehouseId : (Guid?)null,
            targetWarehouseId = source ? (Guid?)null : Markers.WarehouseId,
            movementType,
            quantity = source ? 4 : 3,
            unitCost = 10,
            date = "2026-06-01T12:00:00Z",
            description = movementType,
            reference = "T"
        });
    }

    private async Task<string> ScalarAddress()
    {
        await using var conn = new Npgsql.NpgsqlConnection(ApiHost.AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            $"SELECT \"Address\" FROM \"Employees\" WHERE \"Id\" = '{Markers.EmployeeId}'", conn);
        return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
    }

    private Task<string> QuantityAsync() => Scalar($"SELECT \"Quantity\"::text FROM \"ProductStocks\" WHERE \"ProductId\" = '{Markers.ProductId}'");

    private static string NormalizeDecimal(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        return decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)
            .ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<string> Scalar(string sql)
    {
        await using var conn = new Npgsql.NpgsqlConnection(ApiHost.AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
    }
}

internal static class ApiHostScalars
{
    public static async Task<string> ScalarBalance(this ApiHost api)
    {
        await using var conn = new Npgsql.NpgsqlConnection(ApiHost.AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            $"SELECT \"Balance\"::text FROM \"Wallets\" WHERE \"Id\" = '{Markers.WalletId}'", conn);
        return (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
    }
}

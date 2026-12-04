using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Xunit;

namespace SoctechERP.API.Tests;

[CollectionDefinition("Api")]
public sealed class ApiCollection : ICollectionFixture<ApiHost>
{
}

/// <summary>
/// Boots the real API project (Kestrel, JWT middleware, controllers, PostgreSQL) and
/// resets marker rows before each assertion.
/// </summary>
public sealed class ApiHost : IAsyncLifetime
{
    public const string DatabaseName = "soctech_erp_authz_tests";

    // Obvious placeholder for a database this fixture creates. Not a product secret.
    private const string TestPassword = "placeholder";
    private const string AdminConnectionString =
        "Host=127.0.0.1;Port=5432;Database=postgres;Username=soctech_test;Password=" + TestPassword;
    public static readonly string AppConnectionString =
        "Host=127.0.0.1;Port=5432;Database=" + DatabaseName + ";Username=soctech_test;Password=" + TestPassword;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<string, string> _tokens = new(StringComparer.Ordinal);
    private readonly StringBuilder _log = new();
    private Process? _process;

    public string BaseUrl { get; private set; } = "";
    public Dictionary<string, Guid> Modules { get; } = new(StringComparer.Ordinal);

    public async Task InitializeAsync()
    {
        await RecreateDatabaseAsync();

        var port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        var apiDir = FindApiDirectory();
        var psi = new ProcessStartInfo("dotnet", $"run --project \"{apiDir}\" --no-launch-profile")
        {
            WorkingDirectory = apiDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment["ASPNETCORE_URLS"] = BaseUrl;
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["ConnectionStrings__DefaultConnection"] = AppConnectionString;
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start the API.");
        _process.OutputDataReceived += (_, e) => AppendLog(e.Data);
        _process.ErrorDataReceived += (_, e) => AppendLog(e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        var ready = await WaitUntilReady();
        if (!ready)
        {
            throw new InvalidOperationException(
                "API did not accept HTTP requests.\n" + Tail());
        }

        await EnsureModulesAsync();
        await EnsureUsersAsync();
        await ResetAsync();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_process is { HasExited: false })
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        _process?.Dispose();
    }

    public async Task ResetAsync()
    {
        var e = Markers.EmployeeId;
        var w = Markers.WalletId;
        var project = Markers.ProjectId;
        var product = Markers.ProductId;
        var provider = Markers.ProviderId;
        var po = Markers.PurchaseOrderId;
        var poi = Markers.PurchaseOrderItemId;
        var log = Markers.WorkLogId;
        var cert = Markers.CertificateId;
        var contractor = Markers.ContractorId;
        var job = Markers.ContractorJobId;
        var company = Markers.CompanyId;
        var branch = Markers.BranchId;
        var warehouse = Markers.WarehouseId;
        var stock = Markers.ProductStockId;

        var sql = $@"
DELETE FROM ""StockMovements"";
DELETE FROM ""DispatchItems"";
DELETE FROM ""Dispatches"";
DELETE FROM ""GoodsReceiptItems"";
DELETE FROM ""GoodsReceipts"";
DELETE FROM ""StockWithdrawalItems"";
DELETE FROM ""StockWithdrawals"";
DELETE FROM ""InvoiceExceptions"";
DELETE FROM ""SupplierInvoiceItems"";
DELETE FROM ""SupplierInvoices"";
DELETE FROM ""SalesInvoices"";
DELETE FROM ""FinancialTransactions"";
DELETE FROM ""WorkLogs"";
DELETE FROM ""ProjectCertificates"";
DELETE FROM ""ProjectPhases"";
DELETE FROM ""ContractorJobs"";
DELETE FROM ""Contractors"";
DELETE FROM ""PurchaseOrderItems"";
DELETE FROM ""PurchaseOrders"";
DELETE FROM ""ProductStocks"";
DELETE FROM ""Employees"";
DELETE FROM ""Wallets"" WHERE ""Id"" <> '{w}';
DELETE FROM ""Providers"" WHERE ""Id"" <> '{provider}';
DELETE FROM ""Products"" WHERE ""Id"" <> '{product}';
DELETE FROM ""Companies"";
DELETE FROM ""Warehouses"" WHERE ""Id"" <> '{warehouse}';
DELETE FROM ""Branches"" WHERE ""Id"" <> '{branch}';
DELETE FROM ""Projects"" WHERE ""Id"" <> '{project}';
DELETE FROM ""UserPermissions"" WHERE ""UserId"" IN (SELECT ""Id"" FROM ""Users"" WHERE ""Username"" LIKE 'authz-attack%');
DELETE FROM ""Users"" WHERE ""Username"" LIKE 'authz-attack%';
DELETE FROM ""UserPermissions"" WHERE ""UserId"" IN (
    '{Markers.HrUserId}', '{Markers.TreasuryUserId}', '{Markers.ProjectsUserId}',
    '{Markers.StockInUserId}', '{Markers.StockOutUserId}', '{Markers.PurchasingUserId}',
    '{Markers.SalesUserId}', '{Markers.DashboardUserId}', '{Markers.AdminModuleUserId}',
    '{Markers.PlainUserId}', '{Markers.RoleAdminUserId}', '{Markers.SuperAdminId}'
);

INSERT INTO ""Projects"" (""Id"", ""Name"", ""Address"", ""StartDate"", ""CreatedAt"", ""IsActive"", ""TotalContractAmount"")
VALUES ('{project}', 'Obra Reserva', 'Obra Address', TIMESTAMP '2020-01-01', TIMESTAMP '2020-01-01', true, 1000)
ON CONFLICT (""Id"") DO UPDATE SET ""Name"" = EXCLUDED.""Name"", ""IsActive"" = true;

INSERT INTO ""Employees"" (""Id"", ""FirstName"", ""LastName"", ""Cuil"", ""Dni"", ""Address"", ""Phone"", ""Email"", ""Category"", ""IsActive"", ""EntryDate"", ""Union"", ""Frequency"", ""NegotiatedSalary"", ""WageScaleId"", ""CurrentProjectId"")
VALUES ('{e}', 'Ada', 'Reserva', '20', '20', '{Markers.Address}', '555', 'ada@example.invalid', 'Oficial', true, TIMESTAMP '2020-01-01', 0, 1, {Markers.SalaryText}, NULL, NULL);

INSERT INTO ""Wallets"" (""Id"", ""Name"", ""Type"", ""Currency"", ""Balance"", ""IsActive"")
VALUES ('{w}', 'Caja Reserva', 'CASH', 'ARS', {Markers.BalanceText}, true)
ON CONFLICT (""Id"") DO UPDATE SET ""Balance"" = EXCLUDED.""Balance"", ""IsActive"" = true, ""Name"" = EXCLUDED.""Name"";

INSERT INTO ""Products"" (""Id"", ""Name"", ""Sku"", ""Description"", ""UnitPrice"", ""CostPrice"", ""Stock"", ""IsActive"", ""RequiresConsumptionControl"")
VALUES ('{product}', 'Material Reserva', '{Markers.ProductSku}', 'test', 10, 10, 50, true, true)
ON CONFLICT (""Id"") DO UPDATE SET ""Stock"" = 50, ""CostPrice"" = 10, ""IsActive"" = true;

INSERT INTO ""ProductStocks"" (""Id"", ""ProductId"", ""WarehouseId"", ""Quantity"")
VALUES ('{stock}', '{product}', '{warehouse}', 50);

INSERT INTO ""Providers"" (""Id"", ""Name"", ""Cuit"", ""ContactName"", ""PhoneNumber"", ""Email"", ""Address"", ""IsActive"")
VALUES ('{provider}', 'Proveedor Reserva', '30-00000000-1', 'Contacto', '1', 'prov@example.invalid', 'Addr', true)
ON CONFLICT (""Id"") DO NOTHING;

INSERT INTO ""PurchaseOrders"" (""Id"", ""Date"", ""OrderNumber"", ""ProjectId"", ""ProviderId"", ""Status"", ""TotalAmount"")
VALUES ('{po}', TIMESTAMP '2020-01-01', 'OC-TEST', '{project}', '{provider}', 'Pending', 10);

INSERT INTO ""PurchaseOrderItems"" (""Id"", ""ProductId"", ""PurchaseOrderId"", ""Quantity"", ""UnitPrice"")
VALUES ('{poi}', '{product}', '{po}', 2, 5);

INSERT INTO ""WorkLogs"" (""Id"", ""Date"", ""Description"", ""EmployeeId"", ""HourlyRateSnapshot"", ""HoursWorked"", ""ProjectId"", ""TotalCost"")
VALUES ('{log}', TIMESTAMP '2020-01-02', 'Jornada', '{e}', 10, 8, '{project}', 80);

INSERT INTO ""ProjectCertificates"" (""Id"", ""ProjectId"", ""Date"", ""Percentage"", ""Amount"", ""Note"")
VALUES ('{cert}', '{project}', TIMESTAMP '2020-01-03', 10, 100, 'Certificado reserva');

INSERT INTO ""Contractors"" (""Id"", ""Name"", ""CUIT"", ""Phone"", ""Trade"", ""IsActive"")
VALUES ('{contractor}', 'Contratista Reserva', '20-00000000-2', '1', 'Electricidad', true);

INSERT INTO ""ContractorJobs"" (""Id"", ""ContractorId"", ""ProjectId"", ""Description"", ""StartDate"", ""AgreedAmount"", ""IsPaid"")
VALUES ('{job}', '{contractor}', '{project}', 'Tablero', TIMESTAMP '2020-01-04', 500, false);

INSERT INTO ""Companies"" (""Id"", ""Name"", ""Cuit"", ""CreatedAt"", ""IsActive"")
VALUES ('{company}', 'Empresa Reserva', '30-11111111-1', TIMESTAMP '2020-01-01', true);
";

        await ExecuteAsync(sql);
        await GrantPermissionsAsync();
    }

    public async Task<string> SnapshotAsync()
    {
        var sql = $@"
SELECT concat_ws('|',
 (SELECT COUNT(*) FROM ""Employees""),
 (SELECT COALESCE(""Address"", '') FROM ""Employees"" WHERE ""Id"" = '{Markers.EmployeeId}'),
 (SELECT COALESCE(""NegotiatedSalary""::text, '') FROM ""Employees"" WHERE ""Id"" = '{Markers.EmployeeId}'),
 (SELECT COALESCE(""Balance""::text, '') FROM ""Wallets"" WHERE ""Id"" = '{Markers.WalletId}'),
 (SELECT COUNT(*) FROM ""FinancialTransactions""),
 (SELECT COUNT(*) FROM ""Wallets""),
 (SELECT COUNT(*) FROM ""Users""),
 (SELECT COALESCE(string_agg(""Username"" || '=' || ""Role"", ',' ORDER BY ""Username""), '') FROM ""Users"" WHERE ""Username"" LIKE 'authz-attack%'),
 (SELECT COUNT(*) FROM ""UserPermissions"" WHERE ""UserId"" = '{Markers.HrUserId}' AND ""IsEnabled"" = true),
 (SELECT COALESCE(string_agg(""ModuleId""::text, ',' ORDER BY ""ModuleId""), '') FROM ""UserPermissions"" WHERE ""UserId"" = '{Markers.HrUserId}' AND ""IsEnabled"" = true),
 (SELECT COALESCE(""Stock""::text, '') FROM ""Products"" WHERE ""Id"" = '{Markers.ProductId}'),
 (SELECT COALESCE(""Quantity""::text, '') FROM ""ProductStocks"" WHERE ""ProductId"" = '{Markers.ProductId}' AND ""WarehouseId"" = '{Markers.WarehouseId}'),
 (SELECT COALESCE(""Status"", '') FROM ""PurchaseOrders"" WHERE ""Id"" = '{Markers.PurchaseOrderId}'),
 (SELECT COALESCE(""IsPaid""::text, '') FROM ""ContractorJobs"" WHERE ""Id"" = '{Markers.ContractorJobId}'),
 (SELECT COUNT(*) FROM ""WorkLogs""),
 (SELECT COUNT(*) FROM ""ProjectCertificates""),
 (SELECT COUNT(*) FROM ""Companies""),
 (SELECT COUNT(*) FROM ""Branches""),
 (SELECT COUNT(*) FROM ""Products""),
 (SELECT COUNT(*) FROM ""Projects""),
 (SELECT COUNT(*) FROM ""Providers""),
 (SELECT COUNT(*) FROM ""SalesInvoices""),
 (SELECT COUNT(*) FROM ""SupplierInvoices""),
 (SELECT COUNT(*) FROM ""Dispatches""),
 (SELECT COUNT(*) FROM ""StockMovements""),
 (SELECT COUNT(*) FROM ""GoodsReceipts""),
 (SELECT COUNT(*) FROM ""StockWithdrawals""),
 (SELECT COUNT(*) FROM ""ProjectPhases""),
 (SELECT COUNT(*) FROM ""ContractorJobs""),
 (SELECT COUNT(*) FROM ""PurchaseOrders"")
);";
        return (await ScalarAsync(sql)) ?? "";
    }

    public async Task<HttpResponseMessage> SendAsync(string method, string path, string? json, string? bearer, string? origin = null)
    {
        HttpContent? content = method switch
        {
            "POST-EMPTY" => new ByteArrayContent(Array.Empty<byte>()),
            "POST-CSV" => CsvContent(),
            "GET" or "DELETE" or "PUT" when string.IsNullOrEmpty(json) => null,
            _ => new StringContent(json ?? "{}", Encoding.UTF8, "application/json")
        };

        var verb = method switch
        {
            "POST-EMPTY" or "POST-CSV" => HttpMethod.Post,
            "PUT" => HttpMethod.Put,
            "DELETE" => HttpMethod.Delete,
            "GET" => HttpMethod.Get,
            _ => HttpMethod.Post
        };

        var request = new HttpRequestMessage(verb, BaseUrl + path) { Content = content };
        if (bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (origin != null)
            request.Headers.TryAddWithoutValidation("Origin", origin);
        return await _http.SendAsync(request);
    }

    public async Task<string> TokenAsync(string username)
    {
        if (_tokens.TryGetValue(username, out var cached))
            return cached;

        var body = JsonSerializer.Serialize(new { username, password = Markers.Password });
        var response = await SendAsync("POST", "/api/Auth/login", body, null);
        var text = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new InvalidOperationException($"Login for {username} returned {(int)response.StatusCode}: {Sanitize(text)}");

        using var doc = JsonDocument.Parse(text);
        var token = FindString(doc.RootElement, "token")
            ?? throw new InvalidOperationException($"Login for {username} did not return a token property.");
        _tokens[username] = token;
        return token;
    }

    public async Task<string?> RoleOfAsync(string username)
    {
        return await ScalarAsync($"SELECT \"Role\" FROM \"Users\" WHERE \"Username\" = '{username.Replace("'", "''")}'");
    }

    public async Task<int> CountAsync(string sql) => int.Parse((await ScalarAsync(sql)) ?? "0");

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var redacted = Regex.Replace(text, "(\"(?i)token\"\\s*:\\s*\")([^\"]*)(\")", "$1[redacted]$3");
        redacted = Regex.Replace(redacted, "Password=[^;\\s\"]+", "Password=[redacted]", RegexOptions.IgnoreCase);
        return redacted.Length > 500 ? redacted[..500] : redacted;
    }

    public static string? FindString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                continue;
            return property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()
                : property.Value.GetRawText();
        }
        return null;
    }

    private async Task GrantPermissionsAsync()
    {
        var grants = new (Guid User, string Code)[]
        {
            (Markers.HrUserId, Markers.ModHr),
            (Markers.TreasuryUserId, Markers.ModTreasury),
            (Markers.ProjectsUserId, Markers.ModProjects),
            (Markers.StockInUserId, Markers.ModStockIn),
            (Markers.StockOutUserId, Markers.ModStockOut),
            (Markers.PurchasingUserId, Markers.ModPurchasing),
            (Markers.SalesUserId, Markers.ModSales),
            (Markers.DashboardUserId, Markers.ModDashboard),
            (Markers.AdminModuleUserId, Markers.ModAdmin)
        };

        var sql = new StringBuilder();
        foreach (var (user, code) in grants)
        {
            var moduleId = Modules[code];
            var id = Guid.NewGuid();
            sql.Append($@"INSERT INTO ""UserPermissions"" (""Id"", ""UserId"", ""ModuleId"", ""IsEnabled"") VALUES ('{id}', '{user}', '{moduleId}', true);");
        }
        await ExecuteAsync(sql.ToString());
    }

    private async Task EnsureUsersAsync()
    {
        var users = new (Guid Id, string Name, string Role)[]
        {
            (Markers.SuperAdminId, Markers.SuperAdmin, "SuperAdmin"),
            (Markers.HrUserId, Markers.HrUser, "User"),
            (Markers.TreasuryUserId, Markers.TreasuryUser, "User"),
            (Markers.ProjectsUserId, Markers.ProjectsUser, "User"),
            (Markers.StockInUserId, Markers.StockInUser, "User"),
            (Markers.StockOutUserId, Markers.StockOutUser, "User"),
            (Markers.PurchasingUserId, Markers.PurchasingUser, "User"),
            (Markers.SalesUserId, Markers.SalesUser, "User"),
            (Markers.DashboardUserId, Markers.DashboardUser, "User"),
            (Markers.AdminModuleUserId, Markers.AdminModuleUser, "User"),
            (Markers.PlainUserId, Markers.PlainUser, "User"),
            (Markers.RoleAdminUserId, Markers.RoleAdminUser, "Admin")
        };

        var sql = new StringBuilder();
        foreach (var (id, name, role) in users)
        {
            sql.Append($@"INSERT INTO ""Users"" (""Id"", ""Username"", ""Password"", ""Role"") VALUES ('{id}', '{name}', '{Markers.Password}', '{role}') ON CONFLICT (""Id"") DO NOTHING;");
        }
        await ExecuteAsync(sql.ToString());
    }

    private async Task EnsureModulesAsync()
    {
        var wanted = new[]
        {
            Markers.ModDashboard, Markers.ModStockIn, Markers.ModProjects, Markers.ModHr,
            Markers.ModTreasury, Markers.ModStockOut, Markers.ModPurchasing, Markers.ModSales, Markers.ModAdmin
        };
        foreach (var code in wanted)
        {
            await ExecuteAsync($@"
INSERT INTO ""SystemModules"" (""Id"", ""Name"", ""Code"")
SELECT '{Guid.NewGuid()}', '{code}', '{code}'
WHERE NOT EXISTS (SELECT 1 FROM ""SystemModules"" WHERE ""Code"" = '{code}');");
            var id = await ScalarAsync($"SELECT \"Id\"::text FROM \"SystemModules\" WHERE \"Code\" = '{code}'");
            Modules[code] = Guid.Parse(id ?? throw new InvalidOperationException($"Module {code} was not stored."));
        }
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return value == null || value is DBNull ? null : value.ToString();
    }

    private static MultipartFormDataContent CsvContent()
    {
        var bytes = Encoding.Latin1.GetBytes(
            "id,name,dob,address,city,phone,email\nC9,Ada Lovelace,1990-01-01,Hidden Street 9,X,1,a@b.c\n");
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        var form = new MultipartFormDataContent();
        form.Add(file, "file", "people.csv");
        return form;
    }

    private async Task<bool> WaitUntilReady()
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            if (_process is { HasExited: true })
                return false;
            try
            {
                var response = await _http.GetAsync(BaseUrl + "/api/Employees");
                return response != null;
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }
            await Task.Delay(500);
        }
        return false;
    }

    private static async Task RecreateDatabaseAsync()
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using (var kill = new NpgsqlCommand(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{DatabaseName}' AND pid <> pg_backend_pid()", conn))
        {
            await kill.ExecuteNonQueryAsync();
        }
        await using (var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {DatabaseName}", conn))
            await drop.ExecuteNonQueryAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {DatabaseName}", conn))
            await create.ExecuteNonQueryAsync();
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindApiDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "SoctechERP.API", "SoctechERP.API.csproj");
            if (File.Exists(candidate))
                return Path.GetDirectoryName(candidate)!;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find SoctechERP.API.csproj.");
    }

    private void AppendLog(string? line)
    {
        if (line == null)
            return;
        lock (_log)
        {
            _log.AppendLine(line);
            if (_log.Length > 80_000)
                _log.Remove(0, _log.Length - 40_000);
        }
    }

    private string Tail()
    {
        lock (_log)
            return Sanitize(_log.ToString());
    }
}

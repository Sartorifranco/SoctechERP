using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;
using SoctechERP.API.Controllers;

namespace SoctechERP.API.Tests;

/// <summary>
/// Boots the API the product ships and points it at a throwaway PostgreSQL database.
/// Requests go through Kestrel, routing, and the treasury handlers.
/// </summary>
public sealed class TreasuryApiFactory : IAsyncLifetime
{
    private const string AdminConnectionString =
        "Host=127.0.0.1;Port=5432;Database=postgres;Username=soctech_test";

    private Process? _process;
    private readonly StringBuilder _logs = new();

    public string DatabaseName { get; } = "soctech_w_" + Guid.NewGuid().ToString("N");

    public string ConnectionString =>
        $"Host=127.0.0.1;Port=5432;Database={DatabaseName};Username=soctech_test";

    public Uri BaseAddress { get; private set; } = new("http://127.0.0.1");

    public async Task InitializeAsync()
    {
        await using (var connection = new NpgsqlConnection(AdminConnectionString))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{DatabaseName}\"", connection);
            await create.ExecuteNonQueryAsync();
        }

        var port = FreeTcpPort();
        BaseAddress = new Uri($"http://127.0.0.1:{port}");
        var apiDll = typeof(TreasuryController).Assembly.Location;

        var start = new ProcessStartInfo("dotnet", $"\"{apiDll}\"")
        {
            WorkingDirectory = Path.GetDirectoryName(apiDll)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ASPNETCORE_URLS"] = BaseAddress.ToString();
        start.Environment["ConnectionStrings__DefaultConnection"] = ConnectionString;

        _process = new Process { StartInfo = start, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, eventArgs) => AppendLog(eventArgs.Data);
        _process.ErrorDataReceived += (_, eventArgs) => AppendLog(eventArgs.Data);
        if (!_process.Start())
            throw new InvalidOperationException("The API process did not start.");

        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        var ready = await WaitUntilListeningAsync(TimeSpan.FromSeconds(90));
        if (!ready)
        {
            throw new InvalidOperationException(
                "The API did not listen in time. Log tail: " + Tail());
        }
    }

    public HttpClient CreateClient()
    {
        return new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<decimal> TotalCashAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COALESCE(SUM(\"Balance\"), 0) FROM \"Wallets\"",
            connection);
        return (decimal)(await command.ExecuteScalarAsync())!;
    }

    public async Task<decimal?> WalletBalanceAsync(Guid walletId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT \"Balance\" FROM \"Wallets\" WHERE \"Id\" = @id",
            connection);
        command.Parameters.AddWithValue("id", walletId);
        var value = await command.ExecuteScalarAsync();
        return value is decimal balance ? balance : null;
    }

    public async Task<int> TransactionCountAsync(Guid walletId)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM \"FinancialTransactions\" WHERE \"WalletId\" = @id",
            connection);
        command.Parameters.AddWithValue("id", walletId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    public async Task DisposeAsync()
    {
        if (_process is { HasExited: false })
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }

        _process?.Dispose();

        await using var connection = new NpgsqlConnection(AdminConnectionString);
        await connection.OpenAsync();
        await using (var terminate = new NpgsqlCommand(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid()",
            connection))
        {
            terminate.Parameters.AddWithValue("db", DatabaseName);
            await terminate.ExecuteNonQueryAsync();
        }

        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DatabaseName}\"", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private async Task<bool> WaitUntilListeningAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_process is { HasExited: true })
                return false;

            if (_logs.ToString().Contains("Now listening on:", StringComparison.Ordinal))
            {
                try
                {
                    using var probe = CreateClient();
                    var response = await probe.GetAsync("/api/Treasury/wallets");
                    if (response.StatusCode == HttpStatusCode.OK)
                        return true;
                }
                catch (HttpRequestException)
                {
                    // The listen line can be written before the socket accepts.
                }
            }

            await Task.Delay(200);
        }

        return false;
    }

    private void AppendLog(string? line)
    {
        if (line is null)
            return;

        lock (_logs)
        {
            _logs.AppendLine(line);
        }
    }

    private string Tail()
    {
        var text = _logs.ToString();
        const int max = 2000;
        return text.Length <= max ? text : text[^max..];
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

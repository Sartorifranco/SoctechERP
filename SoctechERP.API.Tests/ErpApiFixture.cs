using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace SoctechERP.API.Tests;

public sealed class ErpApiFixture : IAsyncLifetime
{
    public const string ConnectionString =
        "Host=127.0.0.1;Port=5432;Database=soctech_negative_amount_test;Username=soctech_test;Password=placeholder";

    public HttpClient Client { get; private set; } = null!;

    private Process? _process;

    public async Task InitializeAsync()
    {
        var repoRoot = FindRepoRoot();
        var project = Path.Combine(repoRoot, "SoctechERP.API", "SoctechERP.API.csproj");
        var port = FreePort();
        var baseUrl = $"http://127.0.0.1:{port}";

        var start = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --project \"{project}\" --no-launch-profile",
            WorkingDirectory = Path.Combine(repoRoot, "SoctechERP.API"),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["ASPNETCORE_URLS"] = baseUrl;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ConnectionStrings__DefaultConnection"] = ConnectionString;
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        var log = new StringBuilder();
        _process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the API process.");
        _process.OutputDataReceived += (_, e) => Append(log, e.Data);
        _process.ErrorDataReceived += (_, e) => Append(log, e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        Client = new HttpClient { BaseAddress = new Uri(baseUrl) };

        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (DateTime.UtcNow < deadline)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException(
                    $"API exited with code {_process.ExitCode} before it accepted requests.{Environment.NewLine}{log}");
            }

            try
            {
                var ready = await Client.GetAsync("/api/Projects");
                if (ready.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(400);
        }

        throw new TimeoutException($"API did not accept requests.{Environment.NewLine}{log}");
    }

    public Task DisposeAsync()
    {
        Client.Dispose();
        if (_process is { HasExited: false })
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(10_000);
        }

        _process?.Dispose();
        return Task.CompletedTask;
    }

    private static void Append(StringBuilder log, string? line)
    {
        if (line == null)
        {
            return;
        }

        lock (log)
        {
            log.AppendLine(line);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SoctechERP.API", "SoctechERP.API.csproj")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate the SoctechERP repository root from the test output directory.");
    }
}

[CollectionDefinition("erp-api")]
public sealed class ErpApiCollection : ICollectionFixture<ErpApiFixture>;

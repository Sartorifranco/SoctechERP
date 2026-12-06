using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SoctechERP.API.Tests;

public sealed class ApiProcessHost : IAsyncDisposable
{
    public const string ConnectionString =
        "Host=127.0.0.1;Port=5432;Database=soctech_erp_test;Username=soctech_test;Password=soctech_test;Ssl Mode=Disable";

    private readonly Process _process;
    private readonly StringBuilder _log = new();

    private ApiProcessHost(Process process, string baseUrl, GeminiCaptureProxy proxy)
    {
        _process = process;
        BaseUrl = baseUrl;
        Proxy = proxy;
    }

    public string BaseUrl { get; }
    public GeminiCaptureProxy Proxy { get; }

    public static async Task<ApiProcessHost> StartAsync(bool stallProxy)
    {
        var proxy = GeminiCaptureProxy.Start(stallProxy);
        var port = FreeTcpPort();
        var baseUrl = $"http://127.0.0.1:{port}";
        var dll = FindApiDll();
        var start = new ProcessStartInfo
        {
            FileName = FindDotnet(),
            Arguments = $"exec \"{dll}\"",
            WorkingDirectory = Path.GetDirectoryName(dll)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["ASPNETCORE_URLS"] = baseUrl;
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        start.Environment["ConnectionStrings__DefaultConnection"] = ConnectionString;
        var proxyUrl = $"http://127.0.0.1:{proxy.Port}";
        start.Environment["http_proxy"] = proxyUrl;
        start.Environment["https_proxy"] = proxyUrl;
        start.Environment["HTTP_PROXY"] = proxyUrl;
        start.Environment["HTTPS_PROXY"] = proxyUrl;
        start.Environment["ALL_PROXY"] = proxyUrl;
        start.Environment["all_proxy"] = proxyUrl;
        start.Environment["NO_PROXY"] = "localhost,127.0.0.1";
        start.Environment["no_proxy"] = "localhost,127.0.0.1";

        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var host = new ApiProcessHost(process, baseUrl, proxy);
        process.OutputDataReceived += (_, eventArgs) => host.AppendLog(eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => host.AppendLog(eventArgs.Data);
        if (!process.Start())
            throw new InvalidOperationException("Failed to start the API process.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var environ = await File.ReadAllTextAsync($"/proc/{process.Id}/environ");
        var flat = environ.Replace('\0', '\n');
        if (!flat.Contains($"https_proxy={proxyUrl}", StringComparison.Ordinal))
            throw new InvalidOperationException("The API process did not receive the capture proxy.");

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var ready = false;
        for (var attempt = 0; attempt < 60; attempt++)
        {
            if (process.HasExited)
                throw new InvalidOperationException("API process exited during startup. " + host.RecentLog());
            try
            {
                var response = await client.GetAsync($"{baseUrl}/swagger/index.html");
                if (response.IsSuccessStatusCode)
                {
                    ready = true;
                    break;
                }
            }
            catch (HttpRequestException)
            {
            }
            catch (TaskCanceledException)
            {
            }
            await Task.Delay(500);
        }

        if (!ready)
            throw new InvalidOperationException("API did not start listening. " + host.RecentLog());

        return host;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
        }
        catch (InvalidOperationException)
        {
        }
        _process.Dispose();
        await Proxy.DisposeAsync();
    }

    private void AppendLog(string? line)
    {
        if (line == null)
            return;
        lock (_log)
        {
            if (_log.Length > 16_000)
                _log.Remove(0, 8_000);
            _log.AppendLine(SecretRedaction.Redact(line));
        }
    }

    internal string RecentLog()
    {
        lock (_log)
            return _log.ToString();
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindApiDll()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "SoctechERP.API", "bin", "Debug", "net8.0", "SoctechERP.API.dll");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not find SoctechERP.API.dll. Build the API project before running tests.");
    }

    private static string FindDotnet()
    {
        var home = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(home))
        {
            var rooted = Path.Combine(home, "dotnet");
            if (File.Exists(rooted))
                return rooted;
        }
        var userDotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet");
        if (File.Exists(userDotnet))
            return userDotnet;
        return "dotnet";
    }
}

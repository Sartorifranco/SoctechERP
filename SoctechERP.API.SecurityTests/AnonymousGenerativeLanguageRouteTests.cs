using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace SoctechERP.API.SecurityTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AiApiCollection : ICollectionFixture<AiApiFixture>
{
    public const string Name = "ai-api";
}

public sealed class AiApiFixture : IAsyncLifetime
{
    private BlockingConnectProxy? _proxy;
    private Process? _server;
    private string? _logPath;

    public string BaseUrl { get; private set; } = "";

    public BlockingConnectProxy Proxy => _proxy ?? throw new InvalidOperationException("Proxy is not running.");

    public async Task InitializeAsync()
    {
        _proxy = new BlockingConnectProxy();
        var port = GetFreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _logPath = Path.Combine(Path.GetTempPath(), $"soctech-ai-api-{port}.log");

        var projectDir = FindRepoRoot();
        var apiProject = Path.Combine(projectDir, "SoctechERP.API", "SoctechERP.API.csproj");
        var proxyUri = $"http://127.0.0.1:{_proxy.Port}";

        _server = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList =
                {
                    "run",
                    "--project", apiProject,
                    "--no-launch-profile",
                    "--no-build"
                },
                WorkingDirectory = projectDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            }
        };

        var env = _server.StartInfo.Environment;
        env["ASPNETCORE_ENVIRONMENT"] = "Production";
        env["ASPNETCORE_URLS"] = BaseUrl;
        // Fail the database connection immediately. The host catches migration errors and still listens.
        env["ConnectionStrings__DefaultConnection"] = "Host=127.0.0.1;Port=1;Timeout=1;Command Timeout=1;Database=none;Username=test;Password=test";
        env["https_proxy"] = proxyUri;
        env["HTTPS_PROXY"] = proxyUri;
        env["http_proxy"] = proxyUri;
        env["HTTP_PROXY"] = proxyUri;
        env["all_proxy"] = proxyUri;
        env["ALL_PROXY"] = proxyUri;
        env["no_proxy"] = "";
        env["NO_PROXY"] = "";

        if (!_server.Start())
        {
            throw new InvalidOperationException("Failed to start the API host.");
        }

        var log = new StreamWriter(new FileStream(_logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            AutoFlush = true
        };
        _server.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                log.WriteLine(Redact(e.Data));
            }
        };
        _server.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                log.WriteLine(Redact(e.Data));
            }
        };
        _server.BeginOutputReadLine();
        _server.BeginErrorReadLine();

        using var client = NewClient();
        var deadline = DateTime.UtcNow.AddSeconds(90);
        Exception? last = null;
        while (DateTime.UtcNow < deadline)
        {
            if (_server.HasExited)
            {
                throw new InvalidOperationException($"API host exited early with code {_server.ExitCode}.");
            }

            try
            {
                using var response = await client.GetAsync($"{BaseUrl}/api/Ai/chat");
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(500);
            }
        }

        throw new InvalidOperationException("API host did not accept connections.", last);
    }

    public HttpClient NewClient()
    {
        var handler = new HttpClientHandler { UseProxy = false };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task DisposeAsync()
    {
        if (_server is { HasExited: false })
        {
            try
            {
                _server.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }

            await _server.WaitForExitAsync();
        }

        _server?.Dispose();
        if (_proxy != null)
        {
            await _proxy.DisposeAsync();
        }

        if (_logPath != null && File.Exists(_logPath))
        {
            var redacted = Redact(File.ReadAllText(_logPath));
            File.WriteAllText(_logPath, redacted);
            File.Delete(_logPath);
        }
    }

    private static readonly Regex KeyShape = new(@"AIza[0-9A-Za-z_\-]{20,}", RegexOptions.Compiled);

    internal static string Redact(string value) => KeyShape.Replace(value, "[redacted-key]");

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SoctechERP.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root.");
    }
}

[Collection(AiApiCollection.Name)]
public class AnonymousGenerativeLanguageRouteTests
{
    private readonly AiApiFixture _fixture;

    public AnonymousGenerativeLanguageRouteTests(AiApiFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Chat_WithoutCredentials_IsRejectedBeforeCallingTheProvider()
    {
        await AssertRejectedWithoutProviderCall(async client =>
        {
            using var body = new StringContent("""{"question":"ping"}""", Encoding.UTF8, "application/json");
            return await client.PostAsync($"{_fixture.BaseUrl}/api/Ai/chat", body);
        });
    }

    [Fact]
    public async Task AiScanInvoice_WithoutCredentials_IsRejectedBeforeCallingTheProvider()
    {
        await AssertRejectedWithoutProviderCall(async client =>
        {
            using var form = InvoiceForm();
            return await client.PostAsync($"{_fixture.BaseUrl}/api/Ai/scan-invoice", form);
        });
    }

    [Fact]
    public async Task ScanInvoice_WithoutCredentials_IsRejectedBeforeCallingTheProvider()
    {
        await AssertRejectedWithoutProviderCall(async client =>
        {
            using var form = InvoiceForm();
            return await client.PostAsync($"{_fixture.BaseUrl}/api/Scan/invoice", form);
        });
    }

    private async Task AssertRejectedWithoutProviderCall(Func<HttpClient, Task<HttpResponseMessage>> send)
    {
        var before = _fixture.Proxy.ObservedCount;
        using var client = _fixture.NewClient();
        using var response = await send(client);
        var observed = _fixture.Proxy.ObservedHosts;
        var contacted = observed.Count - before;
        var rejected = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
        var hosts = contacted <= 0
            ? ""
            : " Upstream hosts contacted: " + string.Join(", ", observed.Skip(before));

        Assert.True(rejected && contacted == 0,
            $"Anonymous caller received {(int)response.StatusCode} {response.StatusCode} and opened {contacted} provider connection(s). "
            + "Chat and invoice scan must require authentication and must not call the generative-language provider for an unauthenticated request."
            + hosts);
    }

    private static MultipartFormDataContent InvoiceForm()
    {
        var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        form.Add(bytes, "file", "invoice.jpg");
        return form;
    }
}

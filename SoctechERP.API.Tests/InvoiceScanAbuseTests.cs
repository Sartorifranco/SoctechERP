using System.Net;
using Xunit;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SoctechERP.API.Tests;

[CollectionDefinition(Name)]
public sealed class ScannerCollection : ICollectionFixture<ScannerFixture>
{
    public const string Name = "invoice-scanner";
}

public sealed class ScannerFixture : IAsyncLifetime
{
    public ApiProcessHost Host { get; private set; } = null!;
    public string Token { get; private set; } = "";

    public async Task InitializeAsync()
    {
        Host = await ApiProcessHost.StartAsync(stallProxy: false);
        Token = await SignInAsync(Host.BaseUrl);
    }

    public async Task DisposeAsync()
    {
        if (Host != null)
            await Host.DisposeAsync();
    }

    private static async Task<string> SignInAsync(string baseUrl)
    {
        using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };
        const string username = "invoice-scan-tester";
        const string password = "invoice-scan-test-pass";
        var register = await client.PostAsync(
            "/api/Auth/register",
            Json(new { username, password, role = "Admin" }));
        if (register.StatusCode is not HttpStatusCode.OK and not HttpStatusCode.BadRequest)
            throw new InvalidOperationException($"Register failed with {(int)register.StatusCode}.");

        var login = await client.PostAsync("/api/Auth/login", Json(new { username, password }));
        if (login.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"Login failed with {(int)login.StatusCode}.");

        using var document = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Name.Equals("token", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString() ?? throw new InvalidOperationException("Login returned an empty token.");
            }
        }
        throw new InvalidOperationException("Login response did not include a token.");
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}

[Collection(ScannerCollection.Name)]
public sealed class InvoiceScanAbuseTests
{
    private const int FewMegabytes = 4 * 1024 * 1024;
    private const int RateLimitBurst = 10;
    private const int MaxCallsInBurst = 5;

    private static readonly string[] ScanRoutes = ["/api/Ai/scan-invoice", "/api/Scan/invoice"];

    private readonly ScannerFixture _fixture;

    public InvoiceScanAbuseTests(ScannerFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Anonymous_invoice_scans_do_not_forward_the_upload()
    {
        using var client = AnonymousClient();
        var payload = Encoding.ASCII.GetBytes(new string('A', 256 * 1024));
        var failures = new List<string>();
        foreach (var route in ScanRoutes)
        {
            var before = _fixture.Host.Proxy.Snapshot();
            using var response = await client.PostAsync(route, ImageContent(payload, "invoice.png", "image/png"));
            var forwarded = _fixture.Host.Proxy.Snapshot().Delta(before);
            CollectGeminiCall(failures, route, forwarded);
            if (response.StatusCode is not HttpStatusCode.Unauthorized and not HttpStatusCode.Forbidden)
                failures.Add($"{route} accepted an anonymous upload with {(int)response.StatusCode}.");
        }
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    [Fact]
    public async Task Anonymous_chat_does_not_call_gemini()
    {
        using var client = AnonymousClient();
        var before = _fixture.Host.Proxy.Snapshot();
        using var response = await client.PostAsync("/api/Ai/chat", Json(new { question = "hola" }));
        var forwarded = _fixture.Host.Proxy.Snapshot().Delta(before);
        AssertNoGeminiCall("/api/Ai/chat", forwarded);
        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Anonymous chat returned {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task Signed_in_oversized_upload_is_rejected_before_the_body_is_consumed()
    {
        var png = new byte[FewMegabytes + (1024 * 1024)];
        png[0] = 0x89;
        png[1] = 0x50;
        png[2] = 0x4E;
        png[3] = 0x47;
        var failures = new List<string>();
        foreach (var route in ScanRoutes)
        {
            var before = _fixture.Host.Proxy.Snapshot();
            var result = await PostUntilRejectedAsync(route, "invoice.png", "image/png", png, _fixture.Token);
            var forwarded = _fixture.Host.Proxy.Snapshot().Delta(before);
            CollectGeminiCall(failures, route, forwarded);
            if (result.BytesSent >= result.TotalBytes)
                failures.Add($"{route} consumed the entire upload ({result.BytesSent} of {result.TotalBytes} bytes) before answering {result.Status?.ToString() ?? "nothing"}.");
            if (result.Status is not 400 and not 413)
                failures.Add($"{route} returned {result.Status?.ToString() ?? "no response"} for a {png.Length}-byte upload.");
        }
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    [Fact]
    public async Task Signed_in_non_images_are_rejected_and_not_forwarded()
    {
        using var client = SignedInClient();
        var cases = new (string Name, string Type, byte[] Bytes)[]
        {
            ("notes.txt", "text/plain", Encoding.UTF8.GetBytes("not an invoice")),
            ("invoice.pdf", "application/pdf", Encoding.ASCII.GetBytes("%PDF-1.4 not an image")),
            ("payload.exe", "application/octet-stream", new byte[] { 0x4D, 0x5A, 0x00, 0x00 }),
            ("upload", "application/octet-stream", Encoding.UTF8.GetBytes("no extension")),
            ("photo.png", "image/png", Encoding.UTF8.GetBytes("this is not a png")),
        };

        var failures = new List<string>();
        foreach (var route in ScanRoutes)
        {
            foreach (var sample in cases)
            {
                var before = _fixture.Host.Proxy.Snapshot();
                using var response = await client.PostAsync(route, ImageContent(sample.Bytes, sample.Name, sample.Type));
                var forwarded = _fixture.Host.Proxy.Snapshot().Delta(before);
                CollectGeminiCall(failures, $"{route} {sample.Name}", forwarded);
                if (response.StatusCode is not HttpStatusCode.BadRequest and not HttpStatusCode.UnsupportedMediaType)
                    failures.Add($"{route} accepted {sample.Name} with {(int)response.StatusCode}.");
            }
        }
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    [Fact]
    public async Task Signed_in_chat_burst_is_rate_limited()
    {
        using var client = SignedInClient();
        var before = _fixture.Host.Proxy.Snapshot();
        var tasks = Enumerable.Range(0, RateLimitBurst)
            .Select(_ => client.PostAsync("/api/Ai/chat", Json(new { question = "ping" })))
            .ToArray();
        var responses = await Task.WhenAll(tasks);
        var forwarded = _fixture.Host.Proxy.Snapshot().Delta(before);
        AssertRateLimited("/api/Ai/chat", responses, forwarded);
    }

    [Fact]
    public async Task Signed_in_scan_burst_is_rate_limited_on_both_routes()
    {
        using var client = SignedInClient();
        var failures = new List<string>();
        foreach (var route in ScanRoutes)
        {
            var before = _fixture.Host.Proxy.Snapshot();
            var tasks = Enumerable.Range(0, RateLimitBurst)
                .Select(_ => client.PostAsync(route, ImageContent(OnePixelPng, "invoice.png", "image/png")))
                .ToArray();
            var responses = await Task.WhenAll(tasks);
            var forwarded = _fixture.Host.Proxy.Snapshot().Delta(before);
            CollectRateLimit(failures, route, responses, forwarded);
        }
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    [Fact]
    public async Task Sequential_calls_reuse_one_outbound_connection()
    {
        using var client = SignedInClient();
        var failures = new List<string>();
        foreach (var route in ScanRoutes.Append("/api/Ai/chat"))
        {
            var before = _fixture.Host.Proxy.Snapshot();
            for (var i = 0; i < 3; i++)
            {
                using var response = route.EndsWith("chat", StringComparison.Ordinal)
                    ? await client.PostAsync(route, Json(new { question = "ping" }))
                    : await client.PostAsync(route, ImageContent(OnePixelPng, "invoice.png", "image/png"));
                if (!response.IsSuccessStatusCode)
                    failures.Add($"{route} sequential call {i + 1} returned {(int)response.StatusCode}.");
            }

            var forwarded = _fixture.Host.Proxy.Snapshot().Delta(before);
            if (forwarded.AcceptedConnections > 1)
                failures.Add($"{route} opened {forwarded.AcceptedConnections} outbound connections for 3 sequential calls.");
            if (forwarded.HttpCalls > 3)
                failures.Add($"{route} issued {forwarded.HttpCalls} Gemini calls for 3 sequential calls.");
        }
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    private HttpClient AnonymousClient() => new()
    {
        BaseAddress = new Uri(_fixture.Host.BaseUrl),
        Timeout = TimeSpan.FromSeconds(30),
    };

    private HttpClient SignedInClient()
    {
        var client = AnonymousClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _fixture.Token);
        return client;
    }

    private static void AssertNoGeminiCall(string operation, ProxySnapshot forwarded)
    {
        var failures = new List<string>();
        CollectGeminiCall(failures, operation, forwarded);
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    private static void CollectGeminiCall(List<string> failures, string operation, ProxySnapshot forwarded)
    {
        if (forwarded.Attempts != 0)
        {
            failures.Add(
                $"{operation} reached Gemini (connections={forwarded.AcceptedConnections}, calls={forwarded.HttpCalls}, largestBody={forwarded.LargestBody}, payloadForwarded={forwarded.PayloadForwarded}).");
        }
    }

    private static void CollectRateLimit(List<string> failures, string operation, HttpResponseMessage[] responses, ProxySnapshot forwarded)
    {
        try
        {
            if (forwarded.Attempts > MaxCallsInBurst)
                failures.Add($"{operation} forwarded {forwarded.Attempts} of {RateLimitBurst} immediate calls.");
            if (!responses.Any(response => response.StatusCode == (HttpStatusCode)429))
                failures.Add($"{operation} did not return 429.");
        }
        finally
        {
            foreach (var response in responses)
                response.Dispose();
        }
    }

    private static void AssertRateLimited(string operation, HttpResponseMessage[] responses, ProxySnapshot forwarded)
    {
        var failures = new List<string>();
        CollectRateLimit(failures, operation, responses, forwarded);
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    private async Task<UploadResult> PostUntilRejectedAsync(
        string route,
        string fileName,
        string contentType,
        byte[] fileBytes,
        string token)
    {
        var body = Multipart(fileName, contentType, fileBytes, out var multipartType);
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(IPAddress.Loopback, new Uri(_fixture.Host.BaseUrl).Port);
        var stream = tcp.GetStream();
        var head =
            $"POST {route} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{new Uri(_fixture.Host.BaseUrl).Port}\r\n" +
            $"Authorization: Bearer {token}\r\n" +
            $"Content-Type: {multipartType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n" +
            "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));

        using var readDone = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var statusTask = ReadStatusAsync(stream, readDone.Token);
        var sent = 0;
        while (sent < body.Length && !statusTask.IsCompleted)
        {
            var size = Math.Min(32 * 1024, body.Length - sent);
            var writeTask = stream.WriteAsync(body.AsMemory(sent, size), readDone.Token).AsTask();
            var finished = await Task.WhenAny(writeTask, statusTask);
            if (finished == statusTask)
                break;
            await writeTask;
            sent += size;
        }

        int? status = null;
        try
        {
            status = await statusTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }

        return new UploadResult(status, sent, body.Length);
    }

    private static async Task<int> ReadStatusAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[128];
        var used = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(used, buffer.Length - used), cancellationToken);
            if (read == 0)
                throw new IOException("connection closed before a status line");
            used += read;
            var text = Encoding.ASCII.GetString(buffer, 0, used);
            var lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
            if (lineEnd < 0)
            {
                if (used == buffer.Length)
                    throw new IOException("status line exceeded 128 bytes");
                continue;
            }

            var line = text[..lineEnd];
            var parts = line.Split(' ');
            if (parts.Length < 2 || !int.TryParse(parts[1], out var status))
                throw new IOException("unrecognized status line");
            return status;
        }
    }

    private static ByteArrayContent ImageContent(byte[] bytes, string fileName, string contentType)
    {
        var multipart = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        multipart.Add(file, "file", fileName);
        var body = multipart.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = multipart.Headers.ContentType;
        multipart.Dispose();
        return content;
    }

    private static byte[] Multipart(string fileName, string contentType, byte[] fileBytes, out string header)
    {
        const string boundary = "----SoctechTestBoundary";
        header = $"multipart/form-data; boundary={boundary}";
        using var stream = new MemoryStream();
        void Write(string value) => stream.Write(Encoding.UTF8.GetBytes(value));
        Write($"--{boundary}\r\n");
        Write($"Content-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\n");
        Write($"Content-Type: {contentType}\r\n\r\n");
        stream.Write(fileBytes);
        Write($"\r\n--{boundary}--\r\n");
        return stream.ToArray();
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly record struct UploadResult(int? Status, int BytesSent, int TotalBytes);
}

[CollectionDefinition(TimeoutCollection.Name)]
public sealed class TimeoutCollection : ICollectionFixture<TimeoutFixture>
{
    public const string Name = "invoice-scanner-timeout";
}

public sealed class TimeoutFixture : IAsyncLifetime
{
    public ApiProcessHost Host { get; private set; } = null!;

    public async Task InitializeAsync() => Host = await ApiProcessHost.StartAsync(stallProxy: true);

    public async Task DisposeAsync()
    {
        if (Host != null)
            await Host.DisposeAsync();
    }
}

[Collection(TimeoutCollection.Name)]
public sealed class InvoiceScanTimeoutTests
{
    private readonly TimeoutFixture _fixture;

    public InvoiceScanTimeoutTests(TimeoutFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Gemini_calls_finish_within_a_short_timeout()
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri(_fixture.Host.BaseUrl),
            Timeout = TimeSpan.FromSeconds(16),
        };

        var failures = new List<string>();
        await CollectSlowCall(failures, client, "/api/Ai/scan-invoice", ImageUpload());
        await CollectSlowCall(failures, client, "/api/Scan/invoice", ImageUpload());
        await CollectSlowCall(failures, client, "/api/Ai/chat", new StringContent(
            "{\"question\":\"ping\"}",
            Encoding.UTF8,
            "application/json"));
        Assert.True(failures.Count == 0, string.Join(" ", failures));
    }

    private static async Task CollectSlowCall(List<string> failures, HttpClient client, string route, HttpContent content)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var response = await client.PostAsync(route, content);
            watch.Stop();
            if (watch.Elapsed >= TimeSpan.FromSeconds(15))
                failures.Add($"{route} waited {watch.Elapsed.TotalSeconds:F1}s on the outbound Gemini call.");
        }
        catch (TaskCanceledException)
        {
            failures.Add($"{route} was still waiting on Gemini after {watch.Elapsed.TotalSeconds:F1}s.");
        }
    }

    private static HttpContent ImageUpload()
    {
        var multipart = new MultipartFormDataContent();
        var file = new ByteArrayContent(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        multipart.Add(file, "file", "invoice.png");
        return multipart;
    }
}

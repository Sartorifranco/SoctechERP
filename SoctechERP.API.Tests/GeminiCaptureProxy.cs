using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SoctechERP.API.Tests;

/// <summary>
/// Local HTTP proxy that terminates TLS for the Gemini host and records calls.
/// Nothing is forwarded.
/// </summary>
public sealed class GeminiCaptureProxy : IAsyncDisposable
{
    public const string GeminiHost = "generativelanguage.googleapis.com";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly X509Certificate2 _serverCertificate;
    private readonly List<TcpClient> _held = new();
    private readonly object _gate = new();
    private readonly bool _stall;
    private int _acceptedConnections;
    private readonly List<CallRecord> _calls = new();

    private GeminiCaptureProxy(X509Certificate2 serverCertificate, bool stall)
    {
        _serverCertificate = serverCertificate;
        _stall = stall;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    public int Port { get; }

    public static GeminiCaptureProxy Start(bool stall = false)
    {
        var certificate = TestCertificateAuthority.IssueGeminiServerCertificate();
        return new GeminiCaptureProxy(certificate, stall);
    }

    public ProxySnapshot Snapshot()
    {
        lock (_gate)
            return new ProxySnapshot(_acceptedConnections, _calls.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        lock (_held)
        {
            foreach (var client in _held)
                client.Dispose();
            _held.Clear();
        }
        _serverCertificate.Dispose();
        await Task.CompletedTask;
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            if (_stall)
            {
                lock (_held)
                    _held.Add(client);
                continue;
            }

            _ = Task.Run(() => HandleClient(client));
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var headerBytes = await ReadUntilDoubleCrlf(stream, _cts.Token);
                if (headerBytes == null)
                    return;

                var header = Encoding.ASCII.GetString(headerBytes);
                var requestLine = header.Split("\r\n", 2)[0];
                if (!requestLine.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase))
                    return;

                var target = requestLine.Split(' ')[1];
                var host = target.Split(':')[0];
                if (!host.Equals(GeminiHost, StringComparison.OrdinalIgnoreCase))
                    return;

                lock (_gate)
                    _acceptedConnections++;

                var established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                await stream.WriteAsync(established, _cts.Token);

                using var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _serverCertificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, _cts.Token);

                while (!_cts.IsCancellationRequested)
                {
                    var httpHeader = await ReadUntilDoubleCrlf(ssl, _cts.Token);
                    if (httpHeader == null)
                        break;

                    var httpText = Encoding.ASCII.GetString(httpHeader);
                    var contentLength = ParseContentLength(httpText);
                    var body = await ReadExact(ssl, contentLength, _cts.Token);
                    var sawPayload = IndexOfAscii(body, "QUFBQUFB") >= 0;

                    lock (_gate)
                        _calls.Add(new CallRecord(body.Length, sawPayload));

                    var responseBody = GeminiJson;
                    var responseHead =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/json; charset=utf-8\r\n" +
                        "Connection: keep-alive\r\n" +
                        $"Content-Length: {responseBody.Length}\r\n" +
                        "\r\n";
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes(responseHead), _cts.Token);
                    await ssl.WriteAsync(responseBody, _cts.Token);
                    await ssl.FlushAsync(_cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (AuthenticationException)
            {
            }
        }
    }

    private static int ParseContentLength(string header)
    {
        foreach (var line in header.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), out var length))
            {
                return length;
            }
        }
        return 0;
    }

    private static async Task<byte[]?> ReadUntilDoubleCrlf(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var window = new byte[4];
        var filled = 0;
        while (true)
        {
            var one = new byte[1];
            var read = await stream.ReadAsync(one, cancellationToken);
            if (read == 0)
                return buffer.Length == 0 ? null : buffer.ToArray();

            buffer.WriteByte(one[0]);
            if (filled < 4)
                window[filled++] = one[0];
            else
            {
                Buffer.BlockCopy(window, 1, window, 0, 3);
                window[3] = one[0];
            }

            if (filled == 4 && window[0] == '\r' && window[1] == '\n' && window[2] == '\r' && window[3] == '\n')
                return buffer.ToArray();

            if (buffer.Length > 64 * 1024)
                throw new IOException("proxy header exceeded 64KB");
        }
    }

    private static async Task<byte[]> ReadExact(Stream stream, int length, CancellationToken cancellationToken)
    {
        var body = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), cancellationToken);
            if (read == 0)
                break;
            offset += read;
        }
        return body;
    }

    private static int IndexOfAscii(byte[] haystack, string needle)
    {
        var pattern = Encoding.ASCII.GetBytes(needle);
        if (pattern.Length == 0 || haystack.Length < pattern.Length)
            return -1;
        for (var i = 0; i <= haystack.Length - pattern.Length; i++)
        {
            var match = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                if (haystack[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return i;
        }
        return -1;
    }

    private static readonly byte[] GeminiJson = Encoding.UTF8.GetBytes(
        "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"{\\\"providerName\\\":\\\"Acme\\\",\\\"invoiceNumber\\\":\\\"1\\\",\\\"date\\\":\\\"2024-01-01\\\",\\\"totalAmount\\\":1,\\\"netAmount\\\":1,\\\"vatAmount\\\":0,\\\"items\\\":[]}\"}]}}]}");
}

public readonly record struct CallRecord(int BodyLength, bool SawFilePayload);

public readonly record struct ProxySnapshot(int AcceptedConnections, CallRecord[] Calls)
{
    public int HttpCalls => Calls.Length;

    public ProxySnapshot Delta(ProxySnapshot earlier)
    {
        var calls = Calls.Skip(earlier.Calls.Length).ToArray();
        return new ProxySnapshot(AcceptedConnections - earlier.AcceptedConnections, calls);
    }

    public int Attempts => Math.Max(AcceptedConnections, HttpCalls);

    public long LargestBody => Calls.Length == 0 ? 0 : Calls.Max(call => (long)call.BodyLength);

    public bool PayloadForwarded => Calls.Any(call => call.SawFilePayload);
}

internal static class TestCertificateAuthority
{
    public static X509Certificate2 IssueGeminiServerCertificate()
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest(
            $"CN=Soctech Invoice Scan Test CA {Guid.NewGuid():N}",
            caKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var ca = caRequest.CreateSelfSigned(now.AddDays(-2), now.AddDays(10));

        using (var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser))
        {
            store.Open(OpenFlags.ReadWrite);
            store.Add(ca);
        }

        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest(
            "CN=generativelanguage.googleapis.com",
            serverKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(GeminiCaptureProxy.GeminiHost);
        serverRequest.CertificateExtensions.Add(san.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        serverRequest.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, includeKeyIdentifier: true, includeIssuerAndSerial: false));
        var eku = new OidCollection();
        eku.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
        using var issued = serverRequest.Create(
            ca,
            now.AddDays(-1),
            now.AddDays(2),
            new byte[] { 1, 2, 3, 4 });
        using var withKey = issued.CopyWithPrivateKey(serverKey);
        var pfx = withKey.Export(X509ContentType.Pfx);
        return new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.Exportable);
    }
}

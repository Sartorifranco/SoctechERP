using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SoctechERP.API.SecurityTests;

/// <summary>
/// Accepts HTTP proxy CONNECT tunnels and refuses them. Records only the target host,
/// never the request target or query string, so a credential in a URL cannot land in test output.
/// </summary>
public sealed class BlockingConnectProxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _handlers = new();
    private readonly object _gate = new();

    public BlockingConnectProxy()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    public int Port { get; }

    public IReadOnlyList<string> ObservedHosts
    {
        get
        {
            lock (_gate)
            {
                return _hosts.ToArray();
            }
        }
    }

    private readonly List<string> _hosts = new();

    public int ObservedCount
    {
        get
        {
            lock (_gate)
            {
                return _hosts.Count;
            }
        }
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

            var handler = Task.Run(() => HandleAsync(client));
            lock (_gate)
            {
                _handlers.Add(handler);
            }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        using (var stream = client.GetStream())
        {
            stream.ReadTimeout = 2000;
            var buffer = new byte[512];
            int read;
            try
            {
                read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), _cts.Token);
            }
            catch
            {
                return;
            }

            if (read > 0)
            {
                var head = Encoding.ASCII.GetString(buffer, 0, read);
                var lineBreak = head.IndexOf('\n');
                var firstLine = (lineBreak >= 0 ? head[..lineBreak] : head).Trim();
                string observed;
                if (firstLine.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    observed = parts.Length >= 2 ? parts[1] : "connect";
                }
                else
                {
                    // A forward proxy request would carry the full URL. Do not keep it.
                    observed = "non-connect";
                }

                lock (_gate)
                {
                    _hosts.Add(observed);
                }
            }

            var denied = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            try
            {
                await stream.WriteAsync(denied);
            }
            catch
            {
                // The client may already have gone away.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        Task[] pending;
        lock (_gate)
        {
            pending = _handlers.ToArray();
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Shutdown is best-effort.
        }

        _cts.Dispose();
    }
}

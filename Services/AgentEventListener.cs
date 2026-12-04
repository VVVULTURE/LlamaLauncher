using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaLauncher.Services;

/// <summary>
/// A tiny HTTP endpoint the coding agents' hooks and plugins post their events to:
/// <c>POST /llamalauncher/&lt;secret&gt;/&lt;source&gt;</c> with a JSON body, where source is
/// claude, opencode or kilo. Built on a plain <see cref="TcpListener"/> (no http.sys URL
/// reservation, so no admin rights on Windows) and answers 204 straight away, so a hook never
/// waits on Pushover. Requests without the right secret get 404.
/// </summary>
public sealed class AgentEventListener : IDisposable
{
    public const string PathPrefix = "/llamalauncher/";
    private const int MaxBody = 256 * 1024;
    private const int MaxHeaderBytes = 16 * 1024;

    private readonly string _secret;
    private readonly List<TcpListener> _listeners = new();
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Raised on a thread-pool thread for each accepted event: (source, JSON body).</summary>
    public event Action<string, string>? Received;

    public int Port { get; }

    /// <summary>The addresses actually being listened on.</summary>
    public IReadOnlyList<IPAddress> Addresses => _listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Address).ToList();

    private AgentEventListener(int port, string secret)
    {
        Port = port;
        _secret = secret;
    }

    /// <summary>
    /// Starts listening on <paramref name="addresses"/>. Throws <see cref="SocketException"/>
    /// when none of them can be bound (port in use); addresses that fail after the first are skipped
    /// and reported in <paramref name="warnings"/>.
    /// </summary>
    public static AgentEventListener Start(int port, string secret, IReadOnlyList<IPAddress> addresses, List<string> warnings)
    {
        if (string.IsNullOrEmpty(secret)) throw new ArgumentException("A secret is required.", nameof(secret));
        var listener = new AgentEventListener(port, secret);
        SocketException? first = null;
        foreach (var address in addresses)
        {
            var tcp = new TcpListener(address, port);
            try
            {
                tcp.Start(backlog: 16);
                listener._listeners.Add(tcp);
            }
            catch (SocketException ex)
            {
                first ??= ex;
                warnings.Add($"could not listen on {address}:{port} ({ex.Message})");
            }
        }

        if (listener._listeners.Count == 0)
            throw first ?? new SocketException((int)SocketError.AddressNotAvailable);

        foreach (var tcp in listener._listeners)
            _ = listener.AcceptLoopAsync(tcp);
        return listener;
    }

    /// <summary>
    /// Which addresses to listen on for agents that connect to <paramref name="agentHost"/>:
    /// always loopback; plus that address when it is another IP of this PC, or every address
    /// when it is 0.0.0.0 or a host name.
    /// </summary>
    public static IReadOnlyList<IPAddress> BindAddressesFor(string? agentHost)
    {
        var host = (agentHost ?? string.Empty).Trim().Trim('[', ']');
        if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return new[] { IPAddress.Loopback };
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return new[] { IPAddress.Loopback };
            if (ip.Equals(IPAddress.Any)) return new[] { IPAddress.Any };
            return new[] { IPAddress.Loopback, ip };
        }
        // A host name may resolve to any of this PC's addresses.
        return new[] { IPAddress.Any };
    }

    /// <summary>The URL an agent posts to, e.g. http://127.0.0.1:47321/llamalauncher/SECRET/claude.</summary>
    public static string UrlFor(string? agentHost, int port, string secret, string source)
    {
        var host = string.IsNullOrWhiteSpace(agentHost) || agentHost.Trim() == "0.0.0.0" ? "127.0.0.1" : agentHost.Trim();
        if (host.Contains(':') && !host.StartsWith('[')) host = "[" + host + "]";
        return string.Create(CultureInfo.InvariantCulture, $"http://{host}:{port}{PathPrefix}{secret}/{source}");
    }

    private async Task AcceptLoopAsync(TcpListener tcp)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await tcp.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
                if (request is null)
                {
                    await RespondAsync(stream, 400, "Bad Request", timeout.Token).ConfigureAwait(false);
                    return;
                }

                var (method, path, body) = request.Value;
                if (!TryMatchPath(path, out var source))
                {
                    await RespondAsync(stream, 404, "Not Found", timeout.Token).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(method, "GET", StringComparison.Ordinal) && source == "ping")
                {
                    await RespondAsync(stream, 200, "OK", timeout.Token, "LlamaLauncher").ConfigureAwait(false);
                    return;
                }
                if (!string.Equals(method, "POST", StringComparison.Ordinal))
                {
                    await RespondAsync(stream, 405, "Method Not Allowed", timeout.Token).ConfigureAwait(false);
                    return;
                }

                // Answer first: Claude Code waits for the response before it carries on.
                await RespondAsync(stream, 204, "No Content", timeout.Token).ConfigureAwait(false);
                try { Received?.Invoke(source, body); }
                catch (Exception) { /* a subscriber's failure must not kill the listener */ }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // A client that hung up or stalled; nothing to report.
            }
        }
    }

    /// <summary>True when the path is /llamalauncher/&lt;secret&gt;/&lt;source&gt; with this listener's secret.</summary>
    internal bool TryMatchPath(string path, out string source)
    {
        source = string.Empty;
        var q = path.IndexOf('?');
        if (q >= 0) path = path[..q];
        if (!path.StartsWith(PathPrefix, StringComparison.Ordinal)) return false;
        var parts = path[PathPrefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return false;
        if (!FixedTimeEquals(parts[0], _secret)) return false;
        source = parts[1].ToLowerInvariant();
        return source is "claude" or "opencode" or "kilo" or "ping";
    }

    private static bool FixedTimeEquals(string a, string b)
        => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>Reads one HTTP/1.x request: method, path and body (Content-Length or chunked).</summary>
    internal static async Task<(string Method, string Path, string Body)?> ReadRequestAsync(Stream stream, CancellationToken cancel)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int headerEnd;
        while (true)
        {
            headerEnd = IndexOfHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
            if (headerEnd >= 0) break;
            if (buffer.Length > MaxHeaderBytes) return null;
            var n = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false);
            if (n == 0) return null;
            buffer.Write(chunk, 0, n);
        }

        var all = buffer.ToArray();
        var headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 3) return null;
        var method = requestLine[0];
        var path = requestLine[1];

        long contentLength = 0;
        var chunked = false;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength))
                return null;
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                chunked = true;
        }

        var rest = new MemoryStream();
        rest.Write(all, headerEnd + 4, all.Length - headerEnd - 4);

        byte[] body;
        if (chunked)
        {
            var decoded = await ReadChunkedAsync(stream, rest, chunk, cancel).ConfigureAwait(false);
            if (decoded is null) return null;
            body = decoded;
        }
        else
        {
            if (contentLength < 0 || contentLength > MaxBody) return null;
            while (rest.Length < contentLength)
            {
                var n = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false);
                if (n == 0) return null;
                rest.Write(chunk, 0, n);
            }
            body = rest.ToArray().AsSpan(0, (int)contentLength).ToArray();
        }

        return (method, path, Encoding.UTF8.GetString(body));
    }

    private static async Task<byte[]?> ReadChunkedAsync(Stream stream, MemoryStream pending, byte[] chunk, CancellationToken cancel)
    {
        var output = new MemoryStream();
        var data = pending.ToArray().ToList();
        var pos = 0;

        async Task<bool> EnsureAsync(int count)
        {
            while (data.Count - pos < count)
            {
                var n = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false);
                if (n == 0) return false;
                data.AddRange(chunk.Take(n));
            }
            return true;
        }

        async Task<string?> ReadLineAsync()
        {
            while (true)
            {
                for (var i = pos; i + 1 < data.Count; i++)
                {
                    if (data[i] == '\r' && data[i + 1] == '\n')
                    {
                        var line = Encoding.ASCII.GetString(data.GetRange(pos, i - pos).ToArray());
                        pos = i + 2;
                        return line;
                    }
                }
                if (data.Count - pos > 1024) return null;
                if (!await EnsureAsync(data.Count - pos + 1)) return null;
            }
        }

        while (true)
        {
            var sizeLine = await ReadLineAsync().ConfigureAwait(false);
            if (sizeLine is null) return null;
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0) sizeLine = sizeLine[..semi];
            if (!int.TryParse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) || size < 0)
                return null;
            if (size == 0) return output.ToArray(); // trailers (if any) are ignored
            if (output.Length + size > MaxBody) return null;
            if (!await EnsureAsync(size + 2).ConfigureAwait(false)) return null;
            output.Write(data.GetRange(pos, size).ToArray());
            pos += size + 2; // data + CRLF
        }
    }

    private static int IndexOfHeaderEnd(byte[] buf, int length)
    {
        for (var i = 0; i + 3 < length; i++)
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        return -1;
    }

    private static async Task RespondAsync(Stream stream, int code, string reason, CancellationToken cancel, string? text = null)
    {
        var body = text is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(text);
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(code.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
        // A 204 carries no body and, per RFC 9110, no Content-Length.
        if (code != 204)
            head.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (text is not null)
            head.Append("Content-Type: text/plain; charset=utf-8\r\n");
        head.Append("Connection: close\r\n\r\n");
        var bytes = Encoding.ASCII.GetBytes(head.ToString());
        await stream.WriteAsync(bytes, cancel).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, cancel).ConfigureAwait(false);
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var tcp in _listeners)
        {
            try { tcp.Stop(); } catch (SocketException) { }
        }
        _listeners.Clear();
        // _stop is not disposed: connections still finishing read its token.
    }
}

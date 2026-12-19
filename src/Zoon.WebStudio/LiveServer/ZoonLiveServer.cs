using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Zoon.WebStudio.LiveServer;

public sealed record WebConsoleEvent(string Level, string Message, DateTimeOffset Timestamp);

/// <summary>
/// Встроенный кроссплатформенный Live Server на .NET 10 (HTTP/1.1 + RFC 6455 WebSocket без прав администратора):
/// - раздаёт реальные файлы воркспейса или виртуальный превью-проект;
/// - инжектирует клиентский скрипт автоперезагрузки (WebSocket /__zoon/ws);
/// - перехватывает console.log / console.warn / console.error / window.onerror и доставляет их в консоль Zoon IDE.
/// </summary>
public sealed class ZoonLiveServer : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private const string InjectedClientScript = """
        <script data-zoon-live="1">
        (function() {
          function sendLog(level, args) {
            try {
              var msg = Array.prototype.map.call(args, function(a) {
                return typeof a === 'object' ? JSON.stringify(a) : String(a);
              }).join(' ');
              fetch('/__zoon/console', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ level: level, message: msg })
              }).catch(function(){});
            } catch(_) {}
          }
          ['log', 'warn', 'error'].forEach(function(lvl) {
            var orig = console[lvl];
            console[lvl] = function() { sendLog(lvl, arguments); if (orig) orig.apply(console, arguments); };
          });
          window.addEventListener('error', function(e) {
            sendLog('error', [e.message + ' (' + e.filename + ':' + e.lineno + ')']);
          });
          try {
            var ws = new WebSocket((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/__zoon/ws');
            ws.onmessage = function(ev) { if (ev.data === 'reload') location.reload(); };
          } catch(_) {}
        })();
        </script>
        """;

    private readonly ConcurrentDictionary<Guid, NetworkStream> _wsClients = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Func<string, (string ContentType, byte[] Body)?>? _virtualResolver;
    private string? _rootDirectory;
    private bool _disposed;

    public bool IsRunning => _listener is not null && !_disposed;
    public int Port { get; private set; }
    public string BaseUrl => IsRunning ? $"http://127.0.0.1:{Port}/" : string.Empty;

    public event Action<WebConsoleEvent>? ConsoleMessageReceived;
    public event Action<string>? RequestLogged;

    public void Start(
        string? rootDirectory,
        Func<string, (string ContentType, byte[] Body)?>? virtualResolver = null,
        int preferredPort = 0)
    {
        Stop();

        _rootDirectory = rootDirectory;
        _virtualResolver = virtualResolver;
        _cts = new CancellationTokenSource();

        _listener = new TcpListener(IPAddress.Loopback, preferredPort);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;

        foreach (var kv in _wsClients)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _wsClients.Clear();

        _cts?.Dispose();
        _cts = null;
    }

    public async Task BroadcastReloadAsync(CancellationToken cancellationToken = default)
    {
        var payload = "reload"u8.ToArray();
        var frame = new byte[2 + payload.Length];
        frame[0] = 0x81; // FIN + Text Frame
        frame[1] = (byte)payload.Length;
        Buffer.BlockCopy(payload, 0, frame, 2, payload.Length);

        foreach (var kv in _wsClients.ToArray())
        {
            try
            {
                await kv.Value.WriteAsync(frame, cancellationToken);
                await kv.Value.FlushAsync(cancellationToken);
            }
            catch
            {
                _wsClients.TryRemove(kv.Key, out _);
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var keepOpenForWs = false;
        try
        {
            var stream = client.GetStream();
            var rawHeader = await ReadHttpHeaderAsync(stream, ct);
            if (string.IsNullOrEmpty(rawHeader)) return;

            var lines = rawHeader.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;

            var reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2) return;

            var method = reqParts[0].ToUpperInvariant();
            var rawPath = reqParts[1].Split('?')[0];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
                }
            }

            // 1. WebSocket upgrade for /__zoon/ws (RFC 6455)
            if (rawPath.Equals("/__zoon/ws", StringComparison.OrdinalIgnoreCase) &&
                headers.TryGetValue("Sec-WebSocket-Key", out var wsKey))
            {
                await CompleteWebSocketHandshakeAsync(stream, wsKey, ct);
                keepOpenForWs = true;
                var clientId = Guid.NewGuid();
                _wsClients[clientId] = stream;
                await KeepWebSocketAliveAsync(clientId, stream, ct);
                return;
            }

            // 2. Console bridge POST /__zoon/console (supports both Content-Length and Transfer-Encoding: chunked)
            if (method == "POST" && rawPath.Equals("/__zoon/console", StringComparison.OrdinalIgnoreCase))
            {
                var bodyText = await ReadHttpRequestBodyAsync(stream, headers, ct);
                if (!string.IsNullOrWhiteSpace(bodyText))
                {
                    ParseConsoleBridgePayload(bodyText);
                }

                await WriteHttpResponseAsync(stream, "200 OK", "application/json", "{\"ok\":true}"u8.ToArray(), ct);
                return;
            }

            // 3. Health / API ping endpoint for .http client & diagnostics
            if (rawPath.Equals("/__zoon/health", StringComparison.OrdinalIgnoreCase))
            {
                var healthJson = JsonSerializer.Serialize(new
                {
                    server = "Zoon Live Server",
                    port = Port,
                    wsClients = _wsClients.Count,
                    timestamp = DateTimeOffset.UtcNow
                });
                await WriteHttpResponseAsync(stream, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(healthJson), ct);
                return;
            }

            // 4. Static or virtual file serving
            RequestLogged?.Invoke($"{method} {rawPath}");
            var resolved = ResolveResource(rawPath);
            if (resolved is null)
            {
                var notFound = Encoding.UTF8.GetBytes($"<h1>404 Not Found</h1><p>{WebUtility.HtmlEncode(rawPath)}</p>");
                await WriteHttpResponseAsync(stream, "404 Not Found", "text/html; charset=utf-8", notFound, ct);
                return;
            }

            var (contentType, body) = resolved.Value;
            if (contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
            {
                var html = Encoding.UTF8.GetString(body);
                html = html.Contains("</body>", StringComparison.OrdinalIgnoreCase)
                    ? html.Replace("</body>", InjectedClientScript + "\n</body>", StringComparison.OrdinalIgnoreCase)
                    : html + "\n" + InjectedClientScript;
                body = Encoding.UTF8.GetBytes(html);
            }

            await WriteHttpResponseAsync(stream, "200 OK", contentType, body, ct);
        }
        catch
        {
            // Client closed connection cleanly
        }
        finally
        {
            if (!keepOpenForWs)
            {
                client.Dispose();
            }
        }
    }

    private (string ContentType, byte[] Body)? ResolveResource(string requestPath)
    {
        var rel = Uri.UnescapeDataString(requestPath).TrimStart('/');
        if (string.IsNullOrEmpty(rel))
        {
            rel = "index.html";
        }

        // Prevent path traversal
        if (rel.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        if (_virtualResolver is not null)
        {
            var virt = _virtualResolver(rel);
            if (virt is not null) return virt;
        }

        if (!string.IsNullOrWhiteSpace(_rootDirectory) && Directory.Exists(_rootDirectory))
        {
            var full = Path.Combine(_rootDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
            {
                return (GetMimeType(full), File.ReadAllBytes(full));
            }
        }

        if (rel.Equals("index.html", StringComparison.OrdinalIgnoreCase))
        {
            const string defaultHtml = """
                <!DOCTYPE html>
                <html lang="en">
                <head>
                  <meta charset="UTF-8" />
                  <title>Zoon Live Preview</title>
                  <style>
                    body { margin: 0; font-family: Inter, system-ui, sans-serif; background: #0a0a0a; color: #e5e5e5; display: grid; place-items: center; min-height: 100vh; }
                    .card { background: rgba(255,255,255,0.06); border: 1px solid rgba(255,255,255,0.18); border-radius: 20px; padding: 28px 34px; max-width: 520px; }
                    h1 { margin: 0 0 8px; font-weight: 500; letter-spacing: 0.08em; font-size: 16px; }
                    p { margin: 0; color: #a3a3a3; line-height: 1.6; font-size: 13.5px; }
                  </style>
                </head>
                <body>
                  <div class="card">
                    <h1>ZOON LIVE SERVER</h1>
                    <p>Live reload (WebSocket) и перехват console.log активны. Откройте или создайте index.html в воркспейсе.</p>
                  </div>
                  <script>console.log('[zoon-preview] connected to Zoon Live Server');</script>
                </body>
                </html>
                """;
            return ("text/html; charset=utf-8", Encoding.UTF8.GetBytes(defaultHtml));
        }

        return null;
    }

    private void ParseConsoleBridgePayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var level = root.TryGetProperty("level", out var lp) ? lp.GetString() ?? "log" : "log";
            var msg = root.TryGetProperty("message", out var mp) ? mp.GetString() ?? string.Empty : string.Empty;
            ConsoleMessageReceived?.Invoke(new WebConsoleEvent(level, msg, DateTimeOffset.Now));
        }
        catch
        {
            // Ignore malformed bridge packet
        }
    }

    private static async Task CompleteWebSocketHandshakeAsync(NetworkStream stream, string key, CancellationToken ct)
    {
        var acceptHash = SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid));
        var acceptKey = Convert.ToBase64String(acceptHash);
        var resp = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {acceptKey}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
        await stream.FlushAsync(ct);
    }

    private async Task KeepWebSocketAliveAsync(Guid id, NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[256];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buf, ct);
                if (read <= 0) break;
            }
        }
        catch
        {
            // Disconnected
        }
        finally
        {
            _wsClients.TryRemove(id, out _);
            try { stream.Dispose(); } catch { }
        }
    }

    private static async Task<string> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buf = new byte[1];
        var tail = 0;

        while (ms.Length < 16384)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n <= 0) break;
            var b = buf[0];
            ms.WriteByte(b);
            tail = ((tail << 8) | b);
            if (tail == 0x0D0A0D0A) break;
        }

        return Encoding.ASCII.GetString(ms.ToArray());
    }

    private static async Task<string> ReadHttpRequestBodyAsync(NetworkStream stream, Dictionary<string, string> headers, CancellationToken ct)
    {
        if (headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            var body = new MemoryStream();
            while (body.Length < 65536)
            {
                var sizeLine = await ReadLineAsciiAsync(stream, ct);
                if (string.IsNullOrWhiteSpace(sizeLine)) break;
                var semi = sizeLine.IndexOf(';');
                var hexLen = semi >= 0 ? sizeLine[..semi].Trim() : sizeLine.Trim();
                if (!int.TryParse(hexLen, System.Globalization.NumberStyles.HexNumber, null, out var chunkLen) || chunkLen <= 0)
                {
                    break;
                }

                var chunk = new byte[chunkLen];
                await ReadExactAsync(stream, chunk, ct);
                body.Write(chunk, 0, chunk.Length);
                await ReadLineAsciiAsync(stream, ct); // trailing CRLF
            }

            return Encoding.UTF8.GetString(body.ToArray());
        }

        if (headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var contentLen) && contentLen > 0 && contentLen < 65536)
        {
            var bodyBuf = new byte[contentLen];
            await ReadExactAsync(stream, bodyBuf, ct);
            return Encoding.UTF8.GetString(bodyBuf);
        }

        return string.Empty;
    }

    private static async Task<string> ReadLineAsciiAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var b = new byte[1];
        while (sb.Length < 1024)
        {
            var n = await stream.ReadAsync(b, ct);
            if (n <= 0) break;
            if (b[0] == '\n') break;
            if (b[0] != '\r') sb.Append((char)b[0]);
        }
        return sb.ToString();
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (read <= 0) break;
            offset += read;
        }
    }

    private static async Task WriteHttpResponseAsync(NetworkStream stream, string status, string contentType, byte[] body, CancellationToken ct)
    {
        var header =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    public static string GetMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" or ".mjs" => "application/javascript; charset=utf-8",
        ".ts" or ".tsx" => "text/plain; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}

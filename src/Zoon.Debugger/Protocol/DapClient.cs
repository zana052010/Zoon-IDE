using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zoon.Debugger.Protocol;

/// <summary>
/// Полноценный клиент Debug Adapter Protocol (DAP) поверх Content-Length JSON:
/// поддерживает netcoredbg (C#), gdb -i=dap / lldb-dap (C/C++) и js-debug (Node/Web).
/// </summary>
public sealed class DapClient : IDisposable
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    private Process? _process;
    private int _seq;
    private bool _disposed;

    public bool IsConnected => _process is { HasExited: false } && !_disposed;

    public event Action<string, JsonElement?>? EventReceived;

    public async Task<bool> StartAsync(string executable, string arguments, string workingDir, CancellationToken cancellationToken = default)
    {
        try
        {
            _process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = arguments,
                    WorkingDirectory = Directory.Exists(workingDir) ? workingDir : Environment.CurrentDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            _process.Start();
            _process.BeginErrorReadLine();
            _ = Task.Run(() => ReadLoopAsync(_process.StandardOutput.BaseStream, _cts.Token));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            var resp = await SendRequestAsync("initialize", new
            {
                clientID = "zoon-ide",
                clientName = "Zoon IDE",
                adapterID = Path.GetFileNameWithoutExtension(executable),
                linesStartAt1 = true,
                columnsStartAt1 = true,
                pathFormat = "path",
                supportsMemoryReferences = true
            }, cts.Token);

            return resp is not null;
        }
        catch
        {
            Dispose();
            return false;
        }
    }

    public async Task<JsonElement?> SendRequestAsync(string command, object? arguments = null, CancellationToken cancellationToken = default)
    {
        if (_process is null || _process.HasExited)
        {
            throw new InvalidOperationException("DAP adapter process is not running.");
        }

        var seq = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(seq, out var removed))
            {
                removed.TrySetCanceled(cancellationToken);
            }
        });

        var msg = new JsonObject
        {
            ["seq"] = seq,
            ["type"] = "request",
            ["command"] = command
        };

        if (arguments is not null)
        {
            msg["arguments"] = JsonSerializer.SerializeToNode(arguments);
        }

        var bodyBytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {bodyBytes.Length}\r\n\r\n");

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var stream = _process.StandardInput.BaseStream;
            await stream.WriteAsync(headerBytes, cancellationToken);
            await stream.WriteAsync(bodyBytes, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }

        return await tcs.Task;
    }

    public Task<JsonElement?> SetBreakpointsAsync(string sourcePath, IEnumerable<int> lines, CancellationToken ct = default) =>
        SendRequestAsync("setBreakpoints", new
        {
            source = new { path = sourcePath },
            breakpoints = lines.Select(l => new { line = l }).ToArray()
        }, ct);

    public Task<JsonElement?> ConfigurationDoneAsync(CancellationToken ct = default) => SendRequestAsync("configurationDone", null, ct);
    public Task<JsonElement?> ContinueAsync(int threadId = 1, CancellationToken ct = default) => SendRequestAsync("continue", new { threadId }, ct);
    public Task<JsonElement?> StepOverAsync(int threadId = 1, CancellationToken ct = default) => SendRequestAsync("next", new { threadId }, ct);
    public Task<JsonElement?> StepIntoAsync(int threadId = 1, CancellationToken ct = default) => SendRequestAsync("stepIn", new { threadId }, ct);
    public Task<JsonElement?> StepOutAsync(int threadId = 1, CancellationToken ct = default) => SendRequestAsync("stepOut", new { threadId }, ct);
    public Task<JsonElement?> ReadMemoryAsync(string memoryReference, int count = 64, CancellationToken ct = default) =>
        SendRequestAsync("readMemory", new { memoryReference, count }, ct);

    private async Task ReadLoopAsync(Stream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var contentLength = await ReadContentLengthAsync(stream, ct);
                if (contentLength <= 0) break;

                var body = new byte[contentLength];
                var offset = 0;
                while (offset < contentLength)
                {
                    var n = await stream.ReadAsync(body.AsMemory(offset), ct);
                    if (n <= 0) return;
                    offset += n;
                }

                DispatchMessage(body);
            }
        }
        catch
        {
            // Adapter exited
        }
        finally
        {
            foreach (var kv in _pending) kv.Value.TrySetCanceled();
            _pending.Clear();
        }
    }

    private static async Task<int> ReadContentLengthAsync(Stream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        while (sb.Length < 4096)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n <= 0) return -1;
            sb.Append((char)buf[0]);
            if (sb.Length >= 4 && sb[^4] == '\r' && sb[^3] == '\n' && sb[^2] == '\r' && sb[^1] == '\n')
            {
                break;
            }
        }

        foreach (var line in sb.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(line["Content-Length:".Length..].Trim(), out var len))
            {
                return len;
            }
        }
        return -1;
    }

    private void DispatchMessage(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : null;

            if (type == "response" && root.TryGetProperty("request_seq", out var reqSeqProp))
            {
                var reqSeq = reqSeqProp.GetInt32();
                if (_pending.TryRemove(reqSeq, out var tcs))
                {
                    tcs.TrySetResult(root.Clone());
                }
            }
            else if (type == "event" && root.TryGetProperty("event", out var evProp))
            {
                var evName = evProp.GetString() ?? string.Empty;
                JsonElement? bodyEl = root.TryGetProperty("body", out var bp) ? bp.Clone() : null;
                EventReceived?.Invoke(evName, bodyEl);
            }
        }
        catch
        {
            // Ignore malformed DAP frames
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (_process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
        }
        _process?.Dispose();
        _writeLock.Dispose();
        _cts.Dispose();
    }
}

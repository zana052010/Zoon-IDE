using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zoon.Lsp.JsonRpc;

/// <summary>
/// Универсальный потоковый JSON-RPC 2.0 транспорт на базе System.IO.Pipelines и System.Text.Json
/// с заголовками Content-Length (RFC / LSP / DAP framing).
/// </summary>
public sealed class JsonRpcConnection : IDisposable
{
    private static readonly ReadOnlyMemory<byte> HeaderSeparator = "\r\n\r\n"u8.ToArray();

    private readonly PipeReader _reader;
    private readonly Stream _writeStream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly CancellationTokenSource _cts = new();

    private long _nextId;
    private Task? _readLoopTask;
    private bool _disposed;

    public event Action<string, JsonElement?>? NotificationReceived;
    public event Action<Exception>? TransportFaulted;

    public JsonRpcConnection(Stream inputStream, Stream outputStream)
    {
        _reader = PipeReader.Create(inputStream, new StreamPipeReaderOptions(leaveOpen: true));
        _writeStream = outputStream;
    }

    public void StartReading()
    {
        _readLoopTask ??= Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    public async Task<JsonElement?> SendRequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var removed))
            {
                removed.TrySetCanceled(cancellationToken);
            }
        });

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };

        if (parameters is not null)
        {
            payload["params"] = JsonSerializer.SerializeToNode(parameters, JsonOptions);
        }

        await WriteMessageAsync(payload, cancellationToken);
        return await tcs.Task;
    }

    public async Task SendNotificationAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var payload = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };

        if (parameters is not null)
        {
            payload["params"] = JsonSerializer.SerializeToNode(parameters, JsonOptions);
        }

        await WriteMessageAsync(payload, cancellationToken);
    }

    public static byte[] FrameJsonPayload(JsonNode payload)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {jsonBytes.Length}\r\n\r\n");
        var frame = new byte[headerBytes.Length + jsonBytes.Length];
        Buffer.BlockCopy(headerBytes, 0, frame, 0, headerBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, frame, headerBytes.Length, jsonBytes.Length);
        return frame;
    }

    private async Task WriteMessageAsync(JsonNode payload, CancellationToken cancellationToken)
    {
        var frame = FrameJsonPayload(payload);
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _writeStream.WriteAsync(frame, cancellationToken);
            await _writeStream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await _reader.ReadAsync(ct);
                var buffer = result.Buffer;

                while (TryReadFramedMessage(ref buffer, out var jsonBytes))
                {
                    DispatchMessage(jsonBytes);
                }

                _reader.AdvanceTo(buffer.Start, buffer.End);

                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
        catch (Exception ex)
        {
            TransportFaulted?.Invoke(ex);
        }
        finally
        {
            foreach (var kv in _pending)
            {
                kv.Value.TrySetCanceled();
            }
            _pending.Clear();
        }
    }

    private static bool TryReadFramedMessage(ref ReadOnlySequence<byte> buffer, out byte[] payload)
    {
        payload = [];
        var seqReader = new SequenceReader<byte>(buffer);
        if (!seqReader.TryReadTo(out ReadOnlySequence<byte> headerSeq, HeaderSeparator.Span, advancePastDelimiter: true))
        {
            return false;
        }

        var headerText = Encoding.ASCII.GetString(headerSeq.ToArray());
        var contentLength = ParseContentLength(headerText);
        if (contentLength <= 0)
        {
            buffer = buffer.Slice(seqReader.Position);
            return false;
        }

        if (seqReader.Remaining < contentLength)
        {
            return false;
        }

        var bodySeq = buffer.Slice(seqReader.Position, contentLength);
        payload = bodySeq.ToArray();
        buffer = buffer.Slice(bodySeq.End);
        return true;
    }

    private static int ParseContentLength(string headerText)
    {
        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "Content-Length:";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(line[prefix.Length..].Trim(), out var len))
                {
                    return len;
                }
            }
        }

        return -1;
    }

    private void DispatchMessage(byte[] jsonBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;

            if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
            {
                var id = idProp.GetInt64();
                if (_pending.TryRemove(id, out var tcs))
                {
                    if (root.TryGetProperty("error", out var errProp))
                    {
                        var msg = errProp.TryGetProperty("message", out var m) ? m.GetString() : "JSON-RPC error";
                        tcs.TrySetException(new InvalidOperationException(msg));
                    }
                    else if (root.TryGetProperty("result", out var resProp))
                    {
                        tcs.TrySetResult(resProp.Clone());
                    }
                    else
                    {
                        tcs.TrySetResult(null);
                    }
                }
                return;
            }

            if (root.TryGetProperty("method", out var methodProp))
            {
                var method = methodProp.GetString();
                if (!string.IsNullOrEmpty(method))
                {
                    JsonElement? paramClone = root.TryGetProperty("params", out var p) ? p.Clone() : null;
                    NotificationReceived?.Invoke(method, paramClone);
                }
            }
        }
        catch
        {
            // Ignore malformed JSON frames cleanly
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _reader.Complete(); } catch { }
        _writeLock.Dispose();
        _cts.Dispose();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}

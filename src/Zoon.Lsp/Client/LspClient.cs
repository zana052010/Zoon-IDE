using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Zoon.Lsp.JsonRpc;
using Zoon.Lsp.Protocol;
using Zoon.Sdk.Models;

namespace Zoon.Lsp.Client;

/// <summary>
/// Полноценный LSP-клиент для внешних языковых серверов (clangd, typescript-language-server,
/// vscode-html-language-server, vscode-css-language-server, vscode-json-language-server).
/// </summary>
public sealed class LspClient : IDisposable
{
    private readonly string _executable;
    private readonly string _arguments;
    private readonly string _workspaceRoot;
    private readonly ConcurrentDictionary<string, int> _documentVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<DiagnosticItem>> _latestDiagnostics = new(StringComparer.OrdinalIgnoreCase);

    private Process? _process;
    private JsonRpcConnection? _rpc;
    private bool _initialized;
    private bool _disposed;

    public string ServerName { get; }
    public bool IsRunning => _process is { HasExited: false } && _initialized && !_disposed;

    public event Action<string, IReadOnlyList<DiagnosticItem>>? DiagnosticsPublished;

    public LspClient(string serverName, string executable, string arguments, string workspaceRoot)
    {
        ServerName = serverName;
        _executable = executable;
        _arguments = arguments;
        _workspaceRoot = workspaceRoot;
    }

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning) return true;

        try
        {
            _process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = _executable,
                    Arguments = _arguments,
                    WorkingDirectory = Directory.Exists(_workspaceRoot) ? _workspaceRoot : Environment.CurrentDirectory,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            _process.Start();
            _process.BeginErrorReadLine();

            _rpc = new JsonRpcConnection(_process.StandardOutput.BaseStream, _process.StandardInput.BaseStream);
            _rpc.NotificationReceived += OnNotificationReceived;
            _rpc.StartReading();

            var rootUri = ToFileUri(_workspaceRoot);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));

            await _rpc.SendRequestAsync("initialize", new
            {
                processId = Environment.ProcessId,
                rootUri,
                clientInfo = new { name = "Zoon IDE", version = "1.0.0" },
                capabilities = new
                {
                    textDocument = new
                    {
                        completion = new { completionItem = new { snippetSupport = false } },
                        hover = new { contentFormat = new[] { "plaintext", "markdown" } },
                        publishDiagnostics = new { relatedInformation = false }
                    }
                }
            }, timeoutCts.Token);

            await _rpc.SendNotificationAsync("initialized", new { }, timeoutCts.Token);
            _initialized = true;
            return true;
        }
        catch
        {
            Dispose();
            return false;
        }
    }

    public async Task SyncDocumentAsync(string filePath, string languageId, string content, CancellationToken cancellationToken = default)
    {
        if (!IsRunning || _rpc is null) return;
        var uri = ToFileUri(filePath);

        if (_documentVersions.TryGetValue(uri, out var version))
        {
            var nextVer = version + 1;
            _documentVersions[uri] = nextVer;
            await _rpc.SendNotificationAsync("textDocument/didChange", new
            {
                textDocument = new { uri, version = nextVer },
                contentChanges = new[] { new { text = content } }
            }, cancellationToken);
        }
        else
        {
            _documentVersions[uri] = 1;
            await _rpc.SendNotificationAsync("textDocument/didOpen", new
            {
                textDocument = new { uri, languageId, version = 1, text = content }
            }, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<CompletionSuggestion>> RequestCompletionAsync(
        string filePath,
        LspPosition position,
        CancellationToken cancellationToken = default)
    {
        if (!IsRunning || _rpc is null) return [];

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(2));

        var result = await _rpc.SendRequestAsync("textDocument/completion", new
        {
            textDocument = new { uri = ToFileUri(filePath) },
            position = new { line = position.Line, character = position.Character }
        }, cts.Token);

        if (result is null) return [];

        var itemsEl = result.Value.ValueKind == JsonValueKind.Array
            ? result.Value
            : result.Value.TryGetProperty("items", out var nested) ? nested : default;

        if (itemsEl.ValueKind != JsonValueKind.Array) return [];

        var list = new List<CompletionSuggestion>();
        foreach (var item in itemsEl.EnumerateArray().Take(40))
        {
            var label = item.TryGetProperty("label", out var l) ? l.GetString() : null;
            if (string.IsNullOrWhiteSpace(label)) continue;

            var insert = item.TryGetProperty("insertText", out var ins) && !string.IsNullOrWhiteSpace(ins.GetString())
                ? ins.GetString()!
                : label;
            var detail = item.TryGetProperty("detail", out var det) ? det.GetString() ?? ServerName : ServerName;
            var kindNum = item.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.Number ? k.GetInt32() : 6;
            list.Add(new CompletionSuggestion(label, insert, MapLspKind(kindNum), detail));
        }

        return list;
    }

    public async Task<HoverResult?> RequestHoverAsync(
        string filePath,
        LspPosition position,
        CancellationToken cancellationToken = default)
    {
        if (!IsRunning || _rpc is null) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(2));

        var result = await _rpc.SendRequestAsync("textDocument/hover", new
        {
            textDocument = new { uri = ToFileUri(filePath) },
            position = new { line = position.Line, character = position.Character }
        }, cts.Token);

        if (result is null || result.Value.ValueKind != JsonValueKind.Object) return null;
        if (!result.Value.TryGetProperty("contents", out var contents)) return null;

        var text = ExtractHoverText(contents);
        if (string.IsNullOrWhiteSpace(text)) return null;

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var sig = lines.FirstOrDefault()?.Trim() ?? text;
        var doc = lines.Length > 1 ? string.Join('\n', lines.Skip(1)).Trim() : string.Empty;
        return new HoverResult(sig, doc, ServerName);
    }

    public async Task<DefinitionLocation?> RequestDefinitionAsync(
        string filePath,
        LspPosition position,
        CancellationToken cancellationToken = default)
    {
        if (!IsRunning || _rpc is null) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(2));

        var result = await _rpc.SendRequestAsync("textDocument/definition", new
        {
            textDocument = new { uri = ToFileUri(filePath) },
            position = new { line = position.Line, character = position.Character }
        }, cts.Token);

        if (result is null) return null;

        var loc = result.Value.ValueKind == JsonValueKind.Array && result.Value.GetArrayLength() > 0
            ? result.Value[0]
            : result.Value;

        if (loc.ValueKind != JsonValueKind.Object || !loc.TryGetProperty("uri", out var uriProp)) return null;

        var targetUri = uriProp.GetString();
        if (string.IsNullOrWhiteSpace(targetUri)) return null;

        var targetPath = FromFileUri(targetUri);
        var line = 1;
        var col = 1;
        if (loc.TryGetProperty("range", out var range) && range.TryGetProperty("start", out var start))
        {
            if (start.TryGetProperty("line", out var lp)) line = lp.GetInt32() + 1;
            if (start.TryGetProperty("character", out var cp)) col = cp.GetInt32() + 1;
        }

        return new DefinitionLocation(targetPath, line, col, Path.GetFileName(targetPath));
    }

    public IReadOnlyList<DiagnosticItem> GetLatestDiagnostics(string filePath)
    {
        return _latestDiagnostics.TryGetValue(ToFileUri(filePath), out var list) ? list : [];
    }

    private void OnNotificationReceived(string method, JsonElement? parameters)
    {
        if (!method.Equals("textDocument/publishDiagnostics", StringComparison.Ordinal) ||
            parameters is null ||
            parameters.Value.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var root = parameters.Value;
        if (!root.TryGetProperty("uri", out var uriProp) ||
            !root.TryGetProperty("diagnostics", out var diagsProp) ||
            diagsProp.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var uri = uriProp.GetString() ?? string.Empty;
        var filePath = FromFileUri(uri);
        var list = new List<DiagnosticItem>();

        foreach (var d in diagsProp.EnumerateArray())
        {
            var msg = d.TryGetProperty("message", out var mp) ? mp.GetString() ?? string.Empty : string.Empty;
            var code = d.TryGetProperty("code", out var cp) ? cp.ToString() : "LSP";
            var sevNum = d.TryGetProperty("severity", out var sp) && sp.ValueKind == JsonValueKind.Number ? sp.GetInt32() : 1;
            var line = 1;
            var col = 1;
            if (d.TryGetProperty("range", out var range) && range.TryGetProperty("start", out var start))
            {
                if (start.TryGetProperty("line", out var lp)) line = lp.GetInt32() + 1;
                if (start.TryGetProperty("character", out var chp)) col = chp.GetInt32() + 1;
            }

            var severity = sevNum switch
            {
                1 => DiagnosticSeverity.Error,
                2 => DiagnosticSeverity.Warning,
                _ => DiagnosticSeverity.Info
            };

            list.Add(new DiagnosticItem(filePath, line, col, severity, code, msg, ServerName));
        }

        _latestDiagnostics[uri] = list;
        DiagnosticsPublished?.Invoke(filePath, list);
    }

    public static string ToFileUri(string path)
    {
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return path;
        return new Uri(Path.GetFullPath(path)).AbsoluteUri;
    }

    public static string FromFileUri(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            return parsed.LocalPath;
        }
        return uri;
    }

    private static CompletionKind MapLspKind(int lspKind) => lspKind switch
    {
        2 or 3 or 4 => CompletionKind.Method,
        5 or 9 or 10 => CompletionKind.Property,
        7 or 8 or 22 => CompletionKind.Class,
        14 => CompletionKind.Keyword,
        15 => CompletionKind.Snippet,
        _ => CompletionKind.Variable
    };

    private static string ExtractHoverText(JsonElement contents)
    {
        if (contents.ValueKind == JsonValueKind.String) return contents.GetString() ?? string.Empty;
        if (contents.ValueKind == JsonValueKind.Object && contents.TryGetProperty("value", out var val))
        {
            return val.GetString() ?? string.Empty;
        }
        if (contents.ValueKind == JsonValueKind.Array)
        {
            return string.Join('\n', contents.EnumerateArray().Select(ExtractHoverText));
        }
        return string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _initialized = false;
        _rpc?.Dispose();
        if (_process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
        }
        _process?.Dispose();
    }
}

using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Zoon.WebStudio.Http;

public sealed record ParsedHttpRequest(
    string Name,
    string Method,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    string? Body);

public sealed record HttpExecutionResponse(
    bool Success,
    int StatusCode,
    string ReasonPhrase,
    TimeSpan Elapsed,
    IReadOnlyDictionary<string, string> Headers,
    string FormattedBody,
    string? ErrorMessage = null);

/// <summary>
/// Встроенный REST / HTTP-клиент для .http файлов (поддерживает @переменные, ### разделители,
/// произвольные заголовки, JSON-тело и форматирование ответа).
/// </summary>
public sealed class HttpRestClientService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static IReadOnlyList<ParsedHttpRequest> ParseHttpFile(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];

        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var requests = new List<ParsedHttpRequest>();

        var blocks = new List<(string? Title, List<string> Lines)> { (null, []) };
        foreach (var rawLine in content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("###", StringComparison.Ordinal))
            {
                var title = trimmed[3..].Trim();
                blocks.Add((string.IsNullOrEmpty(title) ? null : title, []));
                continue;
            }
            blocks[^1].Lines.Add(rawLine);
        }

        var idx = 0;
        foreach (var (blockTitle, lines) in blocks)
        {
            string? method = null;
            string? url = null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var bodyLines = new List<string>();
            var inBody = false;

            foreach (var rawLine in lines)
            {
                var trimmed = rawLine.Trim();

                if (!inBody && trimmed.StartsWith('@'))
                {
                    var eq = trimmed.IndexOf('=');
                    if (eq > 1)
                    {
                        variables[trimmed[1..eq].Trim()] = trimmed[(eq + 1)..].Trim();
                    }
                    continue;
                }

                if (!inBody && (trimmed.StartsWith('#') || trimmed.StartsWith("//", StringComparison.Ordinal)))
                {
                    continue;
                }

                if (method is null)
                {
                    if (string.IsNullOrEmpty(trimmed)) continue;
                    var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        method = parts[0].ToUpperInvariant();
                        url = SubstituteVariables(parts[1], variables);
                    }
                    continue;
                }

                if (!inBody && string.IsNullOrEmpty(trimmed))
                {
                    inBody = true;
                    continue;
                }

                if (!inBody)
                {
                    var colon = rawLine.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[rawLine[..colon].Trim()] = SubstituteVariables(rawLine[(colon + 1)..].Trim(), variables);
                    }
                }
                else
                {
                    bodyLines.Add(SubstituteVariables(rawLine, variables));
                }
            }

            if (method is not null && !string.IsNullOrWhiteSpace(url))
            {
                idx++;
                var body = bodyLines.Count > 0 ? string.Join('\n', bodyLines).Trim() : null;
                var name = !string.IsNullOrEmpty(blockTitle) ? blockTitle : $"#{idx} {method} {url}";
                requests.Add(new ParsedHttpRequest(name, method, url, headers, body));
            }
        }

        return requests;
    }

    public async Task<HttpExecutionResponse> ExecuteAsync(ParsedHttpRequest request, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var msg = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);

            string? contentType = null;
            foreach (var (k, v) in request.Headers)
            {
                if (k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = v;
                }
                else
                {
                    msg.Headers.TryAddWithoutValidation(k, v);
                }
            }

            if (!string.IsNullOrEmpty(request.Body))
            {
                msg.Content = new StringContent(request.Body, Encoding.UTF8, contentType ?? "application/json");
            }

            using var resp = await Client.SendAsync(msg, cancellationToken);
            var rawBody = await resp.Content.ReadAsStringAsync(cancellationToken);
            var formatted = TryFormatJson(rawBody);

            var respHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in resp.Headers) respHeaders[h.Key] = string.Join(", ", h.Value);
            foreach (var h in resp.Content.Headers) respHeaders[h.Key] = string.Join(", ", h.Value);

            return new HttpExecutionResponse(
                resp.IsSuccessStatusCode,
                (int)resp.StatusCode,
                resp.ReasonPhrase ?? string.Empty,
                sw.Elapsed,
                respHeaders,
                formatted);
        }
        catch (Exception ex)
        {
            return new HttpExecutionResponse(false, 0, "Error", sw.Elapsed, new Dictionary<string, string>(), string.Empty, ex.Message);
        }
    }

    private static string SubstituteVariables(string text, Dictionary<string, string> variables)
    {
        foreach (var (k, v) in variables)
        {
            text = text.Replace($"{{{{{k}}}}}", v, StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }

    private static string TryFormatJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return raw;
        }
    }
}

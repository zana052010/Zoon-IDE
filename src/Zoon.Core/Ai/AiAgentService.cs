using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Zoon.Core.Settings;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Core.Ai;

public sealed record ExtractedCodePatch(string Language, string Code);

public sealed record AiConnectionTestResult(
    bool Success,
    string ProviderName,
    int StatusCode,
    long LatencyMs,
    int DiscoveredModelCount,
    string Message);

public sealed record AiModelDiscoveryResult(
    bool Success,
    IReadOnlyList<string> Models,
    string Message);

public sealed record AiRequestConfig(
    AiProviderDefinition Provider,
    string Endpoint,
    string Model,
    string? ApiKey,
    string? ExtraSetting,
    double Temperature,
    int MaxTokens,
    string? CustomSystemPrompt);

public static partial class AiCodePatchExtractor
{
    [GeneratedRegex(@"```(?<lang>[A-Za-z0-9_+#.-]*)\s*\r?\n(?<code>[\s\S]*?)```", RegexOptions.Compiled)]
    private static partial Regex FencedCodeRegex();

    public static ExtractedCodePatch? ExtractPrimaryCodeBlock(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var m = FencedCodeRegex().Match(markdown);
        if (!m.Success) return null;

        var lang = m.Groups["lang"].Value.Trim();
        var code = m.Groups["code"].Value.TrimEnd('\r', '\n');
        return string.IsNullOrWhiteSpace(code) ? null : new ExtractedCodePatch(lang, code);
    }

    public static string ApplyPatchToDocument(string existingContent, ExtractedCodePatch patch)
    {
        if (string.IsNullOrWhiteSpace(existingContent))
        {
            return patch.Code;
        }

        var trimmed = patch.Code.TrimStart();
        var isFullFile = trimmed.StartsWith("using ", StringComparison.Ordinal) ||
                         trimmed.StartsWith("import ", StringComparison.Ordinal) ||
                         trimmed.StartsWith("#include", StringComparison.Ordinal) ||
                         trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.StartsWith("export ", StringComparison.Ordinal) ||
                         trimmed.StartsWith("namespace ", StringComparison.Ordinal);

        return isFullFile
            ? patch.Code
            : existingContent.TrimEnd() + "\n\n" + patch.Code + "\n";
    }
}

/// <summary>
/// Универсальный движок AI Agent для Zoon IDE:
/// - 28 встроенных AI/LLM API на 7 нативных протоколах (OpenAI Chat Completions SSE, Anthropic Messages SSE,
///   Google Gemini SSE, Ollama NDJSON, Azure OpenAI, Cohere v2, Yandex Foundation Models) + произвольный Custom API;
/// - Реальный потоковый вывод токенов (SSE / NDJSON) с отменой генерации;
/// - Автообнаружение доступных моделей (/v1/models, /api/tags, Gemini /models, Anthropic /v1/models);
/// - Тестирование подключения API с замером задержки и диагностикой HTTP-кодов.
/// </summary>
public sealed class AiAgentService : IAiProvider
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromMinutes(3) };

    private readonly SettingsService _settingsService;
    private readonly HttpClient _http;

    public AiAgentService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        _http = SharedHttp;
    }

    public AiAgentService(SettingsService settingsService, HttpMessageHandler customHandler)
    {
        _settingsService = settingsService;
        _http = new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public string Name
    {
        get
        {
            var cfg = ResolveActiveConfig();
            return $"{cfg.Provider.DisplayName} ({cfg.Model})";
        }
    }

    public bool IsConnected => true;

    public AiRequestConfig ResolveActiveConfig()
    {
        var s = _settingsService.Current;
        var provider = AiProviderCatalog.Resolve(s.AiProvider);
        var profile = s.AiProfiles is not null && s.AiProfiles.TryGetValue(provider.Id, out var saved)
            ? saved
            : null;

        var endpoint = !string.IsNullOrWhiteSpace(profile?.Endpoint)
            ? profile.Endpoint.Trim()
            : (!string.IsNullOrWhiteSpace(s.AiEndpoint) ? s.AiEndpoint.Trim() : provider.DefaultEndpoint);

        var model = !string.IsNullOrWhiteSpace(profile?.Model)
            ? profile.Model.Trim()
            : (!string.IsNullOrWhiteSpace(s.AiModel) ? s.AiModel.Trim() : provider.DefaultModel);

        var rawKey = !string.IsNullOrWhiteSpace(profile?.ApiKey) ? profile.ApiKey : s.AiApiKey;
        var effectiveKey = AiProviderCatalog.ResolveEffectiveApiKey(provider, rawKey);

        var extra = profile?.ExtraSetting ?? provider.ExtraFieldDefault;
        var temp = Math.Clamp(profile?.Temperature ?? s.AiTemperature, 0.0, 2.0);
        var maxTok = Math.Clamp(profile?.MaxTokens ?? s.AiMaxTokens, 64, 65536);

        return new AiRequestConfig(
            provider,
            endpoint,
            model,
            effectiveKey,
            extra,
            temp,
            maxTok,
            s.AiSystemPrompt);
    }

    public async IAsyncEnumerable<string> StreamCompletionAsync(
        IReadOnlyList<AiChatMessage> history,
        string? activeFileName,
        string? activeFileContent,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var config = ResolveActiveConfig();
        var systemPrompt = BuildSystemPrompt(config.CustomSystemPrompt, activeFileName, activeFileContent);
        await foreach (var chunk in StreamTurnInternalAsync(
            config,
            systemPrompt,
            history,
            activeFileName,
            allowOfflinePatchFallback: true,
            cancellationToken))
        {
            yield return chunk;
        }
    }

    /// <summary>
    /// Выполняет один шаг автономного цикла AI-агента с полным Cline XML System Prompt и историей tool_result
    /// через любой из 28+ настроенных API провайдеров (7 нативных протоколов, SSE/NDJSON стриминг).
    /// </summary>
    public async IAsyncEnumerable<string> StreamAgentTurnAsync(
        string agentSystemPrompt,
        IReadOnlyList<AiChatMessage> messages,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var config = ResolveActiveConfig();
        await foreach (var chunk in StreamTurnInternalAsync(
            config,
            agentSystemPrompt,
            messages,
            activeFileName: null,
            allowOfflinePatchFallback: false,
            cancellationToken))
        {
            yield return chunk;
        }
    }

    private async IAsyncEnumerable<string> StreamTurnInternalAsync(
        AiRequestConfig config,
        string systemPrompt,
        IReadOnlyList<AiChatMessage> history,
        string? activeFileName,
        bool allowOfflinePatchFallback,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var lastUserPrompt = history.LastOrDefault(m => m.Role == "user")?.Content ?? string.Empty;

        // If cloud API explicitly requires a key and none is configured (UI or OS env var)
        if (config.Provider.RequiresApiKey && string.IsNullOrWhiteSpace(config.ApiKey))
        {
            var envHint = !string.IsNullOrWhiteSpace(config.Provider.EnvVarName)
                ? $" или переменную окружения `{config.Provider.EnvVarName}`"
                : string.Empty;
            var msg = $"Для **{config.Provider.DisplayName}** требуется API-ключ. Укажите его в Settings → AI API{envHint}.";

            if (!allowOfflinePatchFallback)
            {
                yield return $"<attempt_completion><result>{msg}</result></attempt_completion>";
                yield break;
            }

            var fallback = BuildContextualFallback(lastUserPrompt, activeFileName, msg);
            await foreach (var w in StreamTextSmoothlyAsync(fallback, cancellationToken))
            {
                yield return w;
            }
            yield break;
        }

        using var req = BuildChatRequest(config, systemPrompt, history);

        HttpResponseMessage? resp = null;
        string? transportError = null;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var isLocal = config.Provider.Category == AiProviderCategory.LocalSelfHosted;
            connectCts.CancelAfter(isLocal ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(90));

            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            yield break;
        }
        catch (Exception ex)
        {
            transportError = ex.Message;
        }

        if (resp is null)
        {
            var isLocal = config.Provider.Category == AiProviderCategory.LocalSelfHosted;
            var note = isLocal
                ? $"Локальный сервер **{config.Provider.DisplayName}** ({config.Endpoint}) не отвечает. Запустите его или выберите облачный API в настройках."
                : $"Ошибка соединения с **{config.Provider.DisplayName}** ({config.Endpoint}): {transportError}";

            if (!allowOfflinePatchFallback)
            {
                yield return $"<attempt_completion><result>{note}</result></attempt_completion>";
                yield break;
            }

            var fallback = BuildContextualFallback(lastUserPrompt, activeFileName, note);
            await foreach (var w in StreamTextSmoothlyAsync(fallback, cancellationToken))
            {
                yield return w;
            }
            yield break;
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await SafeReadBodyAsync(resp, cancellationToken);
                var cleanErr = ExtractApiErrorMessage(errBody);
                yield return $"[{config.Provider.DisplayName} · HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}]\n{cleanErr}";
                yield break;
            }

            var streamedAny = false;
            await foreach (var chunk in ParseResponseStreamAsync(config.Provider.Protocol, resp, cancellationToken))
            {
                if (!string.IsNullOrEmpty(chunk))
                {
                    streamedAny = true;
                    yield return chunk;
                }
            }

            if (!streamedAny)
            {
                yield return $"[{config.Provider.DisplayName}] Сервер вернул пустой ответ для модели `{config.Model}`.";
            }
        }
    }

    /// <summary>
    /// Загружает актуальный список доступных моделей напрямую из API выбранного провайдера.
    /// </summary>
    public async Task<AiModelDiscoveryResult> FetchModelsAsync(
        AiRequestConfig? overrideConfig = null,
        CancellationToken cancellationToken = default)
    {
        var config = overrideConfig ?? ResolveActiveConfig();
        if (config.Provider.RequiresApiKey && string.IsNullOrWhiteSpace(config.ApiKey))
        {
            return new AiModelDiscoveryResult(
                false,
                config.Provider.CuratedModels,
                $"Укажите API-ключ для {config.Provider.DisplayName}, чтобы загрузить модели с сервера.");
        }

        var url = BuildModelsUrl(config);
        if (string.IsNullOrWhiteSpace(url))
        {
            return new AiModelDiscoveryResult(
                true,
                config.Provider.CuratedModels,
                $"Показан встроенный список моделей {config.Provider.DisplayName} ({config.Provider.CuratedModels.Count}).");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyAuthAndCustomHeaders(req, config);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var resp = await _http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);

            if (!resp.IsSuccessStatusCode)
            {
                var err = ExtractApiErrorMessage(body);
                return new AiModelDiscoveryResult(
                    false,
                    config.Provider.CuratedModels,
                    $"HTTP {(int)resp.StatusCode}: {err}");
            }

            var discovered = ParseModelsList(config.Provider.Protocol, body);
            if (discovered.Count == 0)
            {
                return new AiModelDiscoveryResult(
                    true,
                    config.Provider.CuratedModels,
                    "Сервер ответил, но список моделей пуст — оставлены рекомендуемые модели.");
            }

            return new AiModelDiscoveryResult(
                true,
                discovered,
                $"Загружено моделей с {config.Provider.DisplayName}: {discovered.Count}");
        }
        catch (Exception ex)
        {
            return new AiModelDiscoveryResult(
                false,
                config.Provider.CuratedModels,
                $"Не удалось загрузить модели: {ex.Message}");
        }
    }

    /// <summary>
    /// Проверяет подключение, авторизацию и задержку (latency ms) к выбранному AI API.
    /// </summary>
    public async Task<AiConnectionTestResult> TestConnectionAsync(
        AiRequestConfig? overrideConfig = null,
        CancellationToken cancellationToken = default)
    {
        var config = overrideConfig ?? ResolveActiveConfig();
        var sw = Stopwatch.StartNew();

        if (config.Provider.RequiresApiKey && string.IsNullOrWhiteSpace(config.ApiKey))
        {
            return new AiConnectionTestResult(
                false,
                config.Provider.DisplayName,
                0,
                0,
                0,
                $"Не указан API-ключ (или {config.Provider.EnvVarName})");
        }

        var modelsUrl = BuildModelsUrl(config);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            if (!string.IsNullOrWhiteSpace(modelsUrl))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
                ApplyAuthAndCustomHeaders(req, config);

                using var resp = await _http.SendAsync(req, cts.Token);
                sw.Stop();
                var body = await resp.Content.ReadAsStringAsync(cts.Token);

                if (resp.IsSuccessStatusCode)
                {
                    var models = ParseModelsList(config.Provider.Protocol, body);
                    return new AiConnectionTestResult(
                        true,
                        config.Provider.DisplayName,
                        (int)resp.StatusCode,
                        sw.ElapsedMilliseconds,
                        models.Count,
                        $"Подключено ({sw.ElapsedMilliseconds} мс · моделей: {models.Count})");
                }

                return new AiConnectionTestResult(
                    false,
                    config.Provider.DisplayName,
                    (int)resp.StatusCode,
                    sw.ElapsedMilliseconds,
                    0,
                    $"HTTP {(int)resp.StatusCode}: {ExtractApiErrorMessage(body)}");
            }

            // Fallback live ping for protocols without a /models list endpoint (Azure / Yandex)
            using var pingReq = BuildChatRequest(
                config with { MaxTokens = 16 },
                "Reply with OK.",
                [new AiChatMessage("ping", "user", "ping", DateTimeOffset.UtcNow)]);

            using var pingResp = await _http.SendAsync(pingReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            sw.Stop();

            if (pingResp.IsSuccessStatusCode)
            {
                return new AiConnectionTestResult(
                    true,
                    config.Provider.DisplayName,
                    (int)pingResp.StatusCode,
                    sw.ElapsedMilliseconds,
                    config.Provider.CuratedModels.Count,
                    $"Подключено ({sw.ElapsedMilliseconds} мс · {config.Model})");
            }

            var errText = await SafeReadBodyAsync(pingResp, cts.Token);
            return new AiConnectionTestResult(
                false,
                config.Provider.DisplayName,
                (int)pingResp.StatusCode,
                sw.ElapsedMilliseconds,
                0,
                $"HTTP {(int)pingResp.StatusCode}: {ExtractApiErrorMessage(errText)}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiConnectionTestResult(
                false,
                config.Provider.DisplayName,
                0,
                sw.ElapsedMilliseconds,
                0,
                $"Нет связи: {ex.Message}");
        }
    }

    // ==================== PROTOCOL REQUEST BUILDERS (ALL 7 PROTOCOLS) ====================

    public static HttpRequestMessage BuildChatRequest(
        AiRequestConfig config,
        string systemPrompt,
        IReadOnlyList<AiChatMessage> history)
    {
        var recent = history
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .TakeLast(14)
            .ToList();

        var endpoint = config.Endpoint.TrimEnd('/');
        string url;
        string jsonPayload;

        switch (config.Provider.Protocol)
        {
            case AiProtocolKind.AnthropicMessages:
            {
                url = endpoint.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
                    ? endpoint
                    : $"{endpoint}/messages";

                var anthMessages = NormalizeAlternatingMessages(recent)
                    .Select(m => new { role = m.Role == "assistant" ? "assistant" : "user", content = m.Content })
                    .ToList();

                jsonPayload = JsonSerializer.Serialize(new
                {
                    model = config.Model,
                    max_tokens = config.MaxTokens,
                    temperature = config.Temperature,
                    stream = true,
                    system = systemPrompt,
                    messages = anthMessages
                });
                break;
            }

            case AiProtocolKind.GoogleGemini:
            {
                var modelPath = config.Model.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
                    ? config.Model
                    : $"models/{config.Model}";
                url = $"{endpoint}/{modelPath}:streamGenerateContent?alt=sse";

                var geminiContents = recent.Select(m => new
                {
                    role = m.Role == "assistant" ? "model" : "user",
                    parts = new[] { new { text = m.Content } }
                }).ToList();

                jsonPayload = JsonSerializer.Serialize(new
                {
                    systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
                    contents = geminiContents,
                    generationConfig = new
                    {
                        temperature = config.Temperature,
                        maxOutputTokens = config.MaxTokens
                    }
                });
                break;
            }

            case AiProtocolKind.OllamaNative:
            {
                url = endpoint.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)
                    ? endpoint
                    : $"{endpoint}/api/chat";

                var ollamaMessages = new List<object> { new { role = "system", content = systemPrompt } };
                ollamaMessages.AddRange(recent.Select(m => new { role = m.Role, content = m.Content }));

                jsonPayload = JsonSerializer.Serialize(new
                {
                    model = config.Model,
                    stream = true,
                    options = new
                    {
                        temperature = config.Temperature,
                        num_predict = config.MaxTokens
                    },
                    messages = ollamaMessages
                });
                break;
            }

            case AiProtocolKind.AzureOpenAi:
            {
                var apiVersion = string.IsNullOrWhiteSpace(config.ExtraSetting) ? "2024-10-21" : config.ExtraSetting.Trim();
                url = endpoint.Contains("/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? endpoint
                    : $"{endpoint}/openai/deployments/{Uri.EscapeDataString(config.Model)}/chat/completions?api-version={Uri.EscapeDataString(apiVersion)}";

                var azMessages = new List<object> { new { role = "system", content = systemPrompt } };
                azMessages.AddRange(recent.Select(m => new { role = m.Role, content = m.Content }));

                jsonPayload = JsonSerializer.Serialize(new
                {
                    stream = true,
                    temperature = config.Temperature,
                    max_tokens = config.MaxTokens,
                    messages = azMessages
                });
                break;
            }

            case AiProtocolKind.CohereV2:
            {
                url = endpoint.EndsWith("/chat", StringComparison.OrdinalIgnoreCase)
                    ? endpoint
                    : $"{endpoint}/chat";

                var cohereMessages = new List<object> { new { role = "system", content = systemPrompt } };
                cohereMessages.AddRange(recent.Select(m => new { role = m.Role, content = m.Content }));

                jsonPayload = JsonSerializer.Serialize(new
                {
                    model = config.Model,
                    stream = true,
                    temperature = config.Temperature,
                    max_tokens = config.MaxTokens,
                    messages = cohereMessages
                });
                break;
            }

            case AiProtocolKind.YandexFoundationModels:
            {
                url = endpoint;
                var folderId = config.ExtraSetting?.Trim() ?? string.Empty;
                var modelUri = config.Model.StartsWith("gpt://", StringComparison.OrdinalIgnoreCase)
                    ? config.Model
                    : $"gpt://{folderId}/{config.Model}";

                var yMessages = new List<object> { new { role = "system", text = systemPrompt } };
                yMessages.AddRange(recent.Select(m => new { role = m.Role == "assistant" ? "assistant" : "user", text = m.Content }));

                jsonPayload = JsonSerializer.Serialize(new
                {
                    modelUri,
                    completionOptions = new
                    {
                        stream = true,
                        temperature = config.Temperature,
                        maxTokens = config.MaxTokens.ToString()
                    },
                    messages = yMessages
                });
                break;
            }

            default: // OpenAiChatCompletions (OpenAI, DeepSeek, OpenRouter, Groq, xAI, Mistral, Perplexity, Together, Fireworks, GitHub, Qwen, LM Studio, vLLM, Custom...)
            {
                url = endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? endpoint
                    : $"{endpoint}/chat/completions";

                var isOpenAiReasoning =
                    config.Provider.Id.Equals("openai", StringComparison.OrdinalIgnoreCase) &&
                    (config.Model.StartsWith("o1", StringComparison.OrdinalIgnoreCase) ||
                     config.Model.StartsWith("o3", StringComparison.OrdinalIgnoreCase) ||
                     config.Model.StartsWith("o4", StringComparison.OrdinalIgnoreCase));

                var oaiMessages = new List<object>
                {
                    new { role = isOpenAiReasoning ? "developer" : "system", content = systemPrompt }
                };
                oaiMessages.AddRange(recent.Select(m => new { role = m.Role, content = m.Content }));

                if (isOpenAiReasoning)
                {
                    jsonPayload = JsonSerializer.Serialize(new
                    {
                        model = config.Model,
                        stream = true,
                        max_completion_tokens = config.MaxTokens,
                        messages = oaiMessages
                    });
                }
                else
                {
                    jsonPayload = JsonSerializer.Serialize(new
                    {
                        model = config.Model,
                        stream = true,
                        temperature = config.Temperature,
                        max_tokens = config.MaxTokens,
                        messages = oaiMessages
                    });
                }
                break;
            }
        }

        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };

        ApplyAuthAndCustomHeaders(req, config);
        return req;
    }

    private static string? BuildModelsUrl(AiRequestConfig config)
    {
        var endpoint = config.Endpoint.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(endpoint)) return null;

        return config.Provider.Protocol switch
        {
            AiProtocolKind.OllamaNative => $"{StripSuffix(endpoint, "/api/chat")}/api/tags",
            AiProtocolKind.AnthropicMessages => $"{StripSuffix(endpoint, "/messages")}/models",
            AiProtocolKind.GoogleGemini => $"{endpoint}/models",
            AiProtocolKind.CohereV2 => "https://api.cohere.com/v1/models?endpoint=chat&page_size=50",
            AiProtocolKind.AzureOpenAi => null,
            AiProtocolKind.YandexFoundationModels => null,
            _ => $"{StripSuffix(endpoint, "/chat/completions")}/models"
        };
    }

    private static void ApplyAuthAndCustomHeaders(HttpRequestMessage req, AiRequestConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
        {
            switch (config.Provider.Protocol)
            {
                case AiProtocolKind.AnthropicMessages:
                    req.Headers.TryAddWithoutValidation("x-api-key", config.ApiKey);
                    req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                    break;

                case AiProtocolKind.GoogleGemini:
                    req.Headers.TryAddWithoutValidation("x-goog-api-key", config.ApiKey);
                    break;

                case AiProtocolKind.AzureOpenAi:
                    req.Headers.TryAddWithoutValidation("api-key", config.ApiKey);
                    break;

                case AiProtocolKind.YandexFoundationModels:
                    req.Headers.TryAddWithoutValidation("Authorization", $"Api-Key {config.ApiKey}");
                    if (!string.IsNullOrWhiteSpace(config.ExtraSetting))
                    {
                        req.Headers.TryAddWithoutValidation("x-folder-id", config.ExtraSetting.Trim());
                    }
                    break;

                default:
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
                    break;
            }
        }
        else if (config.Provider.Protocol == AiProtocolKind.AnthropicMessages)
        {
            req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        }

        if (config.Provider.StaticHeaders is not null)
        {
            foreach (var (k, v) in config.Provider.StaticHeaders)
            {
                req.Headers.TryAddWithoutValidation(k, v);
            }
        }

        // Custom JSON headers for Custom OpenAI-Compatible API (e.g. {"X-Gateway-Key":"..."})
        if (config.Provider.Category == AiProviderCategory.Custom &&
            !string.IsNullOrWhiteSpace(config.ExtraSetting) &&
            config.ExtraSetting.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(config.ExtraSetting);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            req.Headers.TryAddWithoutValidation(prop.Name, val);
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed custom headers JSON
            }
        }
    }

    // ==================== STREAMING PARSERS (SSE & NDJSON & JSON FALLBACK) ====================

    private static async IAsyncEnumerable<string> ParseResponseStreamAsync(
        AiProtocolKind protocol,
        HttpResponseMessage resp,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

        // If server returned a single non-streaming JSON body (some proxies ignore stream:true), parse it directly
        if (mediaType.Contains("application/json", StringComparison.OrdinalIgnoreCase) &&
            protocol != AiProtocolKind.OllamaNative &&
            protocol != AiProtocolKind.YandexFoundationModels)
        {
            var rawJson = await resp.Content.ReadAsStringAsync(ct);
            var extracted = ExtractNonStreamingText(protocol, rawJson);
            if (!string.IsNullOrEmpty(extracted))
            {
                yield return extracted;
            }
            yield break;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var yandexPrevLen = 0;

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(':') || trimmed.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (protocol is AiProtocolKind.OllamaNative or AiProtocolKind.YandexFoundationModels)
            {
                if (!trimmed.StartsWith('{')) continue;

                string? chunk = null;
                var shouldStop = false;
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;

                    if (protocol == AiProtocolKind.OllamaNative)
                    {
                        if (root.TryGetProperty("message", out var msg) &&
                            msg.TryGetProperty("content", out var c))
                        {
                            chunk = c.GetString();
                        }
                        if (root.TryGetProperty("done", out var doneEl) && doneEl.ValueKind == JsonValueKind.True)
                        {
                            shouldStop = true;
                        }
                    }
                    else
                    {
                        // Yandex Foundation Models streams cumulative text in result.alternatives[0].message.text
                        if (root.TryGetProperty("result", out var res) &&
                            res.TryGetProperty("alternatives", out var alts) &&
                            alts.ValueKind == JsonValueKind.Array &&
                            alts.GetArrayLength() > 0 &&
                            alts[0].TryGetProperty("message", out var yMsg) &&
                            yMsg.TryGetProperty("text", out var yTxt))
                        {
                            var full = yTxt.GetString() ?? string.Empty;
                            if (full.Length > yandexPrevLen)
                            {
                                chunk = full[yandexPrevLen..];
                                yandexPrevLen = full.Length;
                            }
                        }
                    }
                }
                catch
                {
                    // Skip partial NDJSON line
                }

                if (!string.IsNullOrEmpty(chunk))
                {
                    yield return chunk;
                }
                if (shouldStop)
                {
                    yield break;
                }
                continue;
            }

            // SSE protocols: OpenAI, Anthropic, Gemini, Azure OpenAI, Cohere v2
            string jsonData;
            if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                jsonData = trimmed[5..].Trim();
            }
            else if (trimmed.StartsWith('{'))
            {
                // Non-SSE raw JSON line fallback
                jsonData = trimmed;
            }
            else
            {
                continue;
            }

            if (jsonData.Equals("[DONE]", StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }

            var delta = ExtractSseChunk(protocol, jsonData);
            if (!string.IsNullOrEmpty(delta))
            {
                yield return delta;
            }
        }
    }

    public static string? ExtractSseChunk(AiProtocolKind protocol, string jsonData)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonData);
            var root = doc.RootElement;

            switch (protocol)
            {
                case AiProtocolKind.AnthropicMessages:
                    if (root.TryGetProperty("type", out var aType) &&
                        aType.GetString() == "content_block_delta" &&
                        root.TryGetProperty("delta", out var aDelta) &&
                        aDelta.TryGetProperty("text", out var aText))
                    {
                        return aText.GetString();
                    }
                    return null;

                case AiProtocolKind.GoogleGemini:
                    if (root.TryGetProperty("candidates", out var cands) &&
                        cands.ValueKind == JsonValueKind.Array &&
                        cands.GetArrayLength() > 0 &&
                        cands[0].TryGetProperty("content", out var gContent) &&
                        gContent.TryGetProperty("parts", out var gParts) &&
                        gParts.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (var part in gParts.EnumerateArray())
                        {
                            if (part.TryGetProperty("text", out var pText))
                            {
                                sb.Append(pText.GetString());
                            }
                        }
                        return sb.Length > 0 ? sb.ToString() : null;
                    }
                    return null;

                case AiProtocolKind.CohereV2:
                    if (root.TryGetProperty("type", out var cType) &&
                        cType.GetString() == "content-delta" &&
                        root.TryGetProperty("delta", out var cDelta) &&
                        cDelta.TryGetProperty("message", out var cMsg) &&
                        cMsg.TryGetProperty("content", out var cCont) &&
                        cCont.TryGetProperty("text", out var cTxt))
                    {
                        return cTxt.GetString();
                    }
                    return null;

                default: // OpenAI & Azure OpenAI SSE
                    if (root.TryGetProperty("choices", out var choices) &&
                        choices.ValueKind == JsonValueKind.Array &&
                        choices.GetArrayLength() > 0)
                    {
                        var choice0 = choices[0];
                        if (choice0.TryGetProperty("delta", out var delta))
                        {
                            if (delta.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
                            {
                                return contentEl.GetString();
                            }
                        }
                        else if (choice0.TryGetProperty("message", out var msgEl) &&
                                 msgEl.TryGetProperty("content", out var msgContent) &&
                                 msgContent.ValueKind == JsonValueKind.String)
                        {
                            return msgContent.GetString();
                        }
                    }
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtractNonStreamingText(AiProtocolKind protocol, string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            return protocol switch
            {
                AiProtocolKind.AnthropicMessages => root.TryGetProperty("content", out var ac) && ac.ValueKind == JsonValueKind.Array
                    ? string.Concat(ac.EnumerateArray().Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : string.Empty))
                    : null,
                AiProtocolKind.GoogleGemini => ExtractSseChunk(AiProtocolKind.GoogleGemini, rawJson),
                AiProtocolKind.CohereV2 => root.TryGetProperty("message", out var cm) &&
                                           cm.TryGetProperty("content", out var cc) && cc.ValueKind == JsonValueKind.Array
                    ? string.Concat(cc.EnumerateArray().Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : string.Empty))
                    : null,
                AiProtocolKind.OllamaNative => root.TryGetProperty("message", out var om) && om.TryGetProperty("content", out var oc)
                    ? oc.GetString()
                    : null,
                _ => ExtractSseChunk(AiProtocolKind.OpenAiChatCompletions, rawJson)
            };
        }
        catch
        {
            return null;
        }
    }

    public static IReadOnlyList<string> ParseModelsList(AiProtocolKind protocol, string rawJson)
    {
        var models = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            if (protocol == AiProtocolKind.OllamaNative)
            {
                if (root.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.TryGetProperty("name", out var n) && !string.IsNullOrWhiteSpace(n.GetString()))
                        {
                            models.Add(n.GetString()!);
                        }
                    }
                }
            }
            else if (protocol == AiProtocolKind.GoogleGemini)
            {
                if (root.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        var supportsGen = !m.TryGetProperty("supportedGenerationMethods", out var meths) ||
                                          (meths.ValueKind == JsonValueKind.Array &&
                                           meths.EnumerateArray().Any(x => x.GetString() == "generateContent"));
                        if (!supportsGen) continue;

                        if (m.TryGetProperty("name", out var n) && !string.IsNullOrWhiteSpace(n.GetString()))
                        {
                            var id = n.GetString()!;
                            if (id.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) id = id[7..];
                            models.Add(id);
                        }
                    }
                }
            }
            else if (protocol == AiProtocolKind.CohereV2)
            {
                if (root.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.TryGetProperty("name", out var n) && !string.IsNullOrWhiteSpace(n.GetString()))
                        {
                            models.Add(n.GetString()!);
                        }
                    }
                }
            }
            else
            {
                // OpenAI / Anthropic / OpenRouter / Groq / DeepSeek / LM Studio / vLLM / Custom
                var arr = root.ValueKind == JsonValueKind.Array
                    ? root
                    : root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Array
                        ? dataProp
                        : default;

                if (arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.TryGetProperty("id", out var idProp) && !string.IsNullOrWhiteSpace(idProp.GetString()))
                        {
                            models.Add(idProp.GetString()!);
                        }
                    }
                }
            }
        }
        catch
        {
            // Return whatever was parsed cleanly
        }

        return models
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();
    }

    // ==================== HELPERS ====================

    private static string BuildSystemPrompt(string? customSystemPrompt, string? activeFileName, string? activeFileContent)
    {
        var basePrompt = string.IsNullOrWhiteSpace(customSystemPrompt)
            ? "You are Zoon AI Agent inside Zoon IDE (C#, C++, C, Full Web). Answer concisely in the user's language and place code edits inside fenced markdown blocks."
            : customSystemPrompt.Trim();

        var sb = new StringBuilder(basePrompt);
        if (!string.IsNullOrWhiteSpace(activeFileName))
        {
            sb.Append($"\nActive file: {activeFileName}");
        }

        if (!string.IsNullOrWhiteSpace(activeFileContent))
        {
            var snippet = activeFileContent.Length > 4000 ? activeFileContent[..4000] : activeFileContent;
            sb.Append($"\nActive file content:\n```\n{snippet}\n```");
        }

        return sb.ToString();
    }

    private static List<AiChatMessage> NormalizeAlternatingMessages(List<AiChatMessage> messages)
    {
        var normalized = new List<AiChatMessage>();
        foreach (var msg in messages)
        {
            var role = msg.Role == "assistant" ? "assistant" : "user";
            if (normalized.Count == 0 && role != "user")
            {
                continue;
            }

            if (normalized.Count > 0 && normalized[^1].Role == role)
            {
                var prev = normalized[^1];
                normalized[^1] = prev with { Content = prev.Content + "\n\n" + msg.Content };
            }
            else
            {
                normalized.Add(msg with { Role = role });
            }
        }

        return normalized;
    }

    private static string StripSuffix(string url, string suffix) =>
        url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? url[..^suffix.Length].TrimEnd('/')
            : url;

    private static async Task<string> SafeReadBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ExtractApiErrorMessage(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return "Пустой ответ об ошибке от сервера.";
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? rawBody;
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                {
                    return msg.GetString() ?? rawBody;
                }
            }
            if (root.TryGetProperty("message", out var topMsg) && topMsg.ValueKind == JsonValueKind.String)
            {
                return topMsg.GetString() ?? rawBody;
            }
        }
        catch
        {
            // Fall back to trimmed raw text
        }

        return rawBody.Length > 260 ? rawBody[..260] + "..." : rawBody;
    }

    private static async IAsyncEnumerable<string> StreamTextSmoothlyAsync(
        string text,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var word in text.Split(' '))
        {
            ct.ThrowIfCancellationRequested();
            yield return word + " ";
            await Task.Delay(8, ct);
        }
    }

    private static string BuildContextualFallback(string prompt, string? activeFileName, string connectionNote)
    {
        var ext = Path.GetExtension(activeFileName ?? string.Empty).ToLowerInvariant();
        var langTag = ext switch
        {
            ".cs" => "csharp",
            ".cpp" or ".cc" => "cpp",
            ".c" => "c",
            ".css" or ".scss" => "css",
            ".html" => "html",
            _ => "ts"
        };

        var snippet = ext switch
        {
            ".cs" => "// Zoon AI Patch\npublic static string ZoonAiHelper() => \"Ready\";",
            ".cpp" or ".c" => "// Zoon AI Patch\ninline const char* zoon_ai_status() { return \"ready\"; }",
            ".css" or ".scss" => "/* Zoon AI Patch */\n.zoon-glass-accent {\n  border: 1px solid rgba(255, 255, 255, 0.24);\n}",
            _ => $"// Zoon AI Patch for {activeFileName ?? "workspace"}\nexport async function* streamTokens(query: string) {{\n  yield `Processed: ${{query}}`;\n}}"
        };

        return $"{connectionNote}\n\nОфлайн-заготовка для {activeFileName ?? "активного файла"} по запросу «{prompt.Trim()}»:\n```{langTag}\n{snippet}\n```";
    }
}

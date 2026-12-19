using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using Zoon.Core.Ai;
using Zoon.Core.Settings;
using Zoon.Sdk.Models;

namespace Zoon.Tests;

public sealed class AiMultiApiProviderTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastRequestBody = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return await responder(request);
        }
    }

    private static SettingsService CreateIsolatedSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"zoon-ai-test-{Guid.NewGuid():N}");
        return new SettingsService(dir);
    }

    private static HttpResponseMessage SseResponse(string sseBody) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
    };

    private static HttpResponseMessage JsonResponse(string jsonBody, HttpStatusCode code = HttpStatusCode.OK) => new(code)
    {
        Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
    };

    [Fact]
    public void AiProviderCatalog_Contains28BuiltInApis_AcrossAll7Protocols_AndResolvesAliases()
    {
        Assert.True(AiProviderCatalog.All.Count >= 28);
        Assert.Equal(AiProviderCatalog.All.Count, AiProviderCatalog.All.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        Assert.Equal("anthropic", AiProviderCatalog.Resolve("Claude").Id);
        Assert.Equal(AiProtocolKind.AnthropicMessages, AiProviderCatalog.Resolve("anthropic").Protocol);

        Assert.Equal("gemini", AiProviderCatalog.Resolve("Gemini").Id);
        Assert.Equal(AiProtocolKind.GoogleGemini, AiProviderCatalog.Resolve("gemini").Protocol);

        Assert.Equal("deepseek", AiProviderCatalog.Resolve("DeepSeek").Id);
        Assert.Equal("openrouter", AiProviderCatalog.Resolve("OpenRouter").Id);
        Assert.Equal("xai", AiProviderCatalog.Resolve("Grok").Id);
        Assert.Equal("ollama", AiProviderCatalog.Resolve("Ollama").Id);
        Assert.Equal("azure", AiProviderCatalog.Resolve("Azure OpenAI").Id);
        Assert.Equal("cohere", AiProviderCatalog.Resolve("cohere").Id);
        Assert.Equal("yandex", AiProviderCatalog.Resolve("YandexGPT").Id);
        Assert.Equal("custom", AiProviderCatalog.Resolve("MyOwnGateway").Id);
    }

    [Fact]
    public async Task OpenAiCompatible_OpenRouter_ReasoningModel_AndCustomHeaders_StreamSseCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = CreateIsolatedSettings();

        // 1. OpenRouter SSE streaming + HTTP-Referer & X-Title headers
        var handler = new StubHttpHandler(_ => Task.FromResult(SseResponse(
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hello \"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"OpenRouter!\"}}]}\n\n" +
            "data: [DONE]\n\n")));

        var svc = new AiAgentService(settings, handler);
        settings.Current.AiProvider = "openrouter";
        var profile = settings.Current.GetOrCreateAiProfile("openrouter", "https://openrouter.ai/api/v1", "anthropic/claude-sonnet-4");
        profile.ApiKey = "sk-or-test-key";

        var chunks = new List<string>();
        await foreach (var c in svc.StreamCompletionAsync([new AiChatMessage("1", "user", "hi", DateTimeOffset.UtcNow)], "App.tsx", "const x = 1;", ct))
        {
            chunks.Add(c);
        }

        Assert.Equal("Hello OpenRouter!", string.Concat(chunks));
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization!.Scheme);
        Assert.Equal("sk-or-test-key", handler.LastRequest.Headers.Authorization.Parameter);
        Assert.True(handler.LastRequest.Headers.Contains("HTTP-Referer"));
        Assert.True(handler.LastRequest.Headers.Contains("X-Title"));

        // 2. OpenAI reasoning model (o3-mini) uses max_completion_tokens & developer role
        settings.Current.AiProvider = "openai";
        var oaiProfile = settings.Current.GetOrCreateAiProfile("openai", "https://api.openai.com/v1", "o3-mini");
        oaiProfile.ApiKey = "sk-openai-test";

        await foreach (var _ in svc.StreamCompletionAsync([new AiChatMessage("2", "user", "solve", DateTimeOffset.UtcNow)], null, null, ct)) { }

        Assert.NotNull(handler.LastRequestBody);
        Assert.Contains("\"max_completion_tokens\"", handler.LastRequestBody);
        Assert.Contains("\"role\":\"developer\"", handler.LastRequestBody);
        Assert.DoesNotContain("\"temperature\"", handler.LastRequestBody);

        // 3. Custom OpenAI-Compatible API injects custom JSON headers
        settings.Current.AiProvider = "custom";
        var customProfile = settings.Current.GetOrCreateAiProfile("custom", "https://proxy.corp.local/v1", "my-coder");
        customProfile.ApiKey = "corp-secret";
        customProfile.ExtraSetting = "{\"X-Corp-Tenant\":\"zoon-dev\"}";

        await foreach (var _ in svc.StreamCompletionAsync([new AiChatMessage("3", "user", "ping", DateTimeOffset.UtcNow)], null, null, ct)) { }

        Assert.True(handler.LastRequest!.Headers.TryGetValues("X-Corp-Tenant", out var tenantVals));
        Assert.Equal("zoon-dev", tenantVals!.Single());
    }

    [Fact]
    public async Task AnthropicClaude_StreamsNativeMessagesSse_AndDiscoversModels()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = CreateIsolatedSettings();
        settings.Current.AiProvider = "anthropic";
        var profile = settings.Current.GetOrCreateAiProfile("anthropic", "https://api.anthropic.com/v1", "claude-sonnet-4-20250514");
        profile.ApiKey = "sk-ant-test";

        var handler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(JsonResponse("{\"data\":[{\"id\":\"claude-sonnet-4-20250514\"},{\"id\":\"claude-3-5-haiku-20241022\"}]}"));
            }

            return Task.FromResult(SseResponse(
                "event: content_block_delta\n" +
                "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Claude \"}}\n\n" +
                "event: content_block_delta\n" +
                "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"ready!\"}}\n\n"));
        });

        var svc = new AiAgentService(settings, handler);

        var sb = new StringBuilder();
        await foreach (var chunk in svc.StreamCompletionAsync([new AiChatMessage("1", "user", "hello", DateTimeOffset.UtcNow)], "Program.cs", null, ct))
        {
            sb.Append(chunk);
        }

        Assert.Equal("Claude ready!", sb.ToString());
        Assert.Equal("https://api.anthropic.com/v1/messages", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("sk-ant-test", handler.LastRequest.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.LastRequest.Headers.GetValues("anthropic-version").Single());

        var models = await svc.FetchModelsAsync(cancellationToken: ct);
        Assert.True(models.Success);
        Assert.Contains("claude-sonnet-4-20250514", models.Models);
        Assert.Contains("claude-3-5-haiku-20241022", models.Models);
    }

    [Fact]
    public async Task GoogleGemini_StreamsNativeSse_WithHeaderKey_AndDiscoversGenerateContentModels()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = CreateIsolatedSettings();
        settings.Current.AiProvider = "gemini";
        var profile = settings.Current.GetOrCreateAiProfile("gemini", "https://generativelanguage.googleapis.com/v1beta", "gemini-2.5-pro");
        profile.ApiKey = "AIza-test-key";

        var handler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return Task.FromResult(JsonResponse(
                    "{\"models\":[{\"name\":\"models/gemini-2.5-pro\",\"supportedGenerationMethods\":[\"generateContent\"]},{\"name\":\"models/embedding-001\",\"supportedGenerationMethods\":[\"embedContent\"]}]}"));
            }

            return Task.FromResult(SseResponse(
                "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Gemini \"}]}}]}\n\n" +
                "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"2.5 Pro\"}]}}]}\n\n"));
        });

        var svc = new AiAgentService(settings, handler);

        var sb = new StringBuilder();
        await foreach (var chunk in svc.StreamCompletionAsync([new AiChatMessage("1", "user", "hello", DateTimeOffset.UtcNow)], null, null, ct))
        {
            sb.Append(chunk);
        }

        Assert.Equal("Gemini 2.5 Pro", sb.ToString());
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-2.5-pro:streamGenerateContent?alt=sse", handler.LastRequest!.RequestUri!.ToString());
        Assert.DoesNotContain("AIza-test-key", handler.LastRequest.RequestUri!.ToString()); // Key stays safely in header!
        Assert.Equal("AIza-test-key", handler.LastRequest.Headers.GetValues("x-goog-api-key").Single());

        var models = await svc.FetchModelsAsync(cancellationToken: ct);
        Assert.True(models.Success);
        Assert.Contains("gemini-2.5-pro", models.Models);
        Assert.DoesNotContain("embedding-001", models.Models);
    }

    [Fact]
    public async Task Ollama_Azure_Cohere_AndYandex_AllProtocolsStreamAndDiscoverCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Ollama Native NDJSON + /api/tags discovery
        var ollamaSettings = CreateIsolatedSettings();
        ollamaSettings.Current.AiProvider = "ollama";
        var ollamaHandler = new StubHttpHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
                return Task.FromResult(JsonResponse("{\"models\":[{\"name\":\"qwen2.5-coder:14b\"},{\"name\":\"deepseek-r1:14b\"}]}"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"message\":{\"content\":\"Local \"},\"done\":false}\n" +
                    "{\"message\":{\"content\":\"Ollama\"},\"done\":true}\n",
                    Encoding.UTF8, "application/x-ndjson")
            });
        });
        var ollamaSvc = new AiAgentService(ollamaSettings, ollamaHandler);
        var ollamaOut = new StringBuilder();
        await foreach (var c in ollamaSvc.StreamCompletionAsync([new AiChatMessage("1", "user", "hi", DateTimeOffset.UtcNow)], null, null, ct)) ollamaOut.Append(c);
        Assert.Equal("Local Ollama", ollamaOut.ToString());
        var ollamaModels = await ollamaSvc.FetchModelsAsync(cancellationToken: ct);
        Assert.Contains("qwen2.5-coder:14b", ollamaModels.Models);

        // 2. Azure OpenAI (deployment URL + api-key header + SSE)
        var azureSettings = CreateIsolatedSettings();
        azureSettings.Current.AiProvider = "azure";
        var azProf = azureSettings.Current.GetOrCreateAiProfile("azure", "https://my-corp.openai.azure.com", "gpt4o-deploy", "2024-10-21");
        azProf.ApiKey = "az-secret-key";
        var azHandler = new StubHttpHandler(_ => Task.FromResult(SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"Azure OK\"}}]}\n\ndata: [DONE]\n\n")));
        var azSvc = new AiAgentService(azureSettings, azHandler);
        var azOut = new StringBuilder();
        await foreach (var c in azSvc.StreamCompletionAsync([new AiChatMessage("1", "user", "hi", DateTimeOffset.UtcNow)], null, null, ct)) azOut.Append(c);
        Assert.Equal("Azure OK", azOut.ToString());
        Assert.Equal("https://my-corp.openai.azure.com/openai/deployments/gpt4o-deploy/chat/completions?api-version=2024-10-21", azHandler.LastRequest!.RequestUri!.ToString());
        Assert.Equal("az-secret-key", azHandler.LastRequest.Headers.GetValues("api-key").Single());

        // 3. Cohere v2 SSE
        var cohereSettings = CreateIsolatedSettings();
        cohereSettings.Current.AiProvider = "cohere";
        var coProf = cohereSettings.Current.GetOrCreateAiProfile("cohere", "https://api.cohere.com/v2", "command-a-03-2025");
        coProf.ApiKey = "cohere-key";
        var coHandler = new StubHttpHandler(_ => Task.FromResult(SseResponse("data: {\"type\":\"content-delta\",\"delta\":{\"message\":{\"content\":{\"text\":\"Cohere v2 OK\"}}}}\n\n")));
        var coSvc = new AiAgentService(cohereSettings, coHandler);
        var coOut = new StringBuilder();
        await foreach (var c in coSvc.StreamCompletionAsync([new AiChatMessage("1", "user", "hi", DateTimeOffset.UtcNow)], null, null, ct)) coOut.Append(c);
        Assert.Equal("Cohere v2 OK", coOut.ToString());

        // 4. Yandex Foundation Models (cumulative NDJSON delta + Api-Key + x-folder-id)
        var ySettings = CreateIsolatedSettings();
        ySettings.Current.AiProvider = "yandex";
        var yProf = ySettings.Current.GetOrCreateAiProfile("yandex", "https://llm.api.cloud.yandex.net/foundationModels/v1/completion", "yandexgpt/latest", "b1g-folder-123");
        yProf.ApiKey = "AQVN-yandex-key";
        var yHandler = new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"result\":{\"alternatives\":[{\"message\":{\"text\":\"Привет\"}}]}}\n" +
                "{\"result\":{\"alternatives\":[{\"message\":{\"text\":\"Привет, Zoon!\"}}]}}\n",
                Encoding.UTF8, "application/x-ndjson")
        }));
        var ySvc = new AiAgentService(ySettings, yHandler);
        var yOut = new StringBuilder();
        await foreach (var c in ySvc.StreamCompletionAsync([new AiChatMessage("1", "user", "hi", DateTimeOffset.UtcNow)], null, null, ct)) yOut.Append(c);
        Assert.Equal("Привет, Zoon!", yOut.ToString());
        Assert.Equal("b1g-folder-123", yHandler.LastRequest!.Headers.GetValues("x-folder-id").Single());
        Assert.Contains("gpt://b1g-folder-123/yandexgpt/latest", yHandler.LastRequestBody);
    }

    [Fact]
    public async Task AiAgentService_ReportsRealHttpErrors_AndTestsConnectionLatency()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = CreateIsolatedSettings();
        settings.Current.AiProvider = "deepseek";
        var profile = settings.Current.GetOrCreateAiProfile("deepseek", "https://api.deepseek.com/v1", "deepseek-chat");
        profile.ApiKey = "sk-bad-key";

        var errorHandler = new StubHttpHandler(_ => Task.FromResult(
            JsonResponse("{\"error\":{\"message\":\"Authentication Fails: invalid api key\"}}", HttpStatusCode.Unauthorized)));
        var svc = new AiAgentService(settings, errorHandler);

        var outText = new StringBuilder();
        await foreach (var c in svc.StreamCompletionAsync([new AiChatMessage("1", "user", "hi", DateTimeOffset.UtcNow)], null, null, ct))
        {
            outText.Append(c);
        }

        Assert.Contains("401", outText.ToString());
        Assert.Contains("invalid api key", outText.ToString(), StringComparison.OrdinalIgnoreCase);

        var failedTest = await svc.TestConnectionAsync(cancellationToken: ct);
        Assert.False(failedTest.Success);
        Assert.Equal(401, failedTest.StatusCode);

        var okHandler = new StubHttpHandler(_ => Task.FromResult(
            JsonResponse("{\"data\":[{\"id\":\"deepseek-chat\"},{\"id\":\"deepseek-reasoner\"}]}")));
        var okSvc = new AiAgentService(settings, okHandler);
        var okTest = await okSvc.TestConnectionAsync(cancellationToken: ct);
        Assert.True(okTest.Success);
        Assert.Equal(2, okTest.DiscoveredModelCount);
    }
}

namespace Zoon.Core.Ai;

public enum AiProtocolKind
{
    OpenAiChatCompletions = 0,
    AnthropicMessages = 1,
    GoogleGemini = 2,
    OllamaNative = 3,
    AzureOpenAi = 4,
    CohereV2 = 5,
    YandexFoundationModels = 6
}

public enum AiProviderCategory
{
    CloudFlagship = 0,
    AggregatorAndFast = 1,
    LocalSelfHosted = 2,
    RegionalAndEnterprise = 3,
    Custom = 4
}

public sealed record AiProviderDefinition(
    string Id,
    string DisplayName,
    AiProtocolKind Protocol,
    AiProviderCategory Category,
    string DefaultEndpoint,
    string DefaultModel,
    IReadOnlyList<string> CuratedModels,
    bool RequiresApiKey,
    string? EnvVarName,
    string Description,
    string? ExtraFieldLabel = null,
    string? ExtraFieldDefault = null,
    IReadOnlyDictionary<string, string>? StaticHeaders = null)
{
    public string CategoryLabel => Category switch
    {
        AiProviderCategory.CloudFlagship => "Облачные",
        AiProviderCategory.AggregatorAndFast => "Агрегаторы / Fast",
        AiProviderCategory.LocalSelfHosted => "Локальные",
        AiProviderCategory.RegionalAndEnterprise => "Enterprise / Регион",
        _ => "Свой API"
    };

    public string ProtocolLabel => Protocol switch
    {
        AiProtocolKind.OpenAiChatCompletions => "OpenAI API",
        AiProtocolKind.AnthropicMessages => "Anthropic Messages",
        AiProtocolKind.GoogleGemini => "Google Gemini",
        AiProtocolKind.OllamaNative => "Ollama Native",
        AiProtocolKind.AzureOpenAi => "Azure OpenAI",
        AiProtocolKind.CohereV2 => "Cohere v2",
        AiProtocolKind.YandexFoundationModels => "Yandex Foundation",
        _ => "HTTP API"
    };

    public override string ToString() => DisplayName;
}

/// <summary>
/// Полный реестр встроенных AI / LLM API-провайдеров Zoon IDE (27 готовых API на 7 нативных протоколах + произвольный Custom Endpoint).
/// </summary>
public static class AiProviderCatalog
{
    public static IReadOnlyList<AiProviderDefinition> All { get; } =
    [
        // ==================== 1. CLOUD FLAGSHIP APIs ====================
        new(
            Id: "openai",
            DisplayName: "OpenAI",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://api.openai.com/v1",
            DefaultModel: "gpt-4.1",
            CuratedModels: ["gpt-4.1", "gpt-4.1-mini", "gpt-4.1-nano", "gpt-4o", "o4-mini", "o3-mini"],
            RequiresApiKey: true,
            EnvVarName: "OPENAI_API_KEY",
            Description: "Официальный OpenAI Chat Completions API (GPT-4.1, GPT-4o, o3/o4-mini)"),

        new(
            Id: "anthropic",
            DisplayName: "Anthropic (Claude)",
            Protocol: AiProtocolKind.AnthropicMessages,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://api.anthropic.com/v1",
            DefaultModel: "claude-sonnet-4-20250514",
            CuratedModels: ["claude-sonnet-4-20250514", "claude-opus-4-20250514", "claude-3-7-sonnet-20250219", "claude-3-5-haiku-20241022"],
            RequiresApiKey: true,
            EnvVarName: "ANTHROPIC_API_KEY",
            Description: "Нативный Anthropic Messages API (Claude 4 Sonnet/Opus, 3.7 Sonnet, Haiku)"),

        new(
            Id: "gemini",
            DisplayName: "Google Gemini",
            Protocol: AiProtocolKind.GoogleGemini,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://generativelanguage.googleapis.com/v1beta",
            DefaultModel: "gemini-2.5-flash",
            CuratedModels: ["gemini-2.5-pro", "gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-2.0-flash"],
            RequiresApiKey: true,
            EnvVarName: "GEMINI_API_KEY",
            Description: "Нативный Google Gemini API с SSE-стримингом и systemInstruction"),

        new(
            Id: "deepseek",
            DisplayName: "DeepSeek",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://api.deepseek.com/v1",
            DefaultModel: "deepseek-chat",
            CuratedModels: ["deepseek-chat", "deepseek-reasoner"],
            RequiresApiKey: true,
            EnvVarName: "DEEPSEEK_API_KEY",
            Description: "DeepSeek V3 (deepseek-chat) и R1 (deepseek-reasoner) с потоковым мышлением"),

        new(
            Id: "xai",
            DisplayName: "xAI (Grok)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://api.x.ai/v1",
            DefaultModel: "grok-3",
            CuratedModels: ["grok-3", "grok-3-mini", "grok-2-1212"],
            RequiresApiKey: true,
            EnvVarName: "XAI_API_KEY",
            Description: "Официальный xAI API для семейства моделей Grok"),

        new(
            Id: "mistral",
            DisplayName: "Mistral AI",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://api.mistral.ai/v1",
            DefaultModel: "codestral-latest",
            CuratedModels: ["codestral-latest", "devstral-small-2505", "mistral-large-latest", "mistral-small-latest"],
            RequiresApiKey: true,
            EnvVarName: "MISTRAL_API_KEY",
            Description: "Mistral AI Platform (Codestral, Devstral, Mistral Large)"),

        new(
            Id: "codestral",
            DisplayName: "Codestral (Dedicated)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://codestral.mistral.ai/v1",
            DefaultModel: "codestral-latest",
            CuratedModels: ["codestral-latest"],
            RequiresApiKey: true,
            EnvVarName: "CODESTRAL_API_KEY",
            Description: "Выделенный высокоскоростной кодовый эндпоинт Mistral Codestral"),

        new(
            Id: "cohere",
            DisplayName: "Cohere",
            Protocol: AiProtocolKind.CohereV2,
            Category: AiProviderCategory.CloudFlagship,
            DefaultEndpoint: "https://api.cohere.com/v2",
            DefaultModel: "command-a-03-2025",
            CuratedModels: ["command-a-03-2025", "command-r-plus-08-2024", "command-r-08-2024"],
            RequiresApiKey: true,
            EnvVarName: "COHERE_API_KEY",
            Description: "Нативный Cohere Chat v2 API (Command A, Command R+)"),

        // ==================== 2. AGGREGATORS & ULTRA-FAST INFERENCE ====================
        new(
            Id: "openrouter",
            DisplayName: "OpenRouter (300+ моделей)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://openrouter.ai/api/v1",
            DefaultModel: "anthropic/claude-sonnet-4",
            CuratedModels:
            [
                "anthropic/claude-sonnet-4",
                "openai/gpt-4.1",
                "google/gemini-2.5-pro",
                "deepseek/deepseek-r1",
                "deepseek/deepseek-chat-v3-0324:free",
                "qwen/qwen-2.5-coder-32b-instruct"
            ],
            RequiresApiKey: true,
            EnvVarName: "OPENROUTER_API_KEY",
            Description: "Единый ключ доступа к 300+ моделям (Claude, GPT, Gemini, DeepSeek, Qwen, бесплатные :free)",
            StaticHeaders: new Dictionary<string, string>
            {
                ["HTTP-Referer"] = "https://zoon-ide.local",
                ["X-Title"] = "Zoon IDE"
            }),

        new(
            Id: "groq",
            DisplayName: "Groq (LPU Fast)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://api.groq.com/openai/v1",
            DefaultModel: "llama-3.3-70b-versatile",
            CuratedModels: ["llama-3.3-70b-versatile", "qwen-qwq-32b", "deepseek-r1-distill-llama-70b", "llama-3.1-8b-instant"],
            RequiresApiKey: true,
            EnvVarName: "GROQ_API_KEY",
            Description: "Сверхбыстрый аппаратный LPU-инференс Groq (сотни токенов/сек)"),

        new(
            Id: "perplexity",
            DisplayName: "Perplexity (Web Search AI)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://api.perplexity.ai",
            DefaultModel: "sonar-pro",
            CuratedModels: ["sonar-pro", "sonar", "sonar-reasoning-pro"],
            RequiresApiKey: true,
            EnvVarName: "PERPLEXITY_API_KEY",
            Description: "Perplexity Sonar API с актуальным поиском по вебу и документации"),

        new(
            Id: "together",
            DisplayName: "Together AI",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://api.together.xyz/v1",
            DefaultModel: "Qwen/Qwen2.5-Coder-32B-Instruct",
            CuratedModels: ["Qwen/Qwen2.5-Coder-32B-Instruct", "deepseek-ai/DeepSeek-V3", "deepseek-ai/DeepSeek-R1", "meta-llama/Llama-3.3-70B-Instruct-Turbo"],
            RequiresApiKey: true,
            EnvVarName: "TOGETHER_API_KEY",
            Description: "Облачный хостинг open-weight кодовых моделей (Qwen Coder, DeepSeek, Llama)"),

        new(
            Id: "fireworks",
            DisplayName: "Fireworks AI",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://api.fireworks.ai/inference/v1",
            DefaultModel: "accounts/fireworks/models/deepseek-v3",
            CuratedModels: ["accounts/fireworks/models/deepseek-v3", "accounts/fireworks/models/deepseek-r1", "accounts/fireworks/models/qwen2p5-coder-32b-instruct"],
            RequiresApiKey: true,
            EnvVarName: "FIREWORKS_API_KEY",
            Description: "Высокоскоростной serverless-инференс Fireworks AI"),

        new(
            Id: "cerebras",
            DisplayName: "Cerebras Inference",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://api.cerebras.ai/v1",
            DefaultModel: "llama-3.3-70b",
            CuratedModels: ["llama-3.3-70b", "qwen-3-32b", "llama3.1-8b"],
            RequiresApiKey: true,
            EnvVarName: "CEREBRAS_API_KEY",
            Description: "Мгновенный Wafer-Scale инференс Cerebras"),

        new(
            Id: "sambanova",
            DisplayName: "SambaNova Cloud",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://api.sambanova.ai/v1",
            DefaultModel: "DeepSeek-R1",
            CuratedModels: ["DeepSeek-R1", "DeepSeek-V3-0324", "Meta-Llama-3.3-70B-Instruct", "Qwen2.5-Coder-32B-Instruct"],
            RequiresApiKey: true,
            EnvVarName: "SAMBANOVA_API_KEY",
            Description: "Быстрый RDU-инференс SambaNova Cloud"),

        new(
            Id: "nvidia",
            DisplayName: "NVIDIA NIM",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://integrate.api.nvidia.com/v1",
            DefaultModel: "qwen/qwen2.5-coder-32b-instruct",
            CuratedModels: ["qwen/qwen2.5-coder-32b-instruct", "deepseek-ai/deepseek-r1", "meta/llama-3.3-70b-instruct"],
            RequiresApiKey: true,
            EnvVarName: "NVIDIA_API_KEY",
            Description: "NVIDIA Build / NIM микросервисы ИИ"),

        new(
            Id: "huggingface",
            DisplayName: "Hugging Face Router",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.AggregatorAndFast,
            DefaultEndpoint: "https://router.huggingface.co/v1",
            DefaultModel: "Qwen/Qwen2.5-Coder-32B-Instruct",
            CuratedModels: ["Qwen/Qwen2.5-Coder-32B-Instruct", "deepseek-ai/DeepSeek-R1", "meta-llama/Llama-3.3-70B-Instruct"],
            RequiresApiKey: true,
            EnvVarName: "HF_TOKEN",
            Description: "Hugging Face Inference Providers Router API"),

        // ==================== 3. LOCAL / SELF-HOSTED APIs ====================
        new(
            Id: "ollama",
            DisplayName: "Ollama (Локальный)",
            Protocol: AiProtocolKind.OllamaNative,
            Category: AiProviderCategory.LocalSelfHosted,
            DefaultEndpoint: "http://localhost:11434",
            DefaultModel: "qwen2.5-coder",
            CuratedModels: ["qwen2.5-coder", "qwen2.5-coder:14b", "deepseek-r1:14b", "llama3.2", "codellama", "gemma3"],
            RequiresApiKey: false,
            EnvVarName: null,
            Description: "Локальный сервер Ollama с автообнаружением установленных моделей (/api/tags)"),

        new(
            Id: "lmstudio",
            DisplayName: "LM Studio (Локальный)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.LocalSelfHosted,
            DefaultEndpoint: "http://localhost:1234/v1",
            DefaultModel: "local-model",
            CuratedModels: ["local-model"],
            RequiresApiKey: false,
            EnvVarName: null,
            Description: "Локальный OpenAI-совместимый сервер LM Studio (порт 1234)"),

        new(
            Id: "vllm",
            DisplayName: "vLLM (Self-Hosted)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.LocalSelfHosted,
            DefaultEndpoint: "http://localhost:8000/v1",
            DefaultModel: "Qwen/Qwen2.5-Coder-32B-Instruct",
            CuratedModels: ["Qwen/Qwen2.5-Coder-32B-Instruct", "deepseek-ai/DeepSeek-R1-Distill-Qwen-32B"],
            RequiresApiKey: false,
            EnvVarName: "VLLM_API_KEY",
            Description: "Высокопроизводительный локальный/серверный движок vLLM"),

        new(
            Id: "llamacpp",
            DisplayName: "llama.cpp Server",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.LocalSelfHosted,
            DefaultEndpoint: "http://localhost:8080/v1",
            DefaultModel: "default",
            CuratedModels: ["default"],
            RequiresApiKey: false,
            EnvVarName: null,
            Description: "Локальный C++ сервер llama-server (GGUF, порт 8080)"),

        // ==================== 4. ENTERPRISE & REGIONAL APIs ====================
        new(
            Id: "github",
            DisplayName: "GitHub Models",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.RegionalAndEnterprise,
            DefaultEndpoint: "https://models.inference.ai.azure.com",
            DefaultModel: "gpt-4o",
            CuratedModels: ["gpt-4o", "gpt-4o-mini", "DeepSeek-R1", "Meta-Llama-3.3-70B-Instruct", "Mistral-large-2411"],
            RequiresApiKey: true,
            EnvVarName: "GITHUB_TOKEN",
            Description: "GitHub Models Marketplace (авторизация по GitHub PAT / GITHUB_TOKEN)"),

        new(
            Id: "azure",
            DisplayName: "Azure OpenAI",
            Protocol: AiProtocolKind.AzureOpenAi,
            Category: AiProviderCategory.RegionalAndEnterprise,
            DefaultEndpoint: "https://your-resource.openai.azure.com",
            DefaultModel: "gpt-4o",
            CuratedModels: ["gpt-4o", "gpt-4.1", "o3-mini"],
            RequiresApiKey: true,
            EnvVarName: "AZURE_OPENAI_API_KEY",
            Description: "Корпоративный Azure OpenAI Service (Deployment Name + api-version)",
            ExtraFieldLabel: "Azure API Version",
            ExtraFieldDefault: "2024-10-21"),

        new(
            Id: "qwen",
            DisplayName: "Alibaba Qwen (DashScope)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.RegionalAndEnterprise,
            DefaultEndpoint: "https://dashscope-intl.aliyuncs.com/compatible-mode/v1",
            DefaultModel: "qwen-coder-plus",
            CuratedModels: ["qwen-coder-plus", "qwen-max", "qwen-plus", "qwq-plus"],
            RequiresApiKey: true,
            EnvVarName: "DASHSCOPE_API_KEY",
            Description: "Официальный Alibaba Cloud Model Studio API (Qwen Coder Plus, QwQ)"),

        new(
            Id: "moonshot",
            DisplayName: "Moonshot (Kimi)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.RegionalAndEnterprise,
            DefaultEndpoint: "https://api.moonshot.ai/v1",
            DefaultModel: "kimi-k2-0711-preview",
            CuratedModels: ["kimi-k2-0711-preview", "moonshot-v1-128k", "moonshot-v1-32k"],
            RequiresApiKey: true,
            EnvVarName: "MOONSHOT_API_KEY",
            Description: "Moonshot AI Kimi API с длинным контекстом"),

        new(
            Id: "zhipu",
            DisplayName: "Zhipu GLM (Z.AI)",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.RegionalAndEnterprise,
            DefaultEndpoint: "https://open.bigmodel.cn/api/paas/v4",
            DefaultModel: "glm-4.5",
            CuratedModels: ["glm-4.5", "glm-4-plus", "codegeex-4"],
            RequiresApiKey: true,
            EnvVarName: "ZHIPU_API_KEY",
            Description: "Zhipu AI GLM-4.5 и CodeGeeX-4 API"),

        new(
            Id: "yandex",
            DisplayName: "YandexGPT (Cloud)",
            Protocol: AiProtocolKind.YandexFoundationModels,
            Category: AiProviderCategory.RegionalAndEnterprise,
            DefaultEndpoint: "https://llm.api.cloud.yandex.net/foundationModels/v1/completion",
            DefaultModel: "yandexgpt/latest",
            CuratedModels: ["yandexgpt/latest", "yandexgpt-lite/latest", "llama/latest"],
            RequiresApiKey: true,
            EnvVarName: "YANDEX_API_KEY",
            Description: "Нативный Yandex Cloud Foundation Models API (Api-Key + Folder ID)",
            ExtraFieldLabel: "Yandex Folder ID (x-folder-id)",
            ExtraFieldDefault: ""),

        // ==================== 5. ARBITRARY CUSTOM OPENAI-COMPATIBLE ENDPOINT ====================
        new(
            Id: "custom",
            DisplayName: "Custom OpenAI-Compatible API",
            Protocol: AiProtocolKind.OpenAiChatCompletions,
            Category: AiProviderCategory.Custom,
            DefaultEndpoint: "https://api.example.com/v1",
            DefaultModel: "gpt-4o",
            CuratedModels: ["gpt-4o", "claude-sonnet-4", "deepseek-chat"],
            RequiresApiKey: false,
            EnvVarName: "CUSTOM_AI_API_KEY",
            Description: "Любой совместимый шлюз: LiteLLM, OneAPI, ProxyAPI, VseGPT, SiliconFlow, корпоративный прокси",
            ExtraFieldLabel: "Доп. HTTP-заголовки (JSON, опционально)",
            ExtraFieldDefault: "")
    ];

    public static AiProviderDefinition Resolve(string? idOrDisplayName)
    {
        if (string.IsNullOrWhiteSpace(idOrDisplayName))
        {
            return All.First(p => p.Id == "ollama");
        }

        var trimmed = idOrDisplayName.Trim();
        var exact = All.FirstOrDefault(p =>
            p.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
            p.DisplayName.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        // Legacy & shorthand aliases (e.g. "Claude", "Gemini", "Grok", "OpenRouter")
        if (trimmed.Contains("claude", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "anthropic");
        if (trimmed.Contains("gemini", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "gemini");
        if (trimmed.Contains("grok", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "xai");
        if (trimmed.Contains("deepseek", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "deepseek");
        if (trimmed.Contains("openrouter", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "openrouter");
        if (trimmed.Contains("ollama", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "ollama");
        if (trimmed.Contains("openai", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains("azure", StringComparison.OrdinalIgnoreCase))
            return All.First(p => p.Id == "openai");
        if (trimmed.Contains("azure", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "azure");
        if (trimmed.Contains("yandex", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "yandex");
        if (trimmed.Contains("qwen", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "qwen");
        if (trimmed.Contains("kimi", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "moonshot");
        if (trimmed.Contains("lm studio", StringComparison.OrdinalIgnoreCase)) return All.First(p => p.Id == "lmstudio");

        return All.First(p => p.Id == "custom");
    }

    public static string? ResolveEffectiveApiKey(AiProviderDefinition provider, string? configuredKey)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            return configuredKey.Trim();
        }

        if (!string.IsNullOrWhiteSpace(provider.EnvVarName))
        {
            var envVal = Environment.GetEnvironmentVariable(provider.EnvVarName);
            if (!string.IsNullOrWhiteSpace(envVal))
            {
                return envVal.Trim();
            }
        }

        return null;
    }
}

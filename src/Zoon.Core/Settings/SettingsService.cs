using System.Text.Json;

namespace Zoon.Core.Settings;

public sealed class PanelPlacementSnapshot
{
    public string Mode { get; set; } = "DockDefault";
    public double FloatingX { get; set; } = 120;
    public double FloatingY { get; set; } = 96;
    public double FloatingWidth { get; set; } = 460;
    public double FloatingHeight { get; set; } = 360;
    public int ZIndex { get; set; } = 1;
}

public sealed class AiProviderProfile
{
    public string ProviderId { get; set; } = "ollama";
    public string Endpoint { get; set; } = "http://localhost:11434";
    public string Model { get; set; } = "qwen2.5-coder";
    public string? ApiKey { get; set; }
    public string? ExtraSetting { get; set; }
    public double Temperature { get; set; } = 0.25;
    public int MaxTokens { get; set; } = 4096;
}

public sealed class ZoonSettings
{
    public double EditorFontSize { get; set; } = 13.0;
    public int TabSize { get; set; } = 2;
    public bool ShowMinimap { get; set; } = true;
    public double LiquidGlassIntensity { get; set; } = 0.85;
    public bool TerminalMonochromeMode { get; set; } = false;
    public string TerminalDefaultShell { get; set; } = "SystemPty";
    public string AiProvider { get; set; } = "ollama";
    public string AiEndpoint { get; set; } = "http://localhost:11434";
    public string AiModel { get; set; } = "qwen2.5-coder";
    public string? AiApiKey { get; set; }
    public double AiTemperature { get; set; } = 0.25;
    public int AiMaxTokens { get; set; } = 4096;
    public string? AiSystemPrompt { get; set; }
    public Dictionary<string, AiProviderProfile>? AiProfiles { get; set; }
    public string? LastWorkspacePath { get; set; }
    public Dictionary<string, PanelPlacementSnapshot>? WindowPanels { get; set; }

    public AiProviderProfile GetOrCreateAiProfile(string providerId, string defaultEndpoint, string defaultModel, string? defaultExtra = null)
    {
        AiProfiles ??= new Dictionary<string, AiProviderProfile>(StringComparer.OrdinalIgnoreCase);
        if (!AiProfiles.TryGetValue(providerId, out var profile))
        {
            profile = new AiProviderProfile
            {
                ProviderId = providerId,
                Endpoint = defaultEndpoint,
                Model = defaultModel,
                ExtraSetting = defaultExtra,
                Temperature = AiTemperature,
                MaxTokens = AiMaxTokens
            };
            AiProfiles[providerId] = profile;
        }
        return profile;
    }
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _settingsFilePath;

    public ZoonSettings Current { get; private set; } = new();

    public SettingsService(string? customConfigDirectory = null)
    {
        var baseDir = customConfigDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Zoon");
        _settingsFilePath = Path.Combine(baseDir, "settings.json");
    }

    public ZoonSettings Load()
    {
        try
        {
            if (File.Exists(_settingsFilePath))
            {
                var json = File.ReadAllText(_settingsFilePath);
                Current = JsonSerializer.Deserialize<ZoonSettings>(json, JsonOptions) ?? new ZoonSettings();
            }
        }
        catch
        {
            Current = new ZoonSettings();
        }

        return Current;
    }

    public void Save()
    {
        var dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(Current, JsonOptions);
        File.WriteAllText(_settingsFilePath, json);
    }
}

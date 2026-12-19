using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoon.Core.Ai;
using Zoon.Sdk.Models;

namespace Zoon.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _isSwitchingAiProvider;
    private CancellationTokenSource? _aiStreamCts;

    public ObservableCollection<AiProviderDefinition> FilteredAiProviders { get; } = [];
    public ObservableCollection<string> AvailableAiModels { get; } = [];
    public IReadOnlyList<AiProviderDefinition> AllAiProviders => AiProviderCatalog.All;

    [ObservableProperty]
    private AiProviderDefinition _selectedAiProvider = AiProviderCatalog.Resolve("ollama");

    [ObservableProperty]
    private string _aiProviderCategoryFilter = "All";

    [ObservableProperty]
    private string _aiExtraSetting = string.Empty;

    [ObservableProperty]
    private double _aiTemperature = 0.25;

    [ObservableProperty]
    private int _aiMaxTokens = 4096;

    [ObservableProperty]
    private string _aiSystemPrompt = string.Empty;

    [ObservableProperty]
    private string _aiConnectionTestStatus = string.Empty;

    [ObservableProperty]
    private bool _isTestingAiConnection;

    [ObservableProperty]
    private bool _isFetchingAiModels;

    public bool IsAiCatAll => AiProviderCategoryFilter == "All";
    public bool IsAiCatCloud => AiProviderCategoryFilter == "Cloud";
    public bool IsAiCatLocal => AiProviderCategoryFilter == "Local";
    public bool IsAiCatCustom => AiProviderCategoryFilter == "Custom";
    public bool IsAiNotStreaming => !IsAiStreaming;
    public bool HasAiExtraField => !string.IsNullOrWhiteSpace(SelectedAiProvider.ExtraFieldLabel);
    public string AiExtraFieldLabel => SelectedAiProvider.ExtraFieldLabel ?? string.Empty;
    public bool HasAiConnectionTestStatus => !string.IsNullOrWhiteSpace(AiConnectionTestStatus);
    public string AiProviderProtocolBadge => SelectedAiProvider.ProtocolLabel;
    public string AiProviderDescription => SelectedAiProvider.Description;
    public string AiProvidersCountHeader => $"AI API ({AiProviderCatalog.All.Count})";

    public string AiActiveBadgeText
    {
        get
        {
            var shortName = SelectedAiProvider.DisplayName.Split('(')[0].Trim();
            var model = string.IsNullOrWhiteSpace(AiModel) ? SelectedAiProvider.DefaultModel : AiModel.Trim();
            return $"{shortName} · {model}";
        }
    }

    public string AiApiKeyHint
    {
        get
        {
            if (!SelectedAiProvider.RequiresApiKey)
            {
                return string.IsNullOrWhiteSpace(SelectedAiProvider.EnvVarName)
                    ? "Опционально (локальный сервер без ключа)"
                    : $"Опционально (или ENV: {SelectedAiProvider.EnvVarName})";
            }

            if (!string.IsNullOrWhiteSpace(SelectedAiProvider.EnvVarName) &&
                !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SelectedAiProvider.EnvVarName)))
            {
                return $"Найден ключ в ENV: {SelectedAiProvider.EnvVarName}";
            }

            return !string.IsNullOrWhiteSpace(SelectedAiProvider.EnvVarName)
                ? $"API Key (или ENV: {SelectedAiProvider.EnvVarName})"
                : "Введите API Key провайдера";
        }
    }

    private void InitializeAiProviders()
    {
        var settings = _settingsService.Current;
        var initialProvider = AiProviderCatalog.Resolve(settings.AiProvider);

        // Migrate legacy flat settings into the initial provider's profile if profiles dictionary is empty
        var profile = settings.GetOrCreateAiProfile(
            initialProvider.Id,
            !string.IsNullOrWhiteSpace(settings.AiEndpoint) ? settings.AiEndpoint : initialProvider.DefaultEndpoint,
            !string.IsNullOrWhiteSpace(settings.AiModel) ? settings.AiModel : initialProvider.DefaultModel,
            initialProvider.ExtraFieldDefault);

        if (string.IsNullOrWhiteSpace(profile.ApiKey) && !string.IsNullOrWhiteSpace(settings.AiApiKey))
        {
            profile.ApiKey = settings.AiApiKey;
        }

        _isSwitchingAiProvider = true;
        try
        {
            SelectedAiProvider = initialProvider;
            AiProviderName = initialProvider.Id;
            AiEndpoint = string.IsNullOrWhiteSpace(profile.Endpoint) ? initialProvider.DefaultEndpoint : profile.Endpoint;
            AiModel = string.IsNullOrWhiteSpace(profile.Model) ? initialProvider.DefaultModel : profile.Model;
            AiApiKey = profile.ApiKey ?? string.Empty;
            AiExtraSetting = profile.ExtraSetting ?? initialProvider.ExtraFieldDefault ?? string.Empty;
            AiTemperature = Math.Clamp(profile.Temperature, 0.0, 2.0);
            AiMaxTokens = Math.Clamp(profile.MaxTokens, 64, 65536);
            AiSystemPrompt = settings.AiSystemPrompt ?? string.Empty;
        }
        finally
        {
            _isSwitchingAiProvider = false;
        }

        RebuildFilteredAiProviders();
        PopulateCuratedModelsForProvider(initialProvider, AiModel);
        NotifyAiProviderPresentationChanged();
        RegisterAiProviderCommands();
    }

    partial void OnSelectedAiProviderChanging(AiProviderDefinition value)
    {
        if (_isSwitchingAiProvider || SelectedAiProvider is null)
        {
            return;
        }

        // Persist the outgoing provider's current fields into its dedicated profile before switching!
        SaveFieldsIntoProfile(SelectedAiProvider);
    }

    partial void OnSelectedAiProviderChanged(AiProviderDefinition value)
    {
        if (value is null || _isSwitchingAiProvider)
        {
            return;
        }

        _isSwitchingAiProvider = true;
        try
        {
            var profile = _settingsService.Current.GetOrCreateAiProfile(
                value.Id,
                value.DefaultEndpoint,
                value.DefaultModel,
                value.ExtraFieldDefault);

            AiProviderName = value.Id;
            AiEndpoint = string.IsNullOrWhiteSpace(profile.Endpoint) ? value.DefaultEndpoint : profile.Endpoint;
            AiModel = string.IsNullOrWhiteSpace(profile.Model) ? value.DefaultModel : profile.Model;
            AiApiKey = profile.ApiKey ?? string.Empty;
            AiExtraSetting = profile.ExtraSetting ?? value.ExtraFieldDefault ?? string.Empty;
            AiTemperature = Math.Clamp(profile.Temperature, 0.0, 2.0);
            AiMaxTokens = Math.Clamp(profile.MaxTokens, 64, 65536);
            AiConnectionTestStatus = string.Empty;
        }
        finally
        {
            _isSwitchingAiProvider = false;
        }

        PopulateCuratedModelsForProvider(value, AiModel);
        OnPropertyChanged(nameof(AiModel));
        SyncActiveAiConfigToSettings(persistToDisk: true);
        NotifyAiProviderPresentationChanged();
    }

    partial void OnAiProviderCategoryFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsAiCatAll));
        OnPropertyChanged(nameof(IsAiCatCloud));
        OnPropertyChanged(nameof(IsAiCatLocal));
        OnPropertyChanged(nameof(IsAiCatCustom));
        RebuildFilteredAiProviders();
    }

    partial void OnAiModelChanged(string value)
    {
        OnPropertyChanged(nameof(AiActiveBadgeText));
        if (!_isSwitchingAiProvider)
        {
            SyncActiveAiConfigToSettings(persistToDisk: false);
        }
    }

    partial void OnAiEndpointChanged(string value)
    {
        if (!_isSwitchingAiProvider) SyncActiveAiConfigToSettings(persistToDisk: false);
    }

    partial void OnAiApiKeyChanged(string value)
    {
        OnPropertyChanged(nameof(AiApiKeyHint));
        if (!_isSwitchingAiProvider) SyncActiveAiConfigToSettings(persistToDisk: false);
    }

    partial void OnAiExtraSettingChanged(string value)
    {
        if (!_isSwitchingAiProvider) SyncActiveAiConfigToSettings(persistToDisk: false);
    }

    partial void OnAiTemperatureChanged(double value)
    {
        if (!_isSwitchingAiProvider) SyncActiveAiConfigToSettings(persistToDisk: false);
    }

    partial void OnAiMaxTokensChanged(int value)
    {
        if (!_isSwitchingAiProvider) SyncActiveAiConfigToSettings(persistToDisk: false);
    }

    partial void OnAiConnectionTestStatusChanged(string value)
    {
        OnPropertyChanged(nameof(HasAiConnectionTestStatus));
    }

    partial void OnIsAiStreamingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAiNotStreaming));
    }

    private void NotifyAiProviderPresentationChanged()
    {
        OnPropertyChanged(nameof(AiActiveBadgeText));
        OnPropertyChanged(nameof(AiProviderProtocolBadge));
        OnPropertyChanged(nameof(AiProviderDescription));
        OnPropertyChanged(nameof(AiApiKeyHint));
        OnPropertyChanged(nameof(HasAiExtraField));
        OnPropertyChanged(nameof(AiExtraFieldLabel));
    }

    private void RebuildFilteredAiProviders()
    {
        FilteredAiProviders.Clear();
        IEnumerable<AiProviderDefinition> source = AiProviderCategoryFilter switch
        {
            "Cloud" => AiProviderCatalog.All.Where(p =>
                p.Category is AiProviderCategory.CloudFlagship
                    or AiProviderCategory.AggregatorAndFast
                    or AiProviderCategory.RegionalAndEnterprise),
            "Local" => AiProviderCatalog.All.Where(p => p.Category == AiProviderCategory.LocalSelfHosted),
            "Custom" => AiProviderCatalog.All.Where(p => p.Category == AiProviderCategory.Custom),
            _ => AiProviderCatalog.All
        };

        foreach (var p in source)
        {
            FilteredAiProviders.Add(p);
        }

        // Ensure currently selected provider remains present in ComboBox items so selection never nulls out
        if (SelectedAiProvider is not null && !FilteredAiProviders.Contains(SelectedAiProvider))
        {
            FilteredAiProviders.Insert(0, SelectedAiProvider);
        }
    }

    private void PopulateCuratedModelsForProvider(AiProviderDefinition provider, string? currentModel)
    {
        AvailableAiModels.Clear();
        if (!string.IsNullOrWhiteSpace(currentModel))
        {
            AvailableAiModels.Add(currentModel.Trim());
        }

        foreach (var m in provider.CuratedModels)
        {
            if (!AvailableAiModels.Contains(m, StringComparer.OrdinalIgnoreCase))
            {
                AvailableAiModels.Add(m);
            }
        }
    }

    private void SaveFieldsIntoProfile(AiProviderDefinition provider)
    {
        var profile = _settingsService.Current.GetOrCreateAiProfile(
            provider.Id,
            provider.DefaultEndpoint,
            provider.DefaultModel,
            provider.ExtraFieldDefault);

        profile.Endpoint = string.IsNullOrWhiteSpace(AiEndpoint) ? provider.DefaultEndpoint : AiEndpoint.Trim();
        profile.Model = string.IsNullOrWhiteSpace(AiModel) ? provider.DefaultModel : AiModel.Trim();
        profile.ApiKey = string.IsNullOrWhiteSpace(AiApiKey) ? null : AiApiKey.Trim();
        profile.ExtraSetting = string.IsNullOrWhiteSpace(AiExtraSetting) ? null : AiExtraSetting.Trim();
        profile.Temperature = Math.Clamp(AiTemperature, 0.0, 2.0);
        profile.MaxTokens = Math.Clamp(AiMaxTokens, 64, 65536);
    }

    private void SyncActiveAiConfigToSettings(bool persistToDisk)
    {
        var provider = SelectedAiProvider ?? AiProviderCatalog.Resolve(AiProviderName);
        SaveFieldsIntoProfile(provider);

        var s = _settingsService.Current;
        s.AiProvider = provider.Id;
        s.AiEndpoint = string.IsNullOrWhiteSpace(AiEndpoint) ? provider.DefaultEndpoint : AiEndpoint.Trim();
        s.AiModel = string.IsNullOrWhiteSpace(AiModel) ? provider.DefaultModel : AiModel.Trim();
        s.AiApiKey = string.IsNullOrWhiteSpace(AiApiKey) ? null : AiApiKey.Trim();
        s.AiTemperature = Math.Clamp(AiTemperature, 0.0, 2.0);
        s.AiMaxTokens = Math.Clamp(AiMaxTokens, 64, 65536);
        s.AiSystemPrompt = string.IsNullOrWhiteSpace(AiSystemPrompt) ? null : AiSystemPrompt.Trim();

        if (persistToDisk)
        {
            try
            {
                _settingsService.Save();
            }
            catch
            {
                // Ignore read-only config directory during sandboxed runs
            }
        }
    }

    [RelayCommand]
    private void SelectAiProviderById(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return;
        var resolved = AiProviderCatalog.Resolve(providerId);
        if (!FilteredAiProviders.Contains(resolved))
        {
            AiProviderCategoryFilter = "All";
        }
        SelectedAiProvider = resolved;
        StatusMessage = $"AI API: {resolved.DisplayName} ({AiModel})";
    }

    [RelayCommand]
    private void SelectAiCategoryFilter(string? category)
    {
        if (!string.IsNullOrWhiteSpace(category))
        {
            AiProviderCategoryFilter = category;
        }
    }

    [RelayCommand]
    private void SelectAiModelPreset(string? model)
    {
        if (!string.IsNullOrWhiteSpace(model))
        {
            AiModel = model.Trim();
            SyncActiveAiConfigToSettings(persistToDisk: true);
        }
    }

    [RelayCommand]
    private void OpenAiApiSettings()
    {
        ActiveSidebar = SidebarSection.Settings;
        IsExplorerVisible = true;
    }

    [RelayCommand]
    private async Task FetchAiModelsAsync()
    {
        if (IsFetchingAiModels) return;
        SyncActiveAiConfigToSettings(persistToDisk: false);

        if (_aiProvider is not AiAgentService agentSvc)
        {
            return;
        }

        IsFetchingAiModels = true;
        AiConnectionTestStatus = $"Загрузка моделей с {SelectedAiProvider.DisplayName}...";
        try
        {
            var result = await agentSvc.FetchModelsAsync();
            AvailableAiModels.Clear();
            foreach (var m in result.Models)
            {
                AvailableAiModels.Add(m);
            }
            if (!string.IsNullOrWhiteSpace(AiModel) && !AvailableAiModels.Contains(AiModel, StringComparer.OrdinalIgnoreCase))
            {
                AvailableAiModels.Insert(0, AiModel);
            }

            AiConnectionTestStatus = result.Message;
            StatusMessage = result.Message;
        }
        finally
        {
            IsFetchingAiModels = false;
        }
    }

    [RelayCommand]
    private async Task TestAiConnectionAsync()
    {
        if (IsTestingAiConnection) return;
        SyncActiveAiConfigToSettings(persistToDisk: false);

        if (_aiProvider is not AiAgentService agentSvc)
        {
            return;
        }

        IsTestingAiConnection = true;
        AiConnectionTestStatus = $"Проверка {SelectedAiProvider.DisplayName}...";
        try
        {
            var res = await agentSvc.TestConnectionAsync();
            AiConnectionTestStatus = res.Message;
            AiStatusText = res.Success ? $"{res.LatencyMs} ms" : "Offline";
            StatusMessage = $"{res.ProviderName}: {res.Message}";
        }
        finally
        {
            IsTestingAiConnection = false;
        }
    }

    [RelayCommand]
    private void StopAiStreaming()
    {
        try
        {
            CancelPendingAgentApproval();
            _aiStreamCts?.Cancel();
        }
        catch
        {
            // Ignore disposal races
        }
    }

    private void RegisterAiProviderCommands()
    {
        _commandRegistry.Register(new ZoonCommand("ai.settings", "AI: Configure API Keys & 28+ Providers", "AI", null, _ => { OpenAiApiSettings(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.test", "AI: Test Active API Connection", "AI", null, _ => TestAiConnectionAsync()));
        _commandRegistry.Register(new ZoonCommand("ai.models", "AI: Fetch Live Models from Active API", "AI", null, _ => FetchAiModelsAsync()));
        _commandRegistry.Register(new ZoonCommand("ai.useOpenAi", "AI: Switch Provider to OpenAI (GPT-4.1)", "AI", null, _ => { SelectAiProviderById("openai"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.useClaude", "AI: Switch Provider to Anthropic Claude", "AI", null, _ => { SelectAiProviderById("anthropic"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.useGemini", "AI: Switch Provider to Google Gemini", "AI", null, _ => { SelectAiProviderById("gemini"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.useDeepSeek", "AI: Switch Provider to DeepSeek (V3 / R1)", "AI", null, _ => { SelectAiProviderById("deepseek"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.useOpenRouter", "AI: Switch Provider to OpenRouter (300+ Models)", "AI", null, _ => { SelectAiProviderById("openrouter"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.useGroq", "AI: Switch Provider to Groq (Ultra-Fast LPU)", "AI", null, _ => { SelectAiProviderById("groq"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.useOllama", "AI: Switch Provider to Local Ollama", "AI", null, _ => { SelectAiProviderById("ollama"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("ai.useCustom", "AI: Switch Provider to Custom OpenAI-Compatible API", "AI", null, _ => { SelectAiProviderById("custom"); return Task.CompletedTask; }));
    }
}

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoon.Core.Ai;
using Zoon.Core.Commands;
using Zoon.Core.Documents;
using Zoon.Core.Workspace;
using Zoon.Debugger.Protocol;
using Zoon.Editor.Margins;
using Zoon.Git.Services;
using Zoon.Lsp.Orchestration;
using Zoon.Lsp.Protocol;
using Zoon.Plugins.Loader;
using Zoon.Plugins.Packages;
using Zoon.Plugins.Scaffolding;
using Zoon.Plugins.Testing;
using Zoon.Sdk.Models;
using Zoon.WebStudio.Colors;
using Zoon.WebStudio.Emmet;
using Zoon.WebStudio.Http;
using Zoon.WebStudio.LiveServer;

namespace Zoon.App.ViewModels;

public enum ExtensionsSubTab
{
    Compilers = 0,
    Plugins = 1,
    Packages = 2
}

public enum SearchSubTab
{
    Search = 0,
    Tests = 1
}

public sealed partial class MainWindowViewModel
{
    // ==================== STAGE 5: LSP / ROSLYN INTELLISENSE, HOVER & QUICK FIX ====================

    public LanguageIntelligenceService LanguageIntelligence => _languageIntelligence;

    public ObservableCollection<CompletionSuggestion> CompletionItems { get; } = [];
    public ObservableCollection<QuickFixAction> QuickFixItems { get; } = [];

    [ObservableProperty]
    private bool _isCompletionOpen;

    [ObservableProperty]
    private bool _isHoverOpen;

    [ObservableProperty]
    private string _hoverSignature = string.Empty;

    [ObservableProperty]
    private string _hoverDocumentation = string.Empty;

    [ObservableProperty]
    private string _hoverEngine = string.Empty;

    [ObservableProperty]
    private bool _isQuickFixOpen;

    public event Action<IReadOnlyList<DiagnosticItem>>? ActiveDiagnosticsChanged;
    public event Action<IReadOnlyList<int>>? ActiveBreakpointsChanged;
    public event Action<IReadOnlyDictionary<int, EditorGutterDiffKind>>? ActiveGutterDiffChanged;
    public event Action<int?>? ActiveDebugLineChanged;
    public event Action<string>? RequestInsertCompletion;
    public event Func<int, Task>? RequestShowEditorCompletion;
    public event Action<CompletionSuggestion>? RequestCommitCompletion;
    public event Action? RequestDismissCompletion;
    public event Action<int, int, string>? RequestApplyTextEdit;
    public event Func<string>? RequestCurrentLineText;
    public event Action<string, string>? RequestReplaceCurrentLineColor;

    // ==================== STAGE 6: WEB STUDIO (LIVE SERVER, COLOR PICKER, .HTTP CLIENT) ====================

    public ObservableCollection<string> WebConsoleLogs { get; } = [];

    [ObservableProperty]
    private bool _isLiveServerRunning;

    [ObservableProperty]
    private string _liveServerUrl = "Остановлен";

    [ObservableProperty]
    private string _httpResponseSummary = "Откройте .http файл или нажмите Run HTTP, чтобы выполнить запрос.";

    [ObservableProperty]
    private string _httpResponseBody = string.Empty;

    [ObservableProperty]
    private bool _isColorPickerOpen;

    [ObservableProperty]
    private double _pickerHue = 0;

    [ObservableProperty]
    private double _pickerSaturation = 0;

    [ObservableProperty]
    private double _pickerLightness = 0.85;

    [ObservableProperty]
    private double _pickerAlpha = 1.0;

    [ObservableProperty]
    private string _pickerPreviewHex = "#D9D9D9";

    private string? _pickerSourceToken;

    // ==================== STAGE 7: DAP DEBUGGER, GIT CLIENT & AI APPLY DIFF ====================

    public ObservableCollection<StackFrameItem> DebugCallStack { get; } = [];
    public ObservableCollection<DebugVariableItem> DebugVariables { get; } = [];
    public ObservableCollection<WatchItem> DebugWatches { get; } = [];
    public ObservableCollection<MemoryDumpLine> DebugMemoryLines { get; } = [];
    public ObservableCollection<string> DebugConsoleLines { get; } = [];

    [ObservableProperty]
    private bool _isDebugActive;

    [ObservableProperty]
    private string _debugStatusText = "Отладчик остановлен (F9 — точка останова, Start — запустить)";

    [ObservableProperty]
    private string _debugWatchInput = string.Empty;

    [ObservableProperty]
    private string _debugConsoleInput = string.Empty;

    public ObservableCollection<GitFileStatusItem> GitStagedChanges { get; } = [];
    public ObservableCollection<GitFileStatusItem> GitUnstagedChanges { get; } = [];
    public ObservableCollection<GitCommitEntry> GitRecentCommits { get; } = [];

    [ObservableProperty]
    private string _gitCommitMessage = string.Empty;

    [ObservableProperty]
    private string _gitStatusSummary = "Рабочее дерево чисто";

    // ==================== STAGE 8: PLUGINS, PROJECT WIZARD, PACKAGES & TEST EXPLORER ====================

    public ObservableCollection<LoadedPluginRecord> LoadedPlugins { get; } = [];
    public ObservableCollection<CodeSnippetDefinition> LoadedSnippets { get; } = [];
    public ObservableCollection<PackageReferenceItem> WorkspacePackages { get; } = [];
    public ObservableCollection<TestExplorerRowViewModel> DiscoveredTests { get; } = [];

    [ObservableProperty]
    private ExtensionsSubTab _activeExtensionsSubTab = ExtensionsSubTab.Plugins;

    [ObservableProperty]
    private SearchSubTab _activeSearchSubTab = SearchSubTab.Search;

    [ObservableProperty]
    private string _newPackageNameInput = string.Empty;

    [ObservableProperty]
    private bool _isNewProjectWizardOpen;

    [ObservableProperty]
    private string _newProjectName = "MyZoonApp";

    [ObservableProperty]
    private string _newProjectTargetDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    [ObservableProperty]
    private ProjectTemplateKind _selectedProjectTemplate = ProjectTemplateKind.CSharpConsole;

    [ObservableProperty]
    private string _testSummaryText = "Нажмите Обновить / Запустить тесты";

    public IReadOnlyList<ProjectTemplateDescriptor> ProjectTemplates => ProjectScaffolder.Templates;

    public bool IsCompilersSubTabActive => ActiveExtensionsSubTab == ExtensionsSubTab.Compilers;
    public bool IsPluginsSubTabActive => ActiveExtensionsSubTab == ExtensionsSubTab.Plugins;
    public bool IsPackagesSubTabActive => ActiveExtensionsSubTab == ExtensionsSubTab.Packages;
    public bool HasNoWorkspacePackages => WorkspacePackages.Count == 0;
    public string PackagesEmptyHint => HasRealWorkspace
        ? "Пакеты NuGet (.csproj) или npm (package.json) не обнаружены"
        : "Откройте папку проекта для управления пакетами NuGet / npm";
    public string PluginsDirectoryPath => _pluginManager.PluginsDirectory;

    public bool IsSearchSubTabActive => ActiveSearchSubTab == SearchSubTab.Search;
    public bool IsTestsSubTabActive => ActiveSearchSubTab == SearchSubTab.Tests;

    public bool IsTemplateCSharp => SelectedProjectTemplate == ProjectTemplateKind.CSharpConsole;
    public bool IsTemplateCpp => SelectedProjectTemplate == ProjectTemplateKind.CppCMake;
    public bool IsTemplateC => SelectedProjectTemplate == ProjectTemplateKind.CCMake;
    public bool IsTemplateWeb => SelectedProjectTemplate == ProjectTemplateKind.WebStudioApp;

    partial void OnActiveExtensionsSubTabChanged(ExtensionsSubTab value)
    {
        OnPropertyChanged(nameof(IsCompilersSubTabActive));
        OnPropertyChanged(nameof(IsPluginsSubTabActive));
        OnPropertyChanged(nameof(IsPackagesSubTabActive));
    }

    partial void OnActiveSearchSubTabChanged(SearchSubTab value)
    {
        OnPropertyChanged(nameof(IsSearchSubTabActive));
        OnPropertyChanged(nameof(IsTestsSubTabActive));
    }

    partial void OnSelectedProjectTemplateChanged(ProjectTemplateKind value)
    {
        OnPropertyChanged(nameof(IsTemplateCSharp));
        OnPropertyChanged(nameof(IsTemplateCpp));
        OnPropertyChanged(nameof(IsTemplateC));
        OnPropertyChanged(nameof(IsTemplateWeb));
    }

    partial void OnPickerHueChanged(double value) => UpdatePickerPreview();
    partial void OnPickerSaturationChanged(double value) => UpdatePickerPreview();
    partial void OnPickerLightnessChanged(double value) => UpdatePickerPreview();
    partial void OnPickerAlphaChanged(double value) => UpdatePickerPreview();

    private void InitializeStages5To8()
    {
        _liveServer.ConsoleMessageReceived += ev =>
        {
            RunOnUi(() =>
            {
                WebConsoleLogs.Add($"[{ev.Timestamp:HH:mm:ss}] [{ev.Level}] {ev.Message}");
                if (WebConsoleLogs.Count > 200) WebConsoleLogs.RemoveAt(0);
            });
        };

        _liveServer.RequestLogged += req =>
        {
            RunOnUi(() =>
            {
                WebConsoleLogs.Add($"[http] {req}");
                if (WebConsoleLogs.Count > 200) WebConsoleLogs.RemoveAt(0);
            });
        };

        _debugManager.StateChanged += () => RunOnUi(SyncDebugStateFromManager);
        WorkspacePackages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoWorkspacePackages));

        _pluginManager.EnsurePluginsDirectoryExists();
        RefreshPluginsAndSnippets();
        RegisterStages5To8Commands();
    }

    private void RegisterStages5To8Commands()
    {
        _commandRegistry.Register(new ZoonCommand("lsp.complete", "Trigger IntelliSense Completion", "LSP", "Ctrl+Space", _ => TriggerCompletionAsync(0)));
        _commandRegistry.Register(new ZoonCommand("lsp.hover", "Show Symbol Hover Documentation", "LSP", "Ctrl+I", _ => TriggerHoverAsync(0)));
        _commandRegistry.Register(new ZoonCommand("lsp.definition", "Go to Definition", "LSP", "F12", _ => TriggerGoToDefinitionAsync(0)));
        _commandRegistry.Register(new ZoonCommand("lsp.quickfix", "Show Quick Fixes", "LSP", "Alt+Enter", _ => TriggerQuickFixAsync(0)));
        _commandRegistry.Register(new ZoonCommand("web.liveServer", "Toggle Web Studio Live Server", "Web Studio", null, _ => { ToggleLiveServer(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("web.httpRun", "Execute Active .http REST Request", "Web Studio", null, _ => RunHttpRestRequestAsync()));
        _commandRegistry.Register(new ZoonCommand("web.colorPicker", "Open CSS Color Picker", "Web Studio", null, _ => { OpenColorPicker(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("debug.start", "Start DAP Debugger Session", "Debug", null, _ => StartDebugSessionAsync()));
        _commandRegistry.Register(new ZoonCommand("debug.toggleBp", "Toggle Breakpoint on Current Line", "Debug", "F9", _ => { ToggleBreakpointAtLine(1); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("git.refresh", "Refresh Git Status & Gutter Diff", "Git", null, _ => RefreshGitStatusAsync()));
        _commandRegistry.Register(new ZoonCommand("project.new", "New Project Wizard (C#, C++, C, Web)", "Project", "Ctrl+Shift+N", _ => { OpenNewProjectWizard(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("test.runAll", "Discover & Run Workspace Tests", "Tests", null, _ => RunAllTestsAsync()));
    }

    private void OnActiveTabUpdatedForStages5To8(OpenDocument doc)
    {
        CloseLanguageOverlays();
        NotifyEditorDiagnostics();
        ActiveBreakpointsChanged?.Invoke(_debugManager.GetBreakpointsForFile(doc.FullPath));
        UpdateEditorGutterDiffForActiveDocument();
        _ = AnalyzeActiveDocumentQuietAsync(doc);
    }

    private async Task OnActiveDocumentSavedStages5To8Async(OpenDocument doc)
    {
        UpdateEditorGutterDiffForActiveDocument();
        if (_liveServer.IsRunning)
        {
            await _liveServer.BroadcastReloadAsync();
        }
        await AnalyzeActiveDocumentQuietAsync(doc);
        await RefreshGitStatusAsync();
    }

    private void NotifyEditorDiagnostics()
    {
        if (ActiveTab is null)
        {
            ActiveDiagnosticsChanged?.Invoke([]);
            return;
        }

        var path = ActiveTab.Document.FullPath;
        var fileName = ActiveTab.FileName;
        var matching = Problems
            .Select(p => p.Diagnostic)
            .Where(d => d.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(d.FilePath).Equals(fileName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        ActiveDiagnosticsChanged?.Invoke(matching);
    }

    private async Task AnalyzeActiveDocumentQuietAsync(OpenDocument doc)
    {
        try
        {
            var diags = await _languageIntelligence.AnalyzeDocumentAsync(doc, publishToProblems: false);
            RunOnUi(() =>
            {
                if (ActiveTab?.Document == doc)
                {
                    ActiveDiagnosticsChanged?.Invoke(diags);
                }
            });
        }
        catch
        {
            // Keep editing responsive even on partial syntax
        }
    }

    // ==================== STAGE 5 COMMANDS ====================

    public void SyncCompletionStateFromEditor(IReadOnlyList<CompletionSuggestion> items, bool isOpen)
    {
        CompletionItems.Clear();
        if (isOpen)
        {
            foreach (var item in items)
            {
                CompletionItems.Add(item);
            }
        }
        IsCompletionOpen = isOpen && CompletionItems.Count > 0;
    }

    public async Task TriggerCompletionAsync(int caretOffset)
    {
        if (ActiveTab is null) return;
        IsHoverOpen = false;
        IsQuickFixOpen = false;

        if (RequestShowEditorCompletion is not null)
        {
            await RequestShowEditorCompletion.Invoke(caretOffset);
            return;
        }

        var items = await _languageIntelligence.GetCompletionsAsync(ActiveTab.Document, caretOffset);
        SyncCompletionStateFromEditor(items, items.Count > 0);
    }

    [RelayCommand]
    private void AcceptCompletion(CompletionSuggestion? suggestion)
    {
        if (suggestion is null) return;
        IsCompletionOpen = false;
        if (RequestCommitCompletion is not null)
        {
            RequestCommitCompletion.Invoke(suggestion);
        }
        else
        {
            RequestInsertCompletion?.Invoke(suggestion.InsertText);
        }
    }

    public async Task TriggerHoverAsync(int caretOffset)
    {
        if (ActiveTab is null) return;
        IsCompletionOpen = false;
        var hover = await _languageIntelligence.GetHoverAsync(ActiveTab.Document, caretOffset);
        if (hover is null)
        {
            IsHoverOpen = false;
            return;
        }

        HoverSignature = hover.Signature;
        HoverDocumentation = hover.Documentation;
        HoverEngine = hover.SourceEngine;
        IsHoverOpen = true;
    }

    public async Task TriggerGoToDefinitionAsync(int caretOffset)
    {
        if (ActiveTab is null) return;
        var def = await _languageIntelligence.GetDefinitionAsync(ActiveTab.Document, caretOffset);
        if (def is null)
        {
            StatusMessage = "Определение символа не найдено";
            return;
        }

        if (def.FilePath.Equals(ActiveTab.Document.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            ScrollToLineRequested?.Invoke(def.Line);
            StatusMessage = $"Переход к {def.SymbolName} ({def.Line}:{def.Column})";
            return;
        }

        var node = _workspaceService.EnumerateAllFiles()
            .FirstOrDefault(f => f.FullPath.Equals(def.FilePath, StringComparison.OrdinalIgnoreCase));
        if (node is not null)
        {
            await OpenTreeItemAsync(new FileTreeItemViewModel(node, 0));
            ScrollToLineRequested?.Invoke(def.Line);
        }
    }

    public async Task TriggerQuickFixAsync(int caretOffset)
    {
        if (ActiveTab is null) return;
        IsCompletionOpen = false;

        var diags = await _languageIntelligence.AnalyzeDocumentAsync(ActiveTab.Document, publishToProblems: true);
        var fixes = await _languageIntelligence.GetQuickFixesAsync(ActiveTab.Document, caretOffset, diags);
        QuickFixItems.Clear();
        foreach (var fix in fixes) QuickFixItems.Add(fix);
        IsQuickFixOpen = QuickFixItems.Count > 0;
    }

    [RelayCommand]
    private void ApplyQuickFix(QuickFixAction? action)
    {
        if (action is null || ActiveTab is null) return;
        IsQuickFixOpen = false;
        RequestApplyTextEdit?.Invoke(action.Edit.StartOffset, action.Edit.Length, action.Edit.ReplacementText);
        StatusMessage = $"Применён Quick Fix: {action.Title}";
    }

    [RelayCommand]
    private void CloseLanguageOverlays()
    {
        IsCompletionOpen = false;
        IsHoverOpen = false;
        IsQuickFixOpen = false;
        IsColorPickerOpen = false;
        RequestDismissCompletion?.Invoke();
    }

    public string? TryExpandEmmetOrSnippet(OpenDocument doc, string token)
    {
        var snippet = _pluginManager.TryExpandSnippet(token, doc.Language.Id);
        if (!string.IsNullOrEmpty(snippet)) return snippet;

        var useJsx = doc.Language.Id is LanguageId.TypeScriptReact or LanguageId.JavaScriptReact;
        return EmmetExpander.TryExpand(token, useJsx);
    }

    // ==================== STAGE 6 COMMANDS (WEB STUDIO) ====================

    [RelayCommand]
    private void ToggleLiveServer()
    {
        IsTerminalVisible = true;
        ActiveBottomTab = BottomPanelTab.WebStudio;

        if (_liveServer.IsRunning)
        {
            _liveServer.Stop();
            IsLiveServerRunning = false;
            LiveServerUrl = "Остановлен";
            WebConsoleLogs.Add("[live-server] остановлен");
            return;
        }

        var root = _workspaceService.IsDemoWorkspace ? null : _workspaceService.CurrentAnalysis?.RootPath;
        _liveServer.Start(root, ResolveVirtualWebFile);
        IsLiveServerRunning = true;
        LiveServerUrl = _liveServer.BaseUrl;
        WebConsoleLogs.Add($"[live-server] запущен на {_liveServer.BaseUrl} (WebSocket hot-reload + console bridge)");
        AppendOutputAndTerminal($"[web-studio] Live Server running at {_liveServer.BaseUrl}", TermSuccessBrush);
    }

    [RelayCommand]
    private void OpenLiveServerInBrowser()
    {
        if (!_liveServer.IsRunning) ToggleLiveServer();
        try
        {
            Process.Start(new ProcessStartInfo(_liveServer.BaseUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            WebConsoleLogs.Add($"[browser] {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task TriggerLiveReloadAsync()
    {
        if (_liveServer.IsRunning)
        {
            await _liveServer.BroadcastReloadAsync();
            WebConsoleLogs.Add("[live-server] отправлен сигнал WebSocket reload");
        }
    }

    [RelayCommand]
    private async Task RunHttpRestRequestAsync()
    {
        IsTerminalVisible = true;
        ActiveBottomTab = BottomPanelTab.WebStudio;

        ParsedHttpRequest? req = null;
        if (ActiveTab?.Document.Language.Id == LanguageId.Http ||
            ActiveTab?.FileName.EndsWith(".http", StringComparison.OrdinalIgnoreCase) == true)
        {
            req = HttpRestClientService.ParseHttpFile(ActiveTab.Document.Content).FirstOrDefault();
        }

        if (req is null)
        {
            if (!_liveServer.IsRunning) ToggleLiveServer();
            req = new ParsedHttpRequest(
                "Zoon Live Server Health",
                "GET",
                $"{_liveServer.BaseUrl.TrimEnd('/')}/__zoon/health",
                new Dictionary<string, string> { ["Accept"] = "application/json" },
                null);
        }

        HttpResponseSummary = $"Выполняется {req.Method} {req.Url}...";
        var resp = await _httpClient.ExecuteAsync(req);

        HttpResponseSummary = resp.ErrorMessage is not null
            ? $"Ошибка: {resp.ErrorMessage}"
            : $"{resp.StatusCode} {resp.ReasonPhrase} · {(int)resp.Elapsed.TotalMilliseconds} ms";
        HttpResponseBody = resp.FormattedBody;
        WebConsoleLogs.Add($"[http-client] {req.Method} {req.Url} -> {HttpResponseSummary}");
    }

    [RelayCommand]
    private void OpenColorPicker()
    {
        var line = RequestCurrentLineText?.Invoke() ?? string.Empty;
        var found = CssColorParser.FindFirstColorInLine(line);
        _pickerSourceToken = found?.RawToken;
        if (found is not null)
        {
            PickerPreviewHex = found.Value.ToHex();
            PickerAlpha = found.Value.A / 255.0;
        }
        else
        {
            UpdatePickerPreview();
        }

        IsColorPickerOpen = !IsColorPickerOpen;
    }

    [RelayCommand]
    private void ApplyPickedColor()
    {
        var (r, g, b) = CssColorParser.HslToRgb(PickerHue, PickerSaturation, PickerLightness);
        var a = (byte)Math.Clamp((int)Math.Round(PickerAlpha * 255), 0, 255);
        var color = new CssColorMatch(string.Empty, r, g, b, a);
        var formatted = a < 255 ? color.ToRgba() : color.ToHex();

        if (!string.IsNullOrEmpty(_pickerSourceToken))
        {
            RequestReplaceCurrentLineColor?.Invoke(_pickerSourceToken, formatted);
        }
        else
        {
            RequestInsertCompletion?.Invoke(formatted);
        }

        IsColorPickerOpen = false;
        StatusMessage = $"Вставлен цвет {formatted}";
    }

    private void UpdatePickerPreview()
    {
        var (r, g, b) = CssColorParser.HslToRgb(PickerHue, PickerSaturation, PickerLightness);
        var a = (byte)Math.Clamp((int)Math.Round(PickerAlpha * 255), 0, 255);
        var match = new CssColorMatch(string.Empty, r, g, b, a);
        PickerPreviewHex = a < 255 ? match.ToRgba() : match.ToHex();
    }

    private (string ContentType, byte[] Body)? ResolveVirtualWebFile(string relPath)
    {
        var match = _workspaceService.EnumerateAllFiles().FirstOrDefault(f =>
            f.RelativePath.Equals(relPath, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(relPath, StringComparison.OrdinalIgnoreCase));
        if (match is null) return null;

        var openDoc = _documentService.OpenDocuments.FirstOrDefault(d => d.FullPath.Equals(match.FullPath, StringComparison.OrdinalIgnoreCase));
        var content = openDoc?.Content ?? match.VirtualContent;
        if (content is null && File.Exists(match.FullPath))
        {
            return (ZoonLiveServer.GetMimeType(match.FullPath), File.ReadAllBytes(match.FullPath));
        }

        return content is null ? null : (ZoonLiveServer.GetMimeType(match.Name), Encoding.UTF8.GetBytes(content));
    }

    // ==================== STAGE 7 COMMANDS (DAP DEBUGGER, GIT & AI APPLY DIFF) ====================

    public void ToggleBreakpointAtLine(int line)
    {
        if (ActiveTab is null) return;
        _debugManager.ToggleBreakpoint(ActiveTab.Document.FullPath, line);
        ActiveBreakpointsChanged?.Invoke(_debugManager.GetBreakpointsForFile(ActiveTab.Document.FullPath));
    }

    [RelayCommand]
    private async Task StartDebugSessionAsync()
    {
        if (ActiveTab is null) return;
        IsTerminalVisible = true;
        ActiveBottomTab = BottomPanelTab.Debug;
        await _debugManager.StartDebuggingAsync(ActiveTab.Document.FullPath, ActiveTab.Document.Content, ActiveTab.Document.Language.Id);
    }

    [RelayCommand]
    private void DebugContinue() => _debugManager.Continue();

    [RelayCommand]
    private void DebugStepOver() => _debugManager.StepOver();

    [RelayCommand]
    private void DebugStepInto() => _debugManager.StepInto();

    [RelayCommand]
    private void DebugStepOut() => _debugManager.StepOut();

    [RelayCommand]
    private void DebugStop() => _debugManager.StopDebugging();

    [RelayCommand]
    private void AddDebugWatch()
    {
        if (string.IsNullOrWhiteSpace(DebugWatchInput)) return;
        _debugManager.AddWatch(DebugWatchInput);
        DebugWatchInput = string.Empty;
    }

    [RelayCommand]
    private void RunDebugConsoleEval()
    {
        if (string.IsNullOrWhiteSpace(DebugConsoleInput)) return;
        _debugManager.EvaluateConsoleCommand(DebugConsoleInput);
        DebugConsoleInput = string.Empty;
    }

    [RelayCommand]
    private void JumpToStackFrame(StackFrameItem? frame)
    {
        if (frame is null) return;
        ScrollToLineRequested?.Invoke(frame.Line);
    }

    private void SyncDebugStateFromManager()
    {
        IsDebugActive = _debugManager.State != DebugState.Stopped;
        DebugStatusText = _debugManager.State switch
        {
            DebugState.Paused => $"Пауза · {_debugManager.ActiveAdapterName} · строка {_debugManager.ActivePausedLine}",
            DebugState.Running => $"Выполняется · {_debugManager.ActiveAdapterName}",
            _ => "Отладчик остановлен"
        };

        DebugCallStack.Clear();
        foreach (var f in _debugManager.CallStack) DebugCallStack.Add(f);

        DebugVariables.Clear();
        foreach (var v in _debugManager.Variables) DebugVariables.Add(v);

        DebugWatches.Clear();
        foreach (var w in _debugManager.Watches) DebugWatches.Add(w);

        DebugMemoryLines.Clear();
        foreach (var m in _debugManager.MemoryDump) DebugMemoryLines.Add(m);

        DebugConsoleLines.Clear();
        foreach (var l in _debugManager.ConsoleLog.TakeLast(40)) DebugConsoleLines.Add(l);

        ActiveDebugLineChanged?.Invoke(_debugManager.ActivePausedLine);
    }

    [RelayCommand]
    private async Task RefreshGitStatusAsync()
    {
        var root = _workspaceService.IsDemoWorkspace
            ? string.Empty
            : (_workspaceService.CurrentAnalysis?.RootPath ?? string.Empty);

        var snap = await _gitService.GetStatusAsync(root);
        GitBranch = snap.CurrentBranch;

        GitStagedChanges.Clear();
        foreach (var s in snap.StagedChanges) GitStagedChanges.Add(s);

        GitUnstagedChanges.Clear();
        foreach (var u in snap.UnstagedChanges) GitUnstagedChanges.Add(u);

        GitRecentCommits.Clear();
        foreach (var c in snap.RecentCommits) GitRecentCommits.Add(c);

        if (!snap.IsGitRepository)
        {
            var dirtyTabs = OpenTabs.Where(t => t.IsDirty).ToList();
            foreach (var dt in dirtyTabs)
            {
                GitUnstagedChanges.Add(new GitFileStatusItem(dt.RelativePath, "M", IsStaged: false, IsUntracked: false));
            }
            GitStatusSummary = dirtyTabs.Count > 0
                ? $"Изменено в буфере: {dirtyTabs.Count}"
                : (_workspaceService.HasOpenWorkspace ? "Нет Git-репозитория в папке" : "Папка проекта не открыта");
        }
        else
        {
            GitStatusSummary = $"Staged: {snap.StagedChanges.Count} · Changes: {snap.UnstagedChanges.Count}";
        }

        UpdateEditorGutterDiffForActiveDocument();
    }

    [RelayCommand]
    private async Task StageGitFileAsync(GitFileStatusItem? item)
    {
        if (item is null || _workspaceService.IsDemoWorkspace) return;
        var root = _workspaceService.CurrentAnalysis?.RootPath ?? string.Empty;
        await _gitService.StageFileAsync(root, item.RelativePath);
        await RefreshGitStatusAsync();
    }

    [RelayCommand]
    private async Task StageAllGitFilesAsync()
    {
        if (_workspaceService.IsDemoWorkspace) return;
        var root = _workspaceService.CurrentAnalysis?.RootPath ?? string.Empty;
        await _gitService.StageAllAsync(root);
        await RefreshGitStatusAsync();
    }

    [RelayCommand]
    private async Task UnstageGitFileAsync(GitFileStatusItem? item)
    {
        if (item is null || _workspaceService.IsDemoWorkspace) return;
        var root = _workspaceService.CurrentAnalysis?.RootPath ?? string.Empty;
        await _gitService.UnstageFileAsync(root, item.RelativePath);
        await RefreshGitStatusAsync();
    }

    [RelayCommand]
    private async Task CommitGitChangesAsync()
    {
        if (_workspaceService.IsDemoWorkspace || string.IsNullOrWhiteSpace(GitCommitMessage)) return;
        var root = _workspaceService.CurrentAnalysis?.RootPath ?? string.Empty;
        var (ok, output) = await _gitService.CommitAsync(root, GitCommitMessage);
        if (ok)
        {
            GitCommitMessage = string.Empty;
            AppendOutputAndTerminal($"[git] commit OK: {output.Split('\n')[0]}", TermSuccessBrush);
        }
        else
        {
            AppendOutputAndTerminal($"[git] commit error: {output}", TermErrorBrush);
        }
        await RefreshGitStatusAsync();
    }

    [RelayCommand]
    private async Task OpenGitFileDiffAsync(GitFileStatusItem? item)
    {
        if (item is null) return;
        var node = _workspaceService.EnumerateAllFiles().FirstOrDefault(f =>
            f.RelativePath.Equals(item.RelativePath, StringComparison.OrdinalIgnoreCase));
        if (node is not null)
        {
            await OpenTreeItemAsync(new FileTreeItemViewModel(node, 0));
            IsDiffModeOpen = true;
            RefreshDiffView();
        }
    }

    private void UpdateEditorGutterDiffForActiveDocument()
    {
        if (ActiveTab is null)
        {
            ActiveGutterDiffChanged?.Invoke(new Dictionary<int, EditorGutterDiffKind>());
            return;
        }

        var diff = GitService.ComputeGutterDiff(ActiveTab.Document.OriginalContent, ActiveTab.Document.Content);
        ActiveGutterDiffChanged?.Invoke(diff);
    }

    [RelayCommand]
    private void PreviewAiPatchDiff(ChatMessageViewModel? message)
    {
        if (message?.ExtractedPatch is null || ActiveTab is null) return;
        var patched = AiCodePatchExtractor.ApplyPatchToDocument(ActiveTab.Document.Content, message.ExtractedPatch);
        IsDiffModeOpen = true;
        DiffViewUpdated?.Invoke($"AI Patch Preview — {ActiveTab.FileName}", ActiveTab.Document.Content, patched);
    }

    [RelayCommand]
    private void ApplyAiPatch(ChatMessageViewModel? message)
    {
        if (message?.ExtractedPatch is null || ActiveTab is null) return;
        var updated = AiCodePatchExtractor.ApplyPatchToDocument(ActiveTab.Document.Content, message.ExtractedPatch);
        IsDiffModeOpen = false;
        OnDocumentTextEdited(ActiveTab.Document, updated);
        DocumentContentReplacedExternally?.Invoke(ActiveTab.Document);
        StatusMessage = $"AI патч применён к {ActiveTab.FileName}";
        AppendOutputAndTerminal($"[ai-agent] applied diff patch to {ActiveTab.RelativePath}", TermSuccessBrush);
    }

    // ==================== STAGE 8 COMMANDS (PLUGINS, WIZARD, PACKAGES, TEST EXPLORER) ====================

    [RelayCommand]
    private void SelectExtensionsSubTab(string? tabName)
    {
        if (Enum.TryParse<ExtensionsSubTab>(tabName, ignoreCase: true, out var tab))
        {
            ActiveExtensionsSubTab = tab;
            if (tab == ExtensionsSubTab.Plugins) RefreshPluginsAndSnippets();
            else if (tab == ExtensionsSubTab.Packages) RefreshWorkspacePackages();
        }
    }

    [RelayCommand]
    private void SelectSearchSubTab(string? tabName)
    {
        if (Enum.TryParse<SearchSubTab>(tabName, ignoreCase: true, out var tab))
        {
            ActiveSearchSubTab = tab;
            if (tab == SearchSubTab.Tests) DiscoverWorkspaceTests();
        }
    }

    [RelayCommand]
    private void RefreshPluginsAndSnippets()
    {
        LoadedPlugins.Clear();
        foreach (var p in _pluginManager.Plugins) LoadedPlugins.Add(p);

        LoadedSnippets.Clear();
        foreach (var s in _pluginManager.Snippets) LoadedSnippets.Add(s);
    }

    [RelayCommand]
    private async Task InstallPluginFromFileAsync()
    {
        if (RequestOpenPluginFileDialog is null)
        {
            return;
        }

        var path = await RequestOpenPluginFileDialog.Invoke();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var count = _pluginManager.LoadDeclarativeSnippetsFromFile(path);
                RefreshPluginsAndSnippets();
                StatusMessage = $"Загружено сниппетов: {count}";
                AppendOutputAndTerminal($"[plugins] loaded {count} snippet(s) from {Path.GetFileName(path)}", TermSuccessBrush);
            }
            else if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                var loaded = await _pluginManager.LoadPluginAssemblyAsync(path, _serviceProvider);
                RefreshPluginsAndSnippets();
                if (loaded is not null)
                {
                    StatusMessage = $"Плагин подключён: {loaded.Name}";
                    AppendOutputAndTerminal($"[plugins] loaded {loaded.Name} v{loaded.Version}", TermSuccessBrush);
                }
                else
                {
                    StatusMessage = "В DLL не найден класс IZoonPlugin";
                    AppendOutputAndTerminal($"[plugins] no IZoonPlugin implementation in {Path.GetFileName(path)}", TermMutedBrush);
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка загрузки плагина: {ex.Message}";
            AppendOutputAndTerminal($"[plugins] error: {ex.Message}", TermErrorBrush);
        }
    }

    [RelayCommand]
    private async Task ScanPluginsFolderAsync()
    {
        try
        {
            _pluginManager.EnsurePluginsDirectoryExists();
            await _pluginManager.ScanPluginsDirectoryAsync(_serviceProvider);
            RefreshPluginsAndSnippets();
            StatusMessage = $"Папка плагинов обновлена ({LoadedPlugins.Count})";
            AppendOutputAndTerminal($"[plugins] scanned {_pluginManager.PluginsDirectory}", TermInfoBrush);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка сканирования плагинов: {ex.Message}";
        }
    }

    [RelayCommand]
    private void UnloadExternalPlugin(LoadedPluginRecord? plugin)
    {
        if (plugin is null || plugin.IsBuiltIn) return;
        if (_pluginManager.UnloadPlugin(plugin.Id))
        {
            RefreshPluginsAndSnippets();
            AppendOutputAndTerminal($"[plugins] unloaded {plugin.Name}", TermInfoBrush);
        }
    }

    [RelayCommand]
    private void RefreshWorkspacePackages()
    {
        WorkspacePackages.Clear();
        if (!_workspaceService.HasRealWorkspace)
        {
            OnPropertyChanged(nameof(PackagesEmptyHint));
            return;
        }

        var root = _workspaceService.CurrentAnalysis?.RootPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        try
        {
            foreach (var pkg in _packageManager.InspectWorkspacePackages(root))
            {
                WorkspacePackages.Add(pkg);
            }
        }
        catch (Exception ex)
        {
            AppendOutputAndTerminal($"[packages] {ex.Message}", TermMutedBrush);
        }

        OnPropertyChanged(nameof(PackagesEmptyHint));
    }

    [RelayCommand]
    private async Task AddNuGetPackageAsync() => await AddWorkspacePackageAsync(PackageEcosystem.NuGet);

    [RelayCommand]
    private async Task AddNpmPackageAsync() => await AddWorkspacePackageAsync(PackageEcosystem.Npm);

    private async Task AddWorkspacePackageAsync(PackageEcosystem eco)
    {
        var name = NewPackageNameInput.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        var root = GetWorkspaceWorkingDirectory();
        var (ok, msg) = await _packageManager.AddPackageAsync(root, eco, name);
        NewPackageNameInput = string.Empty;
        AppendOutputAndTerminal($"[packages] {msg}", ok ? TermSuccessBrush : TermErrorBrush);
        RefreshWorkspacePackages();
    }

    [RelayCommand]
    private void RemoveWorkspacePackage(PackageReferenceItem? item)
    {
        if (item is null) return;
        if (_packageManager.RemovePackageFromManifest(item))
        {
            AppendOutputAndTerminal($"[packages] removed {item.Name}", TermMutedBrush);
            RefreshWorkspacePackages();
        }
    }

    [RelayCommand]
    private void DiscoverWorkspaceTests()
    {
        DiscoveredTests.Clear();
        var found = _testExplorer.DiscoverTests(_workspaceService.EnumerateAllFiles());
        foreach (var t in found)
        {
            DiscoveredTests.Add(TestExplorerRowViewModel.FromItem(t));
        }

        TestSummaryText = found.Count > 0 ? $"Найдено тестов: {found.Count}" : "Тесты в воркспейсе не найдены";
    }

    [RelayCommand]
    private async Task RunAllTestsAsync()
    {
        if (DiscoveredTests.Count == 0) DiscoverWorkspaceTests();
        if (DiscoveredTests.Count == 0) return;

        TestSummaryText = "Выполнение тестов...";
        var rawItems = DiscoveredTests.Select(r => r.Item).ToList();
        var results = await _testExplorer.RunAllAsync(GetWorkspaceWorkingDirectory(), rawItems);

        DiscoveredTests.Clear();
        foreach (var r in results) DiscoveredTests.Add(TestExplorerRowViewModel.FromItem(r));

        var passed = results.Count(r => r.Status == TestExecutionStatus.Passed);
        var failed = results.Count(r => r.Status == TestExecutionStatus.Failed);
        TestSummaryText = $"Пройдено: {passed} · Ошибок: {failed}";
        AppendOutputAndTerminal($"[tests] {TestSummaryText}", failed == 0 ? TermSuccessBrush : TermErrorBrush);
    }

    [RelayCommand]
    private async Task NavigateToTestAsync(TestExplorerRowViewModel? row)
    {
        if (row is null) return;
        var node = _workspaceService.EnumerateAllFiles()
            .FirstOrDefault(f => f.FullPath.Equals(row.Item.FilePath, StringComparison.OrdinalIgnoreCase));
        if (node is not null)
        {
            await OpenTreeItemAsync(new FileTreeItemViewModel(node, 0));
            ScrollToLineRequested?.Invoke(row.Item.Line);
        }
    }

    [RelayCommand]
    private void OpenNewProjectWizard()
    {
        IsNewProjectWizardOpen = true;
    }

    [RelayCommand]
    private void CloseNewProjectWizard()
    {
        IsNewProjectWizardOpen = false;
    }

    [RelayCommand]
    private void SelectProjectTemplate(string? templateName)
    {
        if (Enum.TryParse<ProjectTemplateKind>(templateName, ignoreCase: true, out var kind))
        {
            SelectedProjectTemplate = kind;
        }
    }

    [RelayCommand]
    private async Task CreateNewProjectAsync()
    {
        if (string.IsNullOrWhiteSpace(NewProjectName) || string.IsNullOrWhiteSpace(NewProjectTargetDir))
        {
            return;
        }

        try
        {
            var result = _projectScaffolder.CreateProject(NewProjectTargetDir, NewProjectName, SelectedProjectTemplate);
            IsNewProjectWizardOpen = false;
            await OpenWorkspaceDirectoryAsync(result.ProjectDirectory);
            AppendOutputAndTerminal($"[wizard] created {SelectedProjectTemplate} at {result.ProjectDirectory}", TermSuccessBrush);
        }
        catch (Exception ex)
        {
            AppendOutputAndTerminal($"[wizard] error: {ex.Message}", TermErrorBrush);
        }
    }

    private void DisposeStages5To8()
    {
        _liveServer.Dispose();
        _debugManager.Dispose();
        _languageIntelligence.Dispose();
        _pluginManager.Dispose();
    }
}

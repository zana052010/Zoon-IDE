using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoon.Compilers.Cpp;
using Zoon.Compilers.Orchestration;
using Zoon.Compilers.Toolchains;
using Zoon.Core.Ai;
using Zoon.Core.Ai.Agent;
using Zoon.Core.Commands;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Core.Settings;
using Zoon.Core.Toolchains;
using Zoon.Core.Workspace;
using Zoon.Debugger.Protocol;
using Zoon.Debugger.Session;
using Zoon.Editor.Margins;
using Zoon.Editor.Search;
using Zoon.Git.Services;
using Zoon.Lsp.Orchestration;
using Zoon.Lsp.Protocol;
using Zoon.Plugins.Loader;
using Zoon.Plugins.Packages;
using Zoon.Plugins.Scaffolding;
using Zoon.Plugins.Testing;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;
using Zoon.Terminal.Ansi;
using Zoon.Terminal.Emulation;
using Zoon.Terminal.Pty;
using Zoon.WebStudio.Colors;
using Zoon.WebStudio.Emmet;
using Zoon.WebStudio.Http;
using Zoon.WebStudio.LiveServer;

namespace Zoon.App.ViewModels;

public enum SidebarSection
{
    Explorer = 0,
    Search = 1,
    SourceControl = 2,
    Extensions = 3,
    Settings = 4
}

public enum BottomPanelTab
{
    Terminal = 0,
    Problems = 1,
    Output = 2,
    Debug = 3,
    WebStudio = 4
}

public enum EditorSplitMode
{
    None = 0,
    Vertical = 1,
    Horizontal = 2
}

public enum ExplorerPromptMode
{
    None = 0,
    NewFile = 1,
    NewFolder = 2,
    Rename = 3
}

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly WorkspaceService _workspaceService;
    private readonly DocumentService _documentService;
    private readonly SettingsService _settingsService;
    private readonly ToolchainManager _toolchainManager;
    private readonly CommandRegistry _commandRegistry;
    private readonly IAiProvider _aiProvider;
    private readonly WorkspaceToolExecutor _workspaceToolExecutor;
    private readonly AutonomousAgentOrchestrator _agentOrchestrator;
    private readonly IEventBus _eventBus;
    private readonly CompilerOrchestrator _compilerOrchestrator;
    private readonly CppToolchainCompiler _cppCompiler;
    private readonly PortableToolchainInstaller _toolchainInstaller;
    private readonly PtySessionFactory _ptyFactory;
    private readonly LanguageIntelligenceService _languageIntelligence;
    private readonly ZoonLiveServer _liveServer;
    private readonly HttpRestClientService _httpClient;
    private readonly DebugSessionManager _debugManager;
    private readonly GitService _gitService;
    private readonly PluginManager _pluginManager;
    private readonly ProjectScaffolder _projectScaffolder;
    private readonly PackageManagerService _packageManager;
    private readonly TestExplorerService _testExplorer;
    private readonly IServiceProvider _serviceProvider;
    private readonly IDisposable _diagnosticsSubscription;

    private readonly Dictionary<string, bool> _expandedFolders = new(StringComparer.OrdinalIgnoreCase);

    private string? _explorerPromptTargetParent;
    private WorkspaceNode? _explorerPromptRenameNode;
    private IReadOnlyList<SearchMatch> _currentSearchMatches = [];
    private int _activeSearchMatchIndex = -1;
    private string? _customDiffCompareTitle;
    private string? _customDiffOriginalText;
    private int _terminalTabCounter = 1;
    private bool _disposed;

    // Strict Monochrome Terminal Palette (Zero Green / Zero Blue / Zero Red)
    private static readonly IBrush TermDefaultBrush = SolidColorBrush.Parse("#B8B8B8");
    private static readonly IBrush TermCommandBrush = SolidColorBrush.Parse("#F2F2F2");
    private static readonly IBrush TermSuccessBrush = SolidColorBrush.Parse("#E5E5E5");
    private static readonly IBrush TermInfoBrush = SolidColorBrush.Parse("#A3A3A3");
    private static readonly IBrush TermErrorBrush = SolidColorBrush.Parse("#D4D4D4");
    private static readonly IBrush TermMutedBrush = SolidColorBrush.Parse("#737373");

    public ObservableCollection<FileTreeItemViewModel> VisibleTreeItems { get; } = [];
    public ObservableCollection<EditorTabViewModel> OpenTabs { get; } = [];
    public ObservableCollection<TerminalTabViewModel> TerminalTabs { get; } = [];
    public ObservableCollection<TerminalLineViewModel> OutputLines { get; } = [];
    public ObservableCollection<ProblemRowViewModel> Problems { get; } = [];
    public ObservableCollection<ChatMessageViewModel> ChatMessages { get; } = [];
    public ObservableCollection<CompilerStatusViewModel> Compilers { get; } = [];
    public ObservableCollection<WorkspaceSearchHitViewModel> SearchResults { get; } = [];
    public ObservableCollection<CommandPaletteEntryViewModel> FilteredCommands { get; } = [];

    [ObservableProperty]
    private TerminalTabViewModel _activeTerminalTab = new("terminal") { IsActive = true };

    [ObservableProperty]
    private bool _isBuilding;

    [ObservableProperty]
    private bool _isInstallingToolchain;

    [ObservableProperty]
    private bool _terminalMonochromeMode;

    [ObservableProperty]
    private bool _useBuiltInZoonShell;

    [ObservableProperty]
    private bool _isTerminalFindOpen;

    [ObservableProperty]
    private string _terminalFindQuery = string.Empty;

    [ObservableProperty]
    private string _terminalFindStatus = string.Empty;

    [ObservableProperty]
    private SidebarSection _activeSidebar = SidebarSection.Explorer;

    [ObservableProperty]
    private BottomPanelTab _activeBottomTab = BottomPanelTab.Terminal;

    [ObservableProperty]
    private EditorSplitMode _splitMode = EditorSplitMode.None;

    [ObservableProperty]
    private bool _isDiffModeOpen;

    [ObservableProperty]
    private bool _isFindBarOpen;

    [ObservableProperty]
    private bool _isReplaceVisible;

    [ObservableProperty]
    private string _findQuery = string.Empty;

    [ObservableProperty]
    private string _replaceQuery = string.Empty;

    [ObservableProperty]
    private bool _findMatchCase;

    [ObservableProperty]
    private bool _findWholeWord;

    [ObservableProperty]
    private bool _findUseRegex;

    [ObservableProperty]
    private string _findStatusText = string.Empty;

    [ObservableProperty]
    private ExplorerPromptMode _explorerPromptMode = ExplorerPromptMode.None;

    [ObservableProperty]
    private string _explorerPromptText = string.Empty;

    [ObservableProperty]
    private string _explorerPromptError = string.Empty;

    [ObservableProperty]
    private bool _isTerminalVisible = true;

    [ObservableProperty]
    private bool _isAiAgentVisible = true;

    [ObservableProperty]
    private bool _isCommandPaletteOpen;

    [ObservableProperty]
    private string _commandPaletteQuery = string.Empty;

    [ObservableProperty]
    private string _workspaceSearchQuery = string.Empty;

    [ObservableProperty]
    private string _gitBranch = "main";

    [ObservableProperty]
    private string _terminalHeader = "terminal";

    [ObservableProperty]
    private string _aiPromptInput = string.Empty;

    [ObservableProperty]
    private bool _isAiStreaming;

    [ObservableProperty]
    private string _aiStatusText = "Connected";

    [ObservableProperty]
    private EditorTabViewModel? _activeTab;

    [ObservableProperty]
    private EditorTabViewModel? _secondaryTab;

    [ObservableProperty]
    private string _activeDocumentContent = string.Empty;

    [ObservableProperty]
    private string _activeBreadcrumbFolder = "src";

    [ObservableProperty]
    private string _activeBreadcrumbFile = "App.tsx";

    [ObservableProperty]
    private Geometry _activeLanguageIcon = Zoon.App.Icons.MonochromeIconGeometries.ReactAtom;

    [ObservableProperty]
    private string _activeCompilerSummary = "Embedded Roslyn · Clang · Web";

    [ObservableProperty]
    private double _editorFontSize = 13.0;

    [ObservableProperty]
    private double _liquidGlassIntensity = 0.92;

    [ObservableProperty]
    private string _aiProviderName = "Ollama";

    [ObservableProperty]
    private string _aiEndpoint = "http://localhost:11434";

    [ObservableProperty]
    private string _aiModel = "qwen2.5-coder";

    [ObservableProperty]
    private string _aiApiKey = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "Zoon IDE готов";

    public event Action<OpenDocument?>? ActiveDocumentSwitched;
    public event Action<OpenDocument?>? SecondaryDocumentSwitched;
    public event Action<OpenDocument>? DocumentContentReplacedExternally;
    public event Action<IReadOnlyList<SearchMatch>, int, bool>? FindMatchesUpdated;
    public event Action<string, string?, string?>? DiffViewUpdated;
    public event Action<int>? ScrollToLineRequested;
    public event Action? RequestFocusFindInput;
    public event Action? RequestFocusExplorerPrompt;
    public event Action? RequestFocusTerminal;
    public event Action? RequestFocusTerminalFindInput;
    public event Action? RequestTerminalFindNext;
    public event Action? RequestTerminalFindPrevious;
    public event Action? RequestFoldAll;
    public event Action? RequestUnfoldAll;
    public event Func<Task<string?>>? RequestOpenFolderDialog;
    public event Func<string, Task<string?>>? RequestSaveFileDialog;
    public event Func<Task<string?>>? RequestOpenPluginFileDialog;

    public string SidebarTitle => ActiveSidebar switch
    {
        SidebarSection.Explorer => "EXPLORER",
        SidebarSection.Search => "SEARCH",
        SidebarSection.SourceControl => "SOURCE CONTROL",
        SidebarSection.Extensions => "PLUGINS",
        SidebarSection.Settings => "SETTINGS",
        _ => "EXPLORER"
    };

    public bool HasOpenWorkspace => _workspaceService.HasOpenWorkspace;
    public bool HasNoOpenWorkspace => !_workspaceService.HasOpenWorkspace;
    public bool HasRealWorkspace => _workspaceService.HasRealWorkspace;

    public string? RecentWorkspacePath
    {
        get
        {
            var path = _settingsService.Current.LastWorkspacePath;
            return !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? path : null;
        }
    }

    public bool HasRecentWorkspace => RecentWorkspacePath is not null;

    public string RecentWorkspaceLabel
    {
        get
        {
            var path = RecentWorkspacePath;
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            var folderName = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrWhiteSpace(folderName) ? path : $"Недавний: {folderName}";
        }
    }

    public bool IsExplorerActive => ActiveSidebar == SidebarSection.Explorer;
    public bool IsSearchActive => ActiveSidebar == SidebarSection.Search;
    public bool IsGitActive => ActiveSidebar == SidebarSection.SourceControl;
    public bool IsExtensionsActive => ActiveSidebar == SidebarSection.Extensions;
    public bool IsSettingsActive => ActiveSidebar == SidebarSection.Settings;

    public bool IsTerminalTabActive => ActiveBottomTab == BottomPanelTab.Terminal;
    public bool IsProblemsTabActive => ActiveBottomTab == BottomPanelTab.Problems;
    public bool IsOutputTabActive => ActiveBottomTab == BottomPanelTab.Output;
    public bool IsDebugTabActive => ActiveBottomTab == BottomPanelTab.Debug;
    public bool IsWebStudioTabActive => ActiveBottomTab == BottomPanelTab.WebStudio;

    public bool HasActiveTab => ActiveTab is not null;
    public bool HasNoActiveTab => ActiveTab is null;
    public bool ShowCodeEditorPanes => ActiveTab is not null && !IsDiffModeOpen;
    public bool IsSplitActive => SplitMode != EditorSplitMode.None;
    public bool IsExplorerPromptOpen => ExplorerPromptMode != ExplorerPromptMode.None;
    public bool HasExplorerPromptError => !string.IsNullOrEmpty(ExplorerPromptError);
    public string ExplorerPromptPlaceholder => ExplorerPromptMode switch
    {
        ExplorerPromptMode.NewFile => "Имя файла (например: App.cs)...",
        ExplorerPromptMode.NewFolder => "Имя новой папки...",
        ExplorerPromptMode.Rename => "Новое имя...",
        _ => string.Empty
    };

    public string SecondaryHeaderText => SecondaryTab is null
        ? string.Empty
        : $"{SecondaryTab.RelativePath}";

    public bool IsSearchEmpty => SearchResults.Count == 0;
    public bool IsOpenedWorkspaceEmpty => HasOpenWorkspace && VisibleTreeItems.Count == 0;
    public bool HasVisibleWorkspaceItems => HasOpenWorkspace && VisibleTreeItems.Count > 0;
    public string OpenedWorkspaceName => _workspaceService.CurrentAnalysis?.Name ?? string.Empty;
    public string SearchEmptyHint => WorkspaceSearchQuery.Trim().Length < 2
        ? "Введите минимум 2 символа для поиска по файлам"
        : "Совпадений в рабочей области не найдено";
    public bool IsAiChatEmpty => ChatMessages.Count == 0;
    public bool IsCommandPaletteEmpty => FilteredCommands.Count == 0;
    public bool HasNoProblems => Problems.Count == 0;
    public bool HasProblems => Problems.Count > 0;
    public string ProblemsTabLabel => Problems.Count > 0 ? $"Problems ({Problems.Count})" : "Problems";
    public bool HasMultipleTerminalTabs => TerminalTabs.Count > 1;
    public bool IsActiveTerminalLivePty => ActiveTerminalTab.IsLivePty;
    public TerminalBuffer ActiveTerminalBuffer => ActiveTerminalTab.Buffer;
    public IPtySession? ActiveTerminalSession => ActiveTerminalTab.Session;
    public bool CanInstallToolchains => !IsInstallingToolchain;
    public TerminalShellKind PreferredShellKind => UseBuiltInZoonShell
        ? TerminalShellKind.ZoonBuiltIn
        : TerminalShellKind.SystemPty;

    public MainWindowViewModel(
        WorkspaceService workspaceService,
        DocumentService documentService,
        SettingsService settingsService,
        ToolchainManager toolchainManager,
        CommandRegistry commandRegistry,
        IAiProvider aiProvider,
        WorkspaceToolExecutor workspaceToolExecutor,
        AutonomousAgentOrchestrator agentOrchestrator,
        IEventBus eventBus,
        CompilerOrchestrator compilerOrchestrator,
        CppToolchainCompiler cppCompiler,
        PortableToolchainInstaller toolchainInstaller,
        PtySessionFactory ptyFactory,
        LanguageIntelligenceService languageIntelligence,
        ZoonLiveServer liveServer,
        HttpRestClientService httpClient,
        DebugSessionManager debugManager,
        GitService gitService,
        PluginManager pluginManager,
        ProjectScaffolder projectScaffolder,
        PackageManagerService packageManager,
        TestExplorerService testExplorer,
        IServiceProvider serviceProvider)
    {
        _workspaceService = workspaceService;
        _documentService = documentService;
        _settingsService = settingsService;
        _toolchainManager = toolchainManager;
        _commandRegistry = commandRegistry;
        _aiProvider = aiProvider;
        _workspaceToolExecutor = workspaceToolExecutor;
        _agentOrchestrator = agentOrchestrator;
        _eventBus = eventBus;
        _compilerOrchestrator = compilerOrchestrator;
        _cppCompiler = cppCompiler;
        _toolchainInstaller = toolchainInstaller;
        _ptyFactory = ptyFactory;
        _languageIntelligence = languageIntelligence;
        _liveServer = liveServer;
        _httpClient = httpClient;
        _debugManager = debugManager;
        _gitService = gitService;
        _pluginManager = pluginManager;
        _projectScaffolder = projectScaffolder;
        _packageManager = packageManager;
        _testExplorer = testExplorer;
        _serviceProvider = serviceProvider;

        var settings = _settingsService.Load();
        _editorFontSize = settings.EditorFontSize;
        _liquidGlassIntensity = settings.LiquidGlassIntensity;
        _terminalMonochromeMode = settings.TerminalMonochromeMode;
        _useBuiltInZoonShell = settings.TerminalDefaultShell.Equals("ZoonShell", StringComparison.OrdinalIgnoreCase);
        _aiProviderName = settings.AiProvider;
        _aiEndpoint = settings.AiEndpoint;
        _aiModel = settings.AiModel;
        _aiApiKey = settings.AiApiKey ?? string.Empty;

        TerminalTabs.Add(_activeTerminalTab);

        ChatMessages.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsAiChatEmpty));
        SearchResults.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsSearchEmpty));
        FilteredCommands.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsCommandPaletteEmpty));
        Problems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoProblems));
            OnPropertyChanged(nameof(HasProblems));
            OnPropertyChanged(nameof(ProblemsTabLabel));
        };
        TerminalTabs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMultipleTerminalTabs));
        VisibleTreeItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsOpenedWorkspaceEmpty));
            OnPropertyChanged(nameof(HasVisibleWorkspaceItems));
        };

        _diagnosticsSubscription = _eventBus.Subscribe<DiagnosticsUpdatedEvent>(OnDiagnosticsUpdated);

        RegisterBuiltInCommands();
        RegisterAutonomousAgentCommands();
        InitializeWindowLayout();
        InitializeAiProviders();
        InitializeStages5To8();
        LoadCompilersQuiet();
        SeedInitialTerminalAndAi();
    }

    public void LoadDemoWorkspace()
    {
        InitializeStarterWorkspace();
        NotifyWorkspaceStateChanged();
    }

    private void NotifyWorkspaceStateChanged()
    {
        OnPropertyChanged(nameof(HasOpenWorkspace));
        OnPropertyChanged(nameof(HasNoOpenWorkspace));
        OnPropertyChanged(nameof(HasRealWorkspace));
        OnPropertyChanged(nameof(IsOpenedWorkspaceEmpty));
        OnPropertyChanged(nameof(HasVisibleWorkspaceItems));
        OnPropertyChanged(nameof(OpenedWorkspaceName));
        OnPropertyChanged(nameof(RecentWorkspacePath));
        OnPropertyChanged(nameof(HasRecentWorkspace));
        OnPropertyChanged(nameof(RecentWorkspaceLabel));
        OnPropertyChanged(nameof(PackagesEmptyHint));
    }

    partial void OnActiveTerminalTabChanged(TerminalTabViewModel value)
    {
        foreach (var tab in TerminalTabs)
        {
            tab.IsActive = ReferenceEquals(tab, value);
        }

        TerminalHeader = value.Title;
        OnPropertyChanged(nameof(ActiveTerminalBuffer));
        OnPropertyChanged(nameof(ActiveTerminalSession));
        OnPropertyChanged(nameof(IsActiveTerminalLivePty));
    }

    partial void OnIsInstallingToolchainChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInstallToolchains));
    }

    partial void OnActiveSidebarChanged(SidebarSection value)
    {
        OnPropertyChanged(nameof(SidebarTitle));
        OnPropertyChanged(nameof(IsExplorerActive));
        OnPropertyChanged(nameof(IsSearchActive));
        OnPropertyChanged(nameof(IsGitActive));
        OnPropertyChanged(nameof(IsExtensionsActive));
        OnPropertyChanged(nameof(IsSettingsActive));
    }

    partial void OnActiveBottomTabChanged(BottomPanelTab value)
    {
        OnPropertyChanged(nameof(IsTerminalTabActive));
        OnPropertyChanged(nameof(IsProblemsTabActive));
        OnPropertyChanged(nameof(IsOutputTabActive));
        OnPropertyChanged(nameof(IsDebugTabActive));
        OnPropertyChanged(nameof(IsWebStudioTabActive));
    }

    partial void OnActiveTabChanged(EditorTabViewModel? value)
    {
        OnPropertyChanged(nameof(HasActiveTab));
        OnPropertyChanged(nameof(HasNoActiveTab));
        OnPropertyChanged(nameof(ShowCodeEditorPanes));
    }

    partial void OnSecondaryTabChanged(EditorTabViewModel? value)
    {
        OnPropertyChanged(nameof(SecondaryHeaderText));
        SecondaryDocumentSwitched?.Invoke(value?.Document);
    }

    partial void OnSplitModeChanged(EditorSplitMode value)
    {
        OnPropertyChanged(nameof(IsSplitActive));
        if (value != EditorSplitMode.None && SecondaryTab is null)
        {
            SecondaryTab = OpenTabs.FirstOrDefault(t => !ReferenceEquals(t, ActiveTab)) ?? ActiveTab;
        }
    }

    partial void OnIsDiffModeOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCodeEditorPanes));
        if (value)
        {
            RefreshDiffView();
        }
    }

    partial void OnExplorerPromptModeChanged(ExplorerPromptMode value)
    {
        OnPropertyChanged(nameof(IsExplorerPromptOpen));
        OnPropertyChanged(nameof(ExplorerPromptPlaceholder));
    }

    partial void OnExplorerPromptErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasExplorerPromptError));
    }

    partial void OnFindQueryChanged(string value) => RunInFileSearch(scrollToActive: true);
    partial void OnFindMatchCaseChanged(bool value) => RunInFileSearch(scrollToActive: true);
    partial void OnFindWholeWordChanged(bool value) => RunInFileSearch(scrollToActive: true);
    partial void OnFindUseRegexChanged(bool value) => RunInFileSearch(scrollToActive: true);

    partial void OnCommandPaletteQueryChanged(string value) => RebuildCommandPalette();

    partial void OnWorkspaceSearchQueryChanged(string value)
    {
        RunWorkspaceSearch(value);
        OnPropertyChanged(nameof(SearchEmptyHint));
    }

    private void InitializeStarterWorkspace()
    {
        var analysis = _workspaceService.LoadStarterWorkspace();
        GitBranch = analysis.GitBranch;

        _expandedFolders["src"] = true;
        _expandedFolders["src/components"] = true;
        _expandedFolders["native"] = false;
        RebuildVisibleTree();

        var starterOrder = new[] { "src/App.tsx", "src/theme.css", "src/agent.ts" };
        var files = _workspaceService.EnumerateAllFiles().ToList();

        foreach (var rel in starterOrder)
        {
            var node = files.FirstOrDefault(f => f.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase));
            if (node is not null)
            {
                _ = OpenNodeSync(node, activate: rel == "src/App.tsx");
            }
        }

        var appTab = OpenTabs.FirstOrDefault(t => t.FileName.Equals("App.tsx", StringComparison.OrdinalIgnoreCase));
        if (appTab is not null)
        {
            ActivateTab(appTab);
        }
    }

    private async Task OpenNodeSync(WorkspaceNode node, bool activate)
    {
        var doc = await _documentService.OpenAsync(node);
        var existingTab = OpenTabs.FirstOrDefault(t => t.Id == doc.Id);
        if (existingTab is null)
        {
            existingTab = new EditorTabViewModel(doc);
            OpenTabs.Add(existingTab);
        }

        if (activate)
        {
            ActivateTab(existingTab);
        }
    }

    public async Task OpenWorkspaceDirectoryAsync(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            StatusMessage = $"Папка не найдена: {directoryPath}";
            return;
        }

        try
        {
            var fullPath = Path.GetFullPath(directoryPath);
            _documentService.ClearAll();
            OpenTabs.Clear();
            ActiveTab = null;
            SecondaryTab = null;
            SplitMode = EditorSplitMode.None;
            IsDiffModeOpen = false;
            ActiveDocumentContent = string.Empty;
            ActiveDocumentSwitched?.Invoke(null);
            _expandedFolders.Clear();

            var analysis = _workspaceService.OpenDirectory(fullPath);
            GitBranch = analysis.GitBranch;
            TerminalHeader = $"terminal - {analysis.Name}";
            ActiveSidebar = SidebarSection.Explorer;
            IsExplorerVisible = true;

            foreach (var root in _workspaceService.RootNodes.Where(n => n.IsDirectory).Take(2))
            {
                _expandedFolders[root.RelativePath] = true;
            }

            RebuildVisibleTree();
            if (ActiveTerminalTab.Session is { IsRunning: true } activeSession)
            {
                activeSession.WriteLine($"cd \"{fullPath}\"");
            }
            else
            {
                AppendTerminal($"$ cd \"{fullPath}\"", TermCommandBrush);
            }
            AppendOutputAndTerminal($"[zoon] opened {analysis.Name} · detected: {analysis.PrimaryKind}", TermSuccessBrush);

            var firstFile = _workspaceService.EnumerateAllFiles().FirstOrDefault();
            if (firstFile is not null)
            {
                await OpenTreeItemAsync(VisibleTreeItems.FirstOrDefault(i => i.Node.FullPath == firstFile.FullPath)
                    ?? new FileTreeItemViewModel(firstFile, 0));
            }

            _settingsService.Current.LastWorkspacePath = fullPath;
            try
            {
                _settingsService.Save();
            }
            catch
            {
                // Ignore read-only config directory errors
            }

            StatusMessage = $"Открыт проект: {analysis.Name}";
            NotifyWorkspaceStateChanged();
            RefreshWorkspacePackages();
            if (analysis.DetectedStacks.Any(s => s is ProjectKind.CppCMake or ProjectKind.CSingleFile))
            {
                _ = _languageIntelligence.InitializeCppWorkspaceAsync(fullPath);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Ошибка открытия папки: {ex.Message}";
            AppendOutputAndTerminal($"[zoon] open folder error: {ex.Message}", TermErrorBrush);
        }
    }

    [RelayCommand]
    private async Task OpenRecentWorkspaceAsync()
    {
        var recent = RecentWorkspacePath;
        if (!string.IsNullOrWhiteSpace(recent))
        {
            await OpenWorkspaceDirectoryAsync(recent);
        }
    }

    [RelayCommand]
    private void CloseWorkspace()
    {
        _documentService.ClearAll();
        OpenTabs.Clear();
        ActiveTab = null;
        SecondaryTab = null;
        SplitMode = EditorSplitMode.None;
        IsDiffModeOpen = false;
        ActiveDocumentContent = string.Empty;
        ActiveDocumentSwitched?.Invoke(null);
        _expandedFolders.Clear();
        _workspaceService.CloseWorkspace();
        VisibleTreeItems.Clear();
        WorkspacePackages.Clear();
        GitStagedChanges.Clear();
        GitUnstagedChanges.Clear();
        TerminalHeader = ActiveTerminalTab.Title;
        StatusMessage = "Проект закрыт";
        NotifyWorkspaceStateChanged();
    }

    [RelayCommand]
    private void CreateScratchFile()
    {
        var doc = _documentService.CreateUntitled();
        var tab = new EditorTabViewModel(doc);
        OpenTabs.Add(tab);
        ActivateTab(tab);
        StatusMessage = $"Создан черновик {doc.FileName}";
    }

    public async Task OpenExternalFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        var doc = await _documentService.OpenFileFromDiskAsync(filePath);
        var existingTab = OpenTabs.FirstOrDefault(t => t.Id == doc.Id);
        if (existingTab is null)
        {
            existingTab = new EditorTabViewModel(doc);
            OpenTabs.Add(existingTab);
        }

        ActivateTab(existingTab);
    }

    private void RebuildVisibleTree()
    {
        VisibleTreeItems.Clear();
        var activePath = ActiveTab?.Document.FullPath;
        AppendTreeRecursive(_workspaceService.RootNodes, 0, activePath);
    }

    private void AppendTreeRecursive(IEnumerable<WorkspaceNode> nodes, int depth, string? activePath)
    {
        foreach (var node in nodes)
        {
            var expanded = node.IsDirectory && _expandedFolders.TryGetValue(node.RelativePath, out var isExp) && isExp;
            var vm = new FileTreeItemViewModel(node, depth, expanded)
            {
                IsSelected = !node.IsDirectory && string.Equals(node.FullPath, activePath, StringComparison.OrdinalIgnoreCase)
            };

            VisibleTreeItems.Add(vm);
            if (node.IsDirectory && expanded)
            {
                AppendTreeRecursive(node.Children, depth + 1, activePath);
            }
        }
    }

    // ==================== EXPLORER FILE CRUD (New File / New Folder / Rename / Delete) ====================

    [RelayCommand]
    private void BeginNewFile(FileTreeItemViewModel? contextItem = null)
    {
        ActiveSidebar = SidebarSection.Explorer;
        _explorerPromptTargetParent = ResolveTargetDirectory(contextItem);
        _explorerPromptRenameNode = null;
        ExplorerPromptError = string.Empty;
        ExplorerPromptText = string.Empty;
        ExplorerPromptMode = ExplorerPromptMode.NewFile;
        RequestFocusExplorerPrompt?.Invoke();
    }

    [RelayCommand]
    private void BeginNewFolder(FileTreeItemViewModel? contextItem = null)
    {
        ActiveSidebar = SidebarSection.Explorer;
        _explorerPromptTargetParent = ResolveTargetDirectory(contextItem);
        _explorerPromptRenameNode = null;
        ExplorerPromptError = string.Empty;
        ExplorerPromptText = string.Empty;
        ExplorerPromptMode = ExplorerPromptMode.NewFolder;
        RequestFocusExplorerPrompt?.Invoke();
    }

    [RelayCommand]
    private void BeginRenameNode(FileTreeItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        ActiveSidebar = SidebarSection.Explorer;
        _explorerPromptRenameNode = item.Node;
        _explorerPromptTargetParent = null;
        ExplorerPromptError = string.Empty;
        ExplorerPromptText = item.Name;
        ExplorerPromptMode = ExplorerPromptMode.Rename;
        RequestFocusExplorerPrompt?.Invoke();
    }

    [RelayCommand]
    private async Task ConfirmExplorerPromptAsync()
    {
        var input = ExplorerPromptText.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            CancelExplorerPrompt();
            return;
        }

        try
        {
            switch (ExplorerPromptMode)
            {
                case ExplorerPromptMode.NewFile:
                {
                    if (!_workspaceService.HasOpenWorkspace)
                    {
                        var untitled = _documentService.CreateUntitled(input);
                        var tab = new EditorTabViewModel(untitled);
                        OpenTabs.Add(tab);
                        ActivateTab(tab);
                        AppendTerminal($"[zoon] created untitled buffer {untitled.FileName}", TermSuccessBrush);
                        break;
                    }

                    var created = _workspaceService.CreateFile(_explorerPromptTargetParent, input);
                    if (!string.IsNullOrWhiteSpace(_explorerPromptTargetParent))
                    {
                        _expandedFolders[_explorerPromptTargetParent] = true;
                    }
                    RebuildVisibleTree();
                    await OpenNodeSync(created, activate: true);
                    AppendTerminal($"[zoon] created file {created.RelativePath}", TermSuccessBrush);
                    break;
                }
                case ExplorerPromptMode.NewFolder:
                {
                    if (!_workspaceService.HasOpenWorkspace)
                    {
                        ExplorerPromptError = "Сначала откройте папку проекта (Ctrl+O) или создайте проект (Ctrl+Shift+N).";
                        return;
                    }

                    var created = _workspaceService.CreateFolder(_explorerPromptTargetParent, input);
                    if (!string.IsNullOrWhiteSpace(_explorerPromptTargetParent))
                    {
                        _expandedFolders[_explorerPromptTargetParent] = true;
                    }
                    _expandedFolders[created.RelativePath] = true;
                    RebuildVisibleTree();
                    AppendTerminal($"[zoon] created folder {created.RelativePath}/", TermSuccessBrush);
                    break;
                }
                case ExplorerPromptMode.Rename when _explorerPromptRenameNode is not null:
                {
                    var oldFull = _explorerPromptRenameNode.FullPath;
                    var renamed = _workspaceService.RenameNode(_explorerPromptRenameNode, input);
                    _documentService.UpdateDocumentPath(oldFull, renamed);

                    // Refresh open tab metadata cleanly
                    var affectedTab = OpenTabs.FirstOrDefault(t => t.Document.FullPath.Equals(renamed.FullPath, StringComparison.OrdinalIgnoreCase));
                    if (affectedTab is not null)
                    {
                        var idx = OpenTabs.IndexOf(affectedTab);
                        var wasActive = ReferenceEquals(ActiveTab, affectedTab);
                        var rebuiltTab = new EditorTabViewModel(affectedTab.Document) { IsActive = wasActive };
                        OpenTabs[idx] = rebuiltTab;
                        if (wasActive)
                        {
                            ActivateTab(rebuiltTab);
                        }
                    }

                    RebuildVisibleTree();
                    AppendTerminal($"[zoon] renamed -> {renamed.RelativePath}", TermSuccessBrush);
                    break;
                }
            }

            CancelExplorerPrompt();
        }
        catch (Exception ex)
        {
            ExplorerPromptError = ex.Message;
        }
    }

    [RelayCommand]
    private void CancelExplorerPrompt()
    {
        ExplorerPromptMode = ExplorerPromptMode.None;
        ExplorerPromptText = string.Empty;
        ExplorerPromptError = string.Empty;
        _explorerPromptRenameNode = null;
        _explorerPromptTargetParent = null;
    }

    [RelayCommand]
    private void DeleteNode(FileTreeItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            var path = item.Node.FullPath;
            var rel = item.RelativePath;
            _workspaceService.DeleteNode(item.Node);
            _documentService.CloseByPathPrefix(path);

            foreach (var tab in OpenTabs.Where(t =>
                         t.Document.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                         t.Document.FullPath.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase) ||
                         t.Document.FullPath.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                OpenTabs.Remove(tab);
                if (ReferenceEquals(SecondaryTab, tab))
                {
                    SecondaryTab = OpenTabs.FirstOrDefault();
                }
            }

            if (ActiveTab is not null && !OpenTabs.Contains(ActiveTab))
            {
                var next = OpenTabs.FirstOrDefault();
                if (next is not null)
                {
                    ActivateTab(next);
                }
                else
                {
                    ActiveTab = null;
                    ActiveDocumentContent = string.Empty;
                    ActiveDocumentSwitched?.Invoke(null);
                }
            }

            RebuildVisibleTree();
            AppendTerminal($"[zoon] deleted {rel}", TermMutedBrush);
        }
        catch (Exception ex)
        {
            AppendTerminal($"[zoon] delete error: {ex.Message}", TermErrorBrush);
        }
    }

    private string? ResolveTargetDirectory(FileTreeItemViewModel? contextItem)
    {
        if (contextItem is null)
        {
            if (ActiveTab is not null)
            {
                var rel = ActiveTab.RelativePath;
                var slash = rel.LastIndexOf('/');
                return slash > 0 ? rel[..slash] : null;
            }
            return null;
        }

        if (contextItem.IsDirectory)
        {
            return contextItem.RelativePath;
        }

        var idx = contextItem.RelativePath.LastIndexOf('/');
        return idx > 0 ? contextItem.RelativePath[..idx] : null;
    }

    // ==================== TABS, SPLIT VIEW & DIFF VIEWER ====================

    [RelayCommand]
    private async Task OpenTreeItemAsync(FileTreeItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (item.IsDirectory)
        {
            var next = !item.IsExpanded;
            _expandedFolders[item.RelativePath] = next;
            RebuildVisibleTree();
            return;
        }

        var doc = await _documentService.OpenAsync(item.Node);
        var tab = OpenTabs.FirstOrDefault(t => t.Id == doc.Id);
        if (tab is null)
        {
            tab = new EditorTabViewModel(doc);
            OpenTabs.Add(tab);
        }

        ActivateTab(tab);
    }

    [RelayCommand]
    private void ActivateTab(EditorTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        foreach (var t in OpenTabs)
        {
            t.IsActive = ReferenceEquals(t, tab);
        }

        ActiveTab = tab;
        _customDiffCompareTitle = null;
        _customDiffOriginalText = null;
        _documentService.SetActive(tab.Document);
        ActiveDocumentContent = tab.Document.Content;

        var segments = tab.Document.BreadcrumbSegments;
        ActiveBreadcrumbFolder = segments.Count > 1 ? string.Join(" › ", segments.Take(segments.Count - 1)) : "workspace";
        ActiveBreadcrumbFile = tab.FileName;
        ActiveLanguageIcon = tab.IconGeometry;

        var compiler = _toolchainManager.DiscoverForLanguage(tab.Document.Language.Id);
        ActiveCompilerSummary = $"{tab.LanguageName} · {compiler.DisplayName}";

        foreach (var item in VisibleTreeItems)
        {
            item.IsSelected = !item.IsDirectory &&
                              string.Equals(item.Node.FullPath, tab.Document.FullPath, StringComparison.OrdinalIgnoreCase);
        }

        ActiveDocumentSwitched?.Invoke(tab.Document);
        OnActiveTabUpdatedForStages5To8(tab.Document);

        if (IsFindBarOpen && !string.IsNullOrEmpty(FindQuery))
        {
            RunInFileSearch(scrollToActive: false);
        }

        if (IsDiffModeOpen)
        {
            RefreshDiffView();
        }
    }

    [RelayCommand]
    private void OpenInSecondaryPane(EditorTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        IsDiffModeOpen = false;
        SecondaryTab = tab;
        if (SplitMode == EditorSplitMode.None)
        {
            SplitMode = EditorSplitMode.Vertical;
        }
    }

    [RelayCommand]
    private void CycleSplitMode()
    {
        if (ActiveTab is null)
        {
            return;
        }

        IsDiffModeOpen = false;
        SplitMode = SplitMode switch
        {
            EditorSplitMode.None => EditorSplitMode.Vertical,
            EditorSplitMode.Vertical => EditorSplitMode.Horizontal,
            _ => EditorSplitMode.None
        };

        if (SplitMode != EditorSplitMode.None)
        {
            SecondaryTab ??= OpenTabs.FirstOrDefault(t => !ReferenceEquals(t, ActiveTab)) ?? ActiveTab;
            SecondaryDocumentSwitched?.Invoke(SecondaryTab?.Document);
        }
    }

    [RelayCommand]
    private void ToggleDiffMode()
    {
        if (ActiveTab is null)
        {
            return;
        }

        _customDiffCompareTitle = null;
        _customDiffOriginalText = null;
        IsDiffModeOpen = !IsDiffModeOpen;
    }

    [RelayCommand]
    private async Task CompareFileWithActiveAsync(FileTreeItemViewModel? item)
    {
        if (item is null || item.IsDirectory || ActiveTab is null)
        {
            return;
        }

        string compareText;
        try
        {
            compareText = item.Node.FullPath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase)
                ? (item.Node.VirtualContent ?? string.Empty)
                : await File.ReadAllTextAsync(item.Node.FullPath);
        }
        catch
        {
            return;
        }

        _customDiffCompareTitle = $"Diff — {item.RelativePath} ↔ {ActiveTab.RelativePath}";
        _customDiffOriginalText = compareText;
        IsDiffModeOpen = true;
        RefreshDiffView();
    }

    private void RefreshDiffView()
    {
        if (ActiveTab is null)
        {
            return;
        }

        var title = _customDiffCompareTitle ?? $"Diff — {ActiveTab.FileName} (сохранённая версия ↔ текущий буфер)";
        var original = _customDiffOriginalText ?? ActiveTab.Document.OriginalContent;
        DiffViewUpdated?.Invoke(title, original, ActiveTab.Document.Content);
    }

    [RelayCommand]
    private void CloseOtherTabs(EditorTabViewModel? keepTab)
    {
        var target = keepTab ?? ActiveTab;
        if (target is null)
        {
            return;
        }

        foreach (var tab in OpenTabs.Where(t => !ReferenceEquals(t, target)).ToList())
        {
            CloseTab(tab);
        }
    }

    [RelayCommand]
    private void CloseTab(EditorTabViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        var wasActive = ReferenceEquals(ActiveTab, tab);
        var wasSecondary = ReferenceEquals(SecondaryTab, tab);
        OpenTabs.Remove(tab);
        _documentService.Close(tab.Document);

        if (wasSecondary)
        {
            SecondaryTab = OpenTabs.FirstOrDefault(t => !ReferenceEquals(t, ActiveTab)) ?? OpenTabs.FirstOrDefault();
            if (SecondaryTab is null)
            {
                SplitMode = EditorSplitMode.None;
            }
        }

        if (wasActive)
        {
            var next = OpenTabs.FirstOrDefault(t => t.Document == _documentService.ActiveDocument) ?? OpenTabs.FirstOrDefault();
            if (next is not null)
            {
                ActivateTab(next);
            }
            else
            {
                ActiveTab = null;
                IsDiffModeOpen = false;
                SplitMode = EditorSplitMode.None;
                ActiveDocumentContent = string.Empty;
                ActiveDocumentSwitched?.Invoke(null);
            }
        }
    }

    public void OnDocumentTextEdited(OpenDocument doc, string newText)
    {
        _documentService.UpdateContent(doc, newText);

        var matchingTab = OpenTabs.FirstOrDefault(t => t.Document == doc);
        if (matchingTab is not null)
        {
            matchingTab.IsDirty = doc.IsDirty;
        }

        if (ActiveTab?.Document == doc)
        {
            ActiveDocumentContent = newText;
            if (IsFindBarOpen && !string.IsNullOrEmpty(FindQuery))
            {
                RunInFileSearch(scrollToActive: false);
            }
            if (IsDiffModeOpen)
            {
                RefreshDiffView();
            }
            UpdateEditorGutterDiffForActiveDocument();
        }
    }

    public void OnEditorTextChanged(string newText)
    {
        if (ActiveTab is null)
        {
            return;
        }

        OnDocumentTextEdited(ActiveTab.Document, newText);
    }

    [RelayCommand]
    private async Task SaveActiveDocumentAsync()
    {
        if (ActiveTab is null)
        {
            return;
        }

        if (ActiveTab.Document.IsUntitled && RequestSaveFileDialog is not null)
        {
            var chosenPath = await RequestSaveFileDialog.Invoke(ActiveTab.FileName);
            if (string.IsNullOrWhiteSpace(chosenPath))
            {
                return;
            }

            await _documentService.SaveAsAsync(ActiveTab.Document, chosenPath);
            var idx = OpenTabs.IndexOf(ActiveTab);
            var rebuilt = new EditorTabViewModel(ActiveTab.Document) { IsActive = true };
            if (idx >= 0)
            {
                OpenTabs[idx] = rebuilt;
            }
            ActivateTab(rebuilt);
            StatusMessage = $"Сохранено: {rebuilt.FileName}";
            AppendTerminal($"[zoon] saved {rebuilt.Document.FullPath}", TermSuccessBrush);
            await OnActiveDocumentSavedStages5To8Async(rebuilt.Document);
            return;
        }

        await _documentService.SaveAsync(ActiveTab.Document);
        ActiveTab.IsDirty = false;
        StatusMessage = $"Сохранено: {ActiveTab.FileName}";
        AppendTerminal($"[zoon] saved {ActiveTab.RelativePath}", TermSuccessBrush);

        if (IsDiffModeOpen)
        {
            RefreshDiffView();
        }
        await OnActiveDocumentSavedStages5To8Async(ActiveTab.Document);
    }

    [RelayCommand]
    private async Task SaveAllDocumentsAsync()
    {
        var count = await _documentService.SaveAllAsync();
        foreach (var tab in OpenTabs)
        {
            tab.IsDirty = tab.Document.IsDirty;
        }

        StatusMessage = count > 0 ? $"Сохранено файлов: {count}" : "Все файлы уже сохранены";
        if (count > 0)
        {
            AppendTerminal($"[zoon] saved {count} file(s)", TermSuccessBrush);
        }

        if (IsDiffModeOpen)
        {
            RefreshDiffView();
        }
        if (ActiveTab is not null)
        {
            await OnActiveDocumentSavedStages5To8Async(ActiveTab.Document);
        }
    }

    // ==================== IN-FILE FIND & REPLACE (Ctrl+F / Ctrl+H) ====================

    [RelayCommand]
    private void OpenFindBar()
    {
        IsDiffModeOpen = false;
        IsFindBarOpen = true;
        IsReplaceVisible = false;
        RequestFocusFindInput?.Invoke();
        RunInFileSearch(scrollToActive: true);
    }

    [RelayCommand]
    private void OpenReplaceBar()
    {
        IsDiffModeOpen = false;
        IsFindBarOpen = true;
        IsReplaceVisible = true;
        RequestFocusFindInput?.Invoke();
        RunInFileSearch(scrollToActive: true);
    }

    [RelayCommand]
    private void CloseFindBar()
    {
        IsFindBarOpen = false;
        _currentSearchMatches = [];
        _activeSearchMatchIndex = -1;
        FindStatusText = string.Empty;
        FindMatchesUpdated?.Invoke([], -1, false);
    }

    [RelayCommand]
    private void ToggleReplaceRow() => IsReplaceVisible = !IsReplaceVisible;

    [RelayCommand]
    private void ToggleFindMatchCase() => FindMatchCase = !FindMatchCase;

    [RelayCommand]
    private void ToggleFindWholeWord() => FindWholeWord = !FindWholeWord;

    [RelayCommand]
    private void ToggleFindRegex() => FindUseRegex = !FindUseRegex;

    [RelayCommand]
    private void FindNextMatch()
    {
        if (_currentSearchMatches.Count == 0)
        {
            RunInFileSearch(scrollToActive: true);
            return;
        }

        _activeSearchMatchIndex = (_activeSearchMatchIndex + 1) % _currentSearchMatches.Count;
        FindStatusText = $"{_activeSearchMatchIndex + 1} / {_currentSearchMatches.Count}";
        FindMatchesUpdated?.Invoke(_currentSearchMatches, _activeSearchMatchIndex, true);
    }

    [RelayCommand]
    private void FindPreviousMatch()
    {
        if (_currentSearchMatches.Count == 0)
        {
            RunInFileSearch(scrollToActive: true);
            return;
        }

        _activeSearchMatchIndex = (_activeSearchMatchIndex - 1 + _currentSearchMatches.Count) % _currentSearchMatches.Count;
        FindStatusText = $"{_activeSearchMatchIndex + 1} / {_currentSearchMatches.Count}";
        FindMatchesUpdated?.Invoke(_currentSearchMatches, _activeSearchMatchIndex, true);
    }

    [RelayCommand]
    private void ReplaceCurrentMatch()
    {
        if (ActiveTab is null || _currentSearchMatches.Count == 0 || _activeSearchMatchIndex < 0)
        {
            return;
        }

        var match = _currentSearchMatches[_activeSearchMatchIndex];
        var options = new SearchOptions(FindMatchCase, FindWholeWord, FindUseRegex);
        var updated = DocumentSearchEngine.ReplaceSingle(ActiveTab.Document.Content, match, ReplaceQuery, options);

        OnDocumentTextEdited(ActiveTab.Document, updated);
        DocumentContentReplacedExternally?.Invoke(ActiveTab.Document);
        RunInFileSearch(scrollToActive: true);
    }

    [RelayCommand]
    private void ReplaceAllMatches()
    {
        if (ActiveTab is null || string.IsNullOrEmpty(FindQuery))
        {
            return;
        }

        var options = new SearchOptions(FindMatchCase, FindWholeWord, FindUseRegex);
        var (newText, replacedCount, error) = DocumentSearchEngine.ReplaceAll(
            ActiveTab.Document.Content, FindQuery, ReplaceQuery, options);

        if (error is not null)
        {
            FindStatusText = error;
            return;
        }

        if (replacedCount > 0)
        {
            OnDocumentTextEdited(ActiveTab.Document, newText);
            DocumentContentReplacedExternally?.Invoke(ActiveTab.Document);
            AppendTerminal($"[zoon] replaced {replacedCount} occurrence(s) in {ActiveTab.FileName}", TermSuccessBrush);
        }

        RunInFileSearch(scrollToActive: false);
    }

    private void RunInFileSearch(bool scrollToActive)
    {
        if (ActiveTab is null || string.IsNullOrEmpty(FindQuery))
        {
            _currentSearchMatches = [];
            _activeSearchMatchIndex = -1;
            FindStatusText = string.Empty;
            FindMatchesUpdated?.Invoke([], -1, false);
            return;
        }

        var options = new SearchOptions(FindMatchCase, FindWholeWord, FindUseRegex);
        var result = DocumentSearchEngine.FindAll(ActiveTab.Document.Content, FindQuery, options);

        if (result.ErrorMessage is not null)
        {
            _currentSearchMatches = [];
            _activeSearchMatchIndex = -1;
            FindStatusText = "Regex!";
            FindMatchesUpdated?.Invoke([], -1, false);
            return;
        }

        _currentSearchMatches = result.Matches;
        if (_currentSearchMatches.Count == 0)
        {
            _activeSearchMatchIndex = -1;
            FindStatusText = "0 / 0";
            FindMatchesUpdated?.Invoke([], -1, false);
            return;
        }

        _activeSearchMatchIndex = Math.Clamp(_activeSearchMatchIndex, 0, _currentSearchMatches.Count - 1);
        FindStatusText = $"{_activeSearchMatchIndex + 1} / {_currentSearchMatches.Count}";
        FindMatchesUpdated?.Invoke(_currentSearchMatches, _activeSearchMatchIndex, scrollToActive);
    }

    // ==================== WORKSPACE, TERMINAL, AI & COMMANDS ====================

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        // On Linux (especially Wayland compositors like Niri/Hyprland/Sway & AppImage),
        // xdg-desktop-portal-gnome frequently fails with "Delegated FileChooser call failed: Remote peer disconnected".
        // Open Zoon's instant built-in Dark Monochrome Liquid Glass folder browser directly (with an optional System Dialog button inside).
        if (OperatingSystem.IsLinux() || RequestOpenFolderDialog is null)
        {
            OpenBuiltInFolderBrowser(FolderBrowserTargetKind.OpenWorkspace);
            return;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            var path = await RequestOpenFolderDialog.Invoke();
            sw.Stop();

            if (!string.IsNullOrWhiteSpace(path))
            {
                await OpenWorkspaceDirectoryAsync(path);
                return;
            }

            // If the native OS dialog returned empty almost instantaneously, fall back to built-in Liquid Glass browser.
            if (sw.ElapsedMilliseconds < 200)
            {
                OpenBuiltInFolderBrowser(FolderBrowserTargetKind.OpenWorkspace);
            }
        }
        catch
        {
            OpenBuiltInFolderBrowser(FolderBrowserTargetKind.OpenWorkspace);
        }
    }

    [RelayCommand]
    private void SelectSidebar(string? sectionName)
    {
        if (Enum.TryParse<SidebarSection>(sectionName, ignoreCase: true, out var section))
        {
            ActiveSidebar = section;
            IsExplorerVisible = true;
            try
            {
                if (section == SidebarSection.Extensions)
                {
                    LoadCompilersQuiet();
                    RefreshPluginsAndSnippets();
                    RefreshWorkspacePackages();
                }
                else if (section == SidebarSection.SourceControl)
                {
                    _ = RefreshGitStatusAsync();
                }
                else if (section == SidebarSection.Search && ActiveSearchSubTab == SearchSubTab.Tests)
                {
                    DiscoverWorkspaceTests();
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Ошибка обновления панели: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void SelectBottomTab(string? tabName)
    {
        if (Enum.TryParse<BottomPanelTab>(tabName, ignoreCase: true, out var tab))
        {
            ActiveBottomTab = tab;
        }
    }

    [RelayCommand]
    private void ToggleTerminal() => IsTerminalVisible = !IsTerminalVisible;

    [RelayCommand]
    private void ToggleAiAgent() => IsAiAgentVisible = !IsAiAgentVisible;

    [RelayCommand]
    private void OpenCommandPalette()
    {
        CommandPaletteQuery = string.Empty;
        RebuildCommandPalette();
        IsCommandPaletteOpen = true;
    }

    [RelayCommand]
    private void CloseCommandPalette() => IsCommandPaletteOpen = false;

    [RelayCommand]
    private async Task ExecutePaletteEntryAsync(CommandPaletteEntryViewModel? entry)
    {
        if (entry is null)
        {
            return;
        }

        IsCommandPaletteOpen = false;
        await entry.ExecuteAsync(CancellationToken.None);
    }

    private void LoadCompilersQuiet()
    {
        Compilers.Clear();
        foreach (var info in _toolchainManager.DiscoverAll())
        {
            Compilers.Add(CompilerStatusViewModel.FromInfo(info));
        }
    }

    [RelayCommand]
    private void RefreshCompilers()
    {
        LoadCompilersQuiet();
        AppendTerminal($"[zoon] toolchains refreshed ({_toolchainManager.RuntimeIdentifier})", TermInfoBrush);
    }

    [RelayCommand]
    private void SyncGitStatus()
    {
        AppendTerminal($"$ git status -sb ({GitBranch})", TermCommandBrush);
        AppendTerminal($"[git] branch {GitBranch} · workspace synced", TermSuccessBrush);
    }

    // ==================== EMBEDDED COMPILERS, PROBLEMS & PORTABLE TOOLCHAINS ====================

    [RelayCommand]
    private async Task RunActiveFileAsync() => await ExecuteCompileAsync(runAfterCompile: true);

    [RelayCommand]
    private async Task BuildActiveFileAsync() => await ExecuteCompileAsync(runAfterCompile: false);

    [RelayCommand]
    private async Task BuildCMakeProjectAsync()
    {
        if (IsBuilding)
        {
            return;
        }

        var root = _workspaceService.IsDemoWorkspace
            ? Environment.CurrentDirectory
            : (_workspaceService.CurrentAnalysis?.RootPath ?? Environment.CurrentDirectory);

        if (!File.Exists(Path.Combine(root, "CMakeLists.txt")))
        {
            AppendTerminal("[cmake] файл CMakeLists.txt не найден в корне проекта", TermMutedBrush);
            return;
        }

        IsTerminalVisible = true;
        ActiveBottomTab = BottomPanelTab.Output;
        IsBuilding = true;
        StatusMessage = "Сборка CMake...";

        try
        {
            AppendOutputAndTerminal($"$ cmake -S \"{root}\" -B build -DCMAKE_EXPORT_COMPILE_COMMANDS=ON", TermCommandBrush);
            var result = await _cppCompiler.BuildCMakeProjectAsync(root);
            _eventBus.Publish(new DiagnosticsUpdatedEvent(result.Diagnostics));
            RenderCompilationResult("CMake", result);
        }
        finally
        {
            IsBuilding = false;
        }
    }

    private async Task ExecuteCompileAsync(bool runAfterCompile)
    {
        if (ActiveTab is null || IsBuilding)
        {
            return;
        }

        IsTerminalVisible = true;
        IsBuilding = true;

        var doc = ActiveTab.Document;
        var modeLabel = runAfterCompile ? "run" : "build";
        StatusMessage = runAfterCompile ? $"Сборка и запуск {doc.FileName}..." : $"Компиляция {doc.FileName}...";
        AppendOutputAndTerminal($"$ zoon {modeLabel} {doc.RelativePath}", TermCommandBrush);

        try
        {
            var result = await _compilerOrchestrator.CompileDocumentAsync(doc, runAfterCompile);
            RenderCompilationResult(doc.FileName, result);

            if (!result.Success && result.Diagnostics.Count > 0)
            {
                ActiveBottomTab = BottomPanelTab.Problems;
            }
            else
            {
                ActiveBottomTab = BottomPanelTab.Terminal;
            }
        }
        catch (Exception ex)
        {
            AppendOutputAndTerminal($"[compiler error] {ex.Message}", TermErrorBrush);
            StatusMessage = $"Ошибка компиляции: {doc.FileName}";
        }
        finally
        {
            IsBuilding = false;
        }
    }

    private void RenderCompilationResult(string targetName, CompilationResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            foreach (var rawLine in result.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                var clean = AnsiTextParser.StripAnsi(rawLine);
                if (!string.IsNullOrEmpty(clean))
                {
                    AppendOutputAndTerminal(clean, TermDefaultBrush);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            foreach (var rawLine in result.StandardError.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                var clean = AnsiTextParser.StripAnsi(rawLine);
                if (!string.IsNullOrEmpty(clean))
                {
                    AppendOutputAndTerminal(clean, TermErrorBrush);
                }
            }
        }

        var ms = (int)result.Elapsed.TotalMilliseconds;
        var errCount = result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        var warnCount = result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning);

        if (result.Success)
        {
            var summary = warnCount > 0
                ? $"[zoon] {targetName} OK · {warnCount} warn ({ms} ms)"
                : $"[zoon] {targetName} OK ({ms} ms)";
            AppendOutputAndTerminal(summary, TermSuccessBrush);
            StatusMessage = $"{targetName}: успешно ({ms} мс)";
        }
        else
        {
            AppendOutputAndTerminal($"[zoon] {targetName} failed (exit {result.ExitCode}) · {errCount} err, {warnCount} warn ({ms} ms)", TermErrorBrush);
            StatusMessage = $"{targetName}: ошибок {errCount}";
        }
    }

    private void OnDiagnosticsUpdated(DiagnosticsUpdatedEvent evt)
    {
        RunOnUi(() =>
        {
            Problems.Clear();
            foreach (var diag in evt.Diagnostics)
            {
                Problems.Add(ProblemRowViewModel.FromDiagnostic(diag));
            }
            NotifyEditorDiagnostics();
        });
    }

    [RelayCommand]
    private async Task NavigateToProblemAsync(ProblemRowViewModel? problem)
    {
        if (problem is null)
        {
            return;
        }

        var targetPath = problem.Diagnostic.FilePath;
        IsDiffModeOpen = false;

        var openTab = OpenTabs.FirstOrDefault(t =>
            t.Document.FullPath.Equals(targetPath, StringComparison.OrdinalIgnoreCase) ||
            t.RelativePath.Equals(targetPath, StringComparison.OrdinalIgnoreCase) ||
            t.FileName.Equals(Path.GetFileName(targetPath), StringComparison.OrdinalIgnoreCase));

        if (openTab is not null)
        {
            ActivateTab(openTab);
            ScrollToLineRequested?.Invoke(problem.Diagnostic.Line);
            return;
        }

        var node = _workspaceService.EnumerateAllFiles().FirstOrDefault(f =>
            f.FullPath.Equals(targetPath, StringComparison.OrdinalIgnoreCase) ||
            f.RelativePath.Equals(targetPath, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(Path.GetFileName(targetPath), StringComparison.OrdinalIgnoreCase));

        if (node is not null)
        {
            await OpenTreeItemAsync(new FileTreeItemViewModel(node, 0));
            ScrollToLineRequested?.Invoke(problem.Diagnostic.Line);
        }
    }

    [RelayCommand]
    private async Task InstallZigToolchainAsync() => await InstallPortableToolchainAsync(PortableToolchainPackage.ZigCpp);

    [RelayCommand]
    private async Task InstallBunToolchainAsync() => await InstallPortableToolchainAsync(PortableToolchainPackage.BunWeb);

    private async Task InstallPortableToolchainAsync(PortableToolchainPackage package)
    {
        if (IsInstallingToolchain)
        {
            return;
        }

        IsInstallingToolchain = true;
        IsTerminalVisible = true;
        ActiveBottomTab = BottomPanelTab.Terminal;

        var progress = new Progress<string>(msg => RunOnUi(() => AppendOutputAndTerminal(msg, TermInfoBrush)));
        try
        {
            await _toolchainInstaller.InstallAsync(package, progress);
            RefreshCompilers();
            StatusMessage = $"Тулчейн {package} установлен";
        }
        catch (Exception ex)
        {
            AppendOutputAndTerminal($"[toolchain] ошибка установки: {ex.Message}", TermErrorBrush);
            StatusMessage = "Ошибка установки тулчейна";
        }
        finally
        {
            IsInstallingToolchain = false;
        }
    }

    // ==================== MULTI-TAB EMBEDDED VS CODE TERMINAL (PTY + ZOON SHELL) ====================

    [RelayCommand]
    private void NewTerminalTab() => CreateAndStartTerminalTab(PreferredShellKind);

    [RelayCommand]
    private void NewSystemPtyTab() => CreateAndStartTerminalTab(TerminalShellKind.SystemPty);

    [RelayCommand]
    private void NewZoonShellTab() => CreateAndStartTerminalTab(TerminalShellKind.ZoonBuiltIn);

    private void CreateAndStartTerminalTab(TerminalShellKind shellKind)
    {
        IsTerminalVisible = true;
        ActiveBottomTab = BottomPanelTab.Terminal;

        _terminalTabCounter++;
        var defaultTitle = shellKind == TerminalShellKind.ZoonBuiltIn ? $"zoon-sh #{_terminalTabCounter}" : $"shell #{_terminalTabCounter}";
        var tab = new TerminalTabViewModel(defaultTitle);
        TerminalTabs.Add(tab);
        ActiveTerminalTab = tab;

        StartPtyOnTab(tab, shellKind);
        RequestFocusTerminal?.Invoke();
    }

    [RelayCommand]
    private void SelectTerminalTab(TerminalTabViewModel? tab)
    {
        if (tab is null || !TerminalTabs.Contains(tab))
        {
            return;
        }

        ActiveTerminalTab = tab;
        ActiveBottomTab = BottomPanelTab.Terminal;
        RequestFocusTerminal?.Invoke();
    }

    [RelayCommand]
    private void CloseTerminalTab(TerminalTabViewModel? tab)
    {
        if (tab is null || TerminalTabs.Count <= 1)
        {
            return;
        }

        var wasActive = ReferenceEquals(ActiveTerminalTab, tab);
        TerminalTabs.Remove(tab);
        tab.Dispose();

        if (wasActive)
        {
            ActiveTerminalTab = TerminalTabs[^1];
        }
    }

    [RelayCommand]
    private void SendTerminalInterrupt()
    {
        if (ActiveTerminalTab.Session is { IsRunning: true } session)
        {
            session.SendInterrupt();
        }
    }

    [RelayCommand]
    private void ToggleTerminalFind()
    {
        IsTerminalVisible = true;
        ActiveBottomTab = BottomPanelTab.Terminal;
        IsTerminalFindOpen = !IsTerminalFindOpen;
        if (IsTerminalFindOpen)
        {
            RequestFocusTerminalFindInput?.Invoke();
        }
        else
        {
            TerminalFindQuery = string.Empty;
            TerminalFindStatus = string.Empty;
            RequestFocusTerminal?.Invoke();
        }
    }

    [RelayCommand]
    private void CloseTerminalFind()
    {
        IsTerminalFindOpen = false;
        TerminalFindQuery = string.Empty;
        TerminalFindStatus = string.Empty;
        RequestFocusTerminal?.Invoke();
    }

    [RelayCommand]
    private void TerminalFindNext() => RequestTerminalFindNext?.Invoke();

    [RelayCommand]
    private void TerminalFindPrevious() => RequestTerminalFindPrevious?.Invoke();

    [RelayCommand]
    private void ToggleTerminalMonochrome()
    {
        TerminalMonochromeMode = !TerminalMonochromeMode;
        _settingsService.Current.TerminalMonochromeMode = TerminalMonochromeMode;
        _settingsService.Save();
    }

    public async Task HandleTerminalLinkAsync(TerminalLinkHit link)
    {
        if (link.Kind == TerminalLinkKind.Url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(link.Target) { UseShellExecute = true });
            }
            catch
            {
                StatusMessage = $"Не удалось открыть ссылку: {link.Target}";
            }
            return;
        }

        IsDiffModeOpen = false;
        var target = link.Target;
        var targetFileName = Path.GetFileName(target);

        var openTab = OpenTabs.FirstOrDefault(t =>
            t.Document.FullPath.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            t.RelativePath.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            t.FileName.Equals(targetFileName, StringComparison.OrdinalIgnoreCase));

        if (openTab is not null)
        {
            ActivateTab(openTab);
            if (link.Line is > 0) ScrollToLineRequested?.Invoke(link.Line.Value);
            return;
        }

        var node = _workspaceService.EnumerateAllFiles().FirstOrDefault(f =>
            f.FullPath.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            f.RelativePath.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            f.Name.Equals(targetFileName, StringComparison.OrdinalIgnoreCase));

        if (node is not null)
        {
            await OpenTreeItemAsync(new FileTreeItemViewModel(node, 0));
            if (link.Line is > 0) ScrollToLineRequested?.Invoke(link.Line.Value);
            return;
        }

        var resolvedDisk = Path.IsPathRooted(target)
            ? target
            : Path.GetFullPath(Path.Combine(GetWorkspaceWorkingDirectory(), target));

        if (File.Exists(resolvedDisk))
        {
            var extNode = new WorkspaceNode
            {
                Name = Path.GetFileName(resolvedDisk),
                FullPath = resolvedDisk,
                RelativePath = Path.GetFileName(resolvedDisk),
                IsDirectory = false,
                Language = Zoon.Core.Languages.FileLanguageClassifier.Classify(resolvedDisk)
            };

            await OpenTreeItemAsync(new FileTreeItemViewModel(extNode, 0));
            if (link.Line is > 0) ScrollToLineRequested?.Invoke(link.Line.Value);
        }
    }

    private bool StartPtyOnTab(TerminalTabViewModel tab, TerminalShellKind shellKind)
    {
        var workingDir = GetWorkspaceWorkingDirectory();
        try
        {
            tab.Emulator.TitleChanged += title =>
            {
                RunOnUi(() =>
                {
                    tab.Title = title;
                    if (ReferenceEquals(ActiveTerminalTab, tab))
                    {
                        TerminalHeader = title;
                    }
                });
            };

            var session = _ptyFactory.CreateAndStart(
                new PtyStartOptions(
                    workingDir,
                    Columns: tab.Buffer.Columns,
                    Rows: tab.Buffer.Rows,
                    ShellKind: shellKind),
                onOutput: chunk => tab.Emulator.Feed(chunk),
                onExited: exitCode =>
                {
                    RunOnUi(() =>
                    {
                        tab.MarkExited();
                        tab.WriteSystemLine($"[process exited: {exitCode}]", "90");
                        if (ReferenceEquals(ActiveTerminalTab, tab))
                        {
                            OnPropertyChanged(nameof(IsActiveTerminalLivePty));
                        }
                    });
                });

            if (session is ZoonBuiltInShellSession builtIn)
            {
                builtIn.IdeCommandRequested += cmd =>
                {
                    RunOnUi(() =>
                    {
                        switch (cmd)
                        {
                            case "run":
                                _ = RunActiveFileAsync();
                                break;
                            case "build":
                                _ = BuildActiveFileAsync();
                                break;
                            case "toolchains":
                                RefreshCompilers();
                                break;
                        }
                    });
                };
            }

            tab.AttachSession(session);

            if (ReferenceEquals(ActiveTerminalTab, tab))
            {
                TerminalHeader = tab.Title;
                OnPropertyChanged(nameof(ActiveTerminalSession));
                OnPropertyChanged(nameof(IsActiveTerminalLivePty));
            }

            return true;
        }
        catch (Exception ex)
        {
            tab.WriteSystemLine($"[terminal] error starting shell: {ex.Message}", "31");
            return false;
        }
    }

    private string GetWorkspaceWorkingDirectory()
    {
        if (_workspaceService.HasRealWorkspace && !string.IsNullOrWhiteSpace(_workspaceService.CurrentAnalysis?.RootPath))
        {
            return _workspaceService.CurrentAnalysis.RootPath;
        }

        var cwd = Environment.CurrentDirectory;
        var root = Path.GetPathRoot(cwd);
        if (!string.IsNullOrWhiteSpace(cwd) &&
            Directory.Exists(cwd) &&
            !string.Equals(cwd, root, StringComparison.OrdinalIgnoreCase))
        {
            return cwd;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrWhiteSpace(home) && Directory.Exists(home) ? home : AppContext.BaseDirectory;
    }

    [RelayCommand]
    private void ClearTerminal()
    {
        switch (ActiveBottomTab)
        {
            case BottomPanelTab.Problems:
                Problems.Clear();
                break;
            case BottomPanelTab.Output:
                OutputLines.Clear();
                break;
            default:
                ActiveTerminalTab.Clear();
                if (ActiveTerminalTab.Session is { IsRunning: true } session)
                {
                    session.Write("\x0c"); // Ctrl+L redraws shell prompt cleanly
                }
                break;
        }
    }

    [RelayCommand]
    private void AttachActiveFileToAi()
    {
        if (ActiveTab is null)
        {
            return;
        }

        var tag = $"@{ActiveTab.FileName} ";
        if (!AiPromptInput.Contains(tag, StringComparison.OrdinalIgnoreCase))
        {
            AiPromptInput = tag + AiPromptInput;
        }
    }

    [RelayCommand]
    private async Task SendAiPromptAsync()
    {
        var prompt = AiPromptInput.Trim();
        if (string.IsNullOrWhiteSpace(prompt) || IsAiStreaming)
        {
            return;
        }

        AiPromptInput = string.Empty;
        await RunAutonomousAgentTaskAsync(prompt);
    }

    [RelayCommand]
    private void ClearAiChat()
    {
        StopAiStreaming();
        ResetAutonomousAgentState();
        ChatMessages.Clear();
    }

    [RelayCommand]
    private void SaveSettings()
    {
        _settingsService.Current.EditorFontSize = EditorFontSize;
        _settingsService.Current.LiquidGlassIntensity = LiquidGlassIntensity;
        _settingsService.Current.TerminalMonochromeMode = TerminalMonochromeMode;
        _settingsService.Current.TerminalDefaultShell = UseBuiltInZoonShell ? "ZoonShell" : "SystemPty";
        SyncActiveAiConfigToSettings(persistToDisk: true);
        StatusMessage = $"Настройки сохранены ({AiActiveBadgeText})";
        AppendTerminal($"[zoon] settings saved ({SelectedAiProvider.DisplayName} / {AiModel})", TermSuccessBrush);
    }

    [RelayCommand]
    private async Task OpenSearchHitAsync(WorkspaceSearchHitViewModel? hit)
    {
        if (hit is null)
        {
            return;
        }

        IsDiffModeOpen = false;
        await OpenTreeItemAsync(new FileTreeItemViewModel(hit.Node, 0));
        ScrollToLineRequested?.Invoke(hit.LineNumber);
    }

    private void RunWorkspaceSearch(string query)
    {
        SearchResults.Clear();
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
        {
            return;
        }

        var needle = query.Trim();
        foreach (var file in _workspaceService.EnumerateAllFiles())
        {
            string content;
            try
            {
                content = file.FullPath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase)
                    ? (file.VirtualContent ?? string.Empty)
                    : File.ReadAllText(file.FullPath);
            }
            catch
            {
                continue;
            }

            var lines = content.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    SearchResults.Add(new WorkspaceSearchHitViewModel(
                        file.Name,
                        file.RelativePath,
                        i + 1,
                        lines[i].Trim(),
                        file));

                    if (SearchResults.Count >= 60)
                    {
                        return;
                    }
                }
            }
        }
    }

    private void RegisterBuiltInCommands()
    {
        _commandRegistry.Register(new ZoonCommand("file.new", "New File...", "File", "Ctrl+N", _ => { BeginNewFile(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("file.scratch", "New Untitled Scratch File", "File", null, _ => { CreateScratchFile(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("file.newFolder", "New Folder...", "File", null, _ => { BeginNewFolder(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("file.openFolder", "Open Folder...", "File", "Ctrl+O", _ => OpenFolderAsync()));
        _commandRegistry.Register(new ZoonCommand("file.closeWorkspace", "Close Workspace Folder", "File", null, _ => { CloseWorkspace(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("file.save", "Save Active File", "File", "Ctrl+S", _ => SaveActiveDocumentAsync()));
        _commandRegistry.Register(new ZoonCommand("file.saveAll", "Save All Modified Files", "File", "Ctrl+Shift+S", _ => SaveAllDocumentsAsync()));
        _commandRegistry.Register(new ZoonCommand("edit.find", "Find in File", "Edit", "Ctrl+F", _ => { OpenFindBar(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("edit.replace", "Find and Replace in File", "Edit", "Ctrl+H", _ => { OpenReplaceBar(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("edit.foldAll", "Fold All Code Blocks", "Edit", null, _ => { RequestFoldAll?.Invoke(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("edit.unfoldAll", "Unfold All Code Blocks", "Edit", null, _ => { RequestUnfoldAll?.Invoke(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.split", "Toggle Split Editor (Vertical / Horizontal)", "View", "Ctrl+\\", _ => { CycleSplitMode(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.diff", "Toggle Diff Viewer (Saved vs Current)", "View", "Ctrl+D", _ => { ToggleDiffMode(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.terminal", "Toggle Terminal Island", "View", "Ctrl+`", _ => { ToggleTerminal(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.ai", "Toggle AI Agent Island", "View", "Ctrl+L", _ => { ToggleAiAgent(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.explorer", "Show Explorer", "View", "Ctrl+Shift+E", _ => { ActiveSidebar = SidebarSection.Explorer; return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.search", "Show Global Search", "View", "Ctrl+Shift+F", _ => { ActiveSidebar = SidebarSection.Search; return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.toolchains", "Plugins, Compilers & Packages", "Tools", null, _ => { SelectSidebar("Extensions"); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("run.start", "Compile & Run Active File", "Run", "F5", _ => RunActiveFileAsync()));
        _commandRegistry.Register(new ZoonCommand("run.build", "Build Active File (Compile Only)", "Build", "Ctrl+Shift+B", _ => BuildActiveFileAsync()));
        _commandRegistry.Register(new ZoonCommand("build.cmake", "Build CMake Project (C/C++)", "Build", null, _ => BuildCMakeProjectAsync()));
        _commandRegistry.Register(new ZoonCommand("terminal.new", "New Interactive Terminal", "Terminal", "Ctrl+Shift+`", _ => { NewTerminalTab(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("terminal.newPty", "New System PTY Shell (bash / pwsh)", "Terminal", null, _ => { NewSystemPtyTab(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("terminal.newZoonSh", "New Built-in Zoon Shell (zoon-sh)", "Terminal", null, _ => { NewZoonShellTab(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("terminal.find", "Find in Terminal", "Terminal", "Ctrl+Shift+F", _ => { ToggleTerminalFind(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("terminal.monochrome", "Toggle Terminal Monochrome Mode", "Terminal", null, _ => { ToggleTerminalMonochrome(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("view.problems", "Focus Problems Panel", "View", "Ctrl+Shift+M", _ => { IsTerminalVisible = true; ActiveBottomTab = BottomPanelTab.Problems; return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("settings.open", "Open Zoon Settings", "Preferences", "Ctrl+,", _ => { ActiveSidebar = SidebarSection.Settings; return Task.CompletedTask; }));
    }

    private void RebuildCommandPalette()
    {
        FilteredCommands.Clear();

        foreach (var cmd in _commandRegistry.Search(CommandPaletteQuery))
        {
            FilteredCommands.Add(new CommandPaletteEntryViewModel(
                cmd.Id,
                cmd.Category,
                cmd.Title,
                cmd.Shortcut,
                cmd.ExecuteAsync));
        }

        foreach (var file in _workspaceService.EnumerateAllFiles())
        {
            if (string.IsNullOrWhiteSpace(CommandPaletteQuery) ||
                CommandRegistry.ScoreFuzzy(file.RelativePath, CommandPaletteQuery) > 0)
            {
                var captured = file;
                FilteredCommands.Add(new CommandPaletteEntryViewModel(
                    $"open:{captured.RelativePath}",
                    "File",
                    captured.RelativePath,
                    captured.Language?.BadgeText,
                    _ => OpenTreeItemAsync(new FileTreeItemViewModel(captured, 0))));
            }
        }
    }

    private void SeedInitialTerminalAndAi()
    {
        // Auto-start live interactive embedded terminal (Hybrid: System PTY or Built-in Zoon Shell)
        StartPtyOnTab(ActiveTerminalTab, PreferredShellKind);
    }

    private void AppendTerminal(string text, IBrush brush)
    {
        ActiveTerminalTab.WriteSystemLine(text, MapBrushToAnsiSgr(brush));
    }

    private void AppendOutputAndTerminal(string text, IBrush brush)
    {
        ActiveTerminalTab.WriteSystemLine(text, MapBrushToAnsiSgr(brush));
        OutputLines.Add(new TerminalLineViewModel(text, brush));
        if (OutputLines.Count > 400)
        {
            OutputLines.RemoveAt(0);
        }
    }

    private static string? MapBrushToAnsiSgr(IBrush brush)
    {
        if (ReferenceEquals(brush, TermCommandBrush)) return "1";
        if (ReferenceEquals(brush, TermSuccessBrush)) return "32";
        if (ReferenceEquals(brush, TermInfoBrush)) return "36";
        if (ReferenceEquals(brush, TermErrorBrush)) return "31";
        if (ReferenceEquals(brush, TermMutedBrush)) return "90";
        return null;
    }

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingAgentApproval();
        _aiStreamCts?.Cancel();
        _aiStreamCts?.Dispose();
        _diagnosticsSubscription.Dispose();
        DisposeStages5To8();
        foreach (var tab in TerminalTabs)
        {
            tab.Dispose();
        }
    }
}

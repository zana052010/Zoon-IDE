using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Zoon.App.ViewModels;

public enum FolderBrowserTargetKind
{
    OpenWorkspace = 0,
    NewProjectParentDir = 1
}

public sealed record FolderQuickPlaceViewModel(string Label, string FullPath);

public sealed partial class FolderBrowserEntryViewModel : ObservableObject
{
    public string Name { get; }
    public string FullPath { get; }
    public string ProjectHint { get; }
    public bool HasProjectHint => !string.IsNullOrWhiteSpace(ProjectHint);

    [ObservableProperty]
    private bool _isSelected;

    public FolderBrowserEntryViewModel(string name, string fullPath, string projectHint)
    {
        Name = name;
        FullPath = fullPath;
        ProjectHint = projectHint;
    }
}

public sealed partial class MainWindowViewModel
{
    private static readonly EnumerationOptions BrowserDirEnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false
    };

    private FolderBrowserTargetKind _folderBrowserTarget = FolderBrowserTargetKind.OpenWorkspace;

    public ObservableCollection<FolderBrowserEntryViewModel> FolderBrowserEntries { get; } = [];
    public ObservableCollection<FolderQuickPlaceViewModel> FolderQuickPlaces { get; } = [];

    [ObservableProperty]
    private bool _isFolderBrowserOpen;

    [ObservableProperty]
    private string _folderBrowserTitle = "ОТКРЫТЬ ПАПКУ ПРОЕКТА";

    [ObservableProperty]
    private string _folderBrowserCurrentPath = string.Empty;

    [ObservableProperty]
    private string _folderBrowserPathInput = string.Empty;

    [ObservableProperty]
    private string _folderBrowserFilterQuery = string.Empty;

    [ObservableProperty]
    private bool _folderBrowserShowHidden;

    [ObservableProperty]
    private string _folderBrowserError = string.Empty;

    [ObservableProperty]
    private FolderBrowserEntryViewModel? _selectedBrowseFolder;

    [ObservableProperty]
    private bool _isCreatingBrowseSubfolder;

    [ObservableProperty]
    private string _newBrowseSubfolderName = string.Empty;

    public bool HasFolderBrowserError => !string.IsNullOrWhiteSpace(FolderBrowserError);
    public bool IsFolderBrowserEmpty => FolderBrowserEntries.Count == 0;

    public string FolderBrowserConfirmLabel
    {
        get
        {
            var target = SelectedBrowseFolder?.Name;
            if (!string.IsNullOrWhiteSpace(target))
            {
                return _folderBrowserTarget == FolderBrowserTargetKind.NewProjectParentDir
                    ? $"Выбрать «{target}»"
                    : $"Открыть «{target}»";
            }

            var currentName = Path.GetFileName(FolderBrowserCurrentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(currentName))
            {
                currentName = FolderBrowserCurrentPath;
            }

            return _folderBrowserTarget == FolderBrowserTargetKind.NewProjectParentDir
                ? $"Выбрать «{currentName}»"
                : $"Открыть «{currentName}»";
        }
    }

    public event Action? RequestFocusFolderBrowserInput;

    partial void OnFolderBrowserErrorChanged(string value) => OnPropertyChanged(nameof(HasFolderBrowserError));

    partial void OnFolderBrowserCurrentPathChanged(string value)
    {
        OnPropertyChanged(nameof(FolderBrowserConfirmLabel));
    }

    partial void OnSelectedBrowseFolderChanged(FolderBrowserEntryViewModel? value)
    {
        foreach (var entry in FolderBrowserEntries)
        {
            entry.IsSelected = ReferenceEquals(entry, value);
        }

        OnPropertyChanged(nameof(FolderBrowserConfirmLabel));
    }

    partial void OnFolderBrowserFilterQueryChanged(string value)
    {
        if (IsFolderBrowserOpen)
        {
            RefreshFolderBrowserListing();
        }
    }

    partial void OnFolderBrowserShowHiddenChanged(bool value)
    {
        if (IsFolderBrowserOpen)
        {
            RefreshFolderBrowserListing();
        }
    }

    public void OpenBuiltInFolderBrowser(
        FolderBrowserTargetKind target = FolderBrowserTargetKind.OpenWorkspace,
        string? initialDirectory = null)
    {
        _folderBrowserTarget = target;
        FolderBrowserTitle = target == FolderBrowserTargetKind.NewProjectParentDir
            ? "ВЫБРАТЬ ПАПКУ ДЛЯ ПРОЕКТА"
            : "ОТКРЫТЬ ПАПКУ ПРОЕКТА";

        FolderBrowserFilterQuery = string.Empty;
        FolderBrowserError = string.Empty;
        IsCreatingBrowseSubfolder = false;
        NewBrowseSubfolderName = string.Empty;

        RebuildFolderQuickPlaces();

        var startDir = ResolveInitialBrowseDirectory(initialDirectory);
        NavigateFolderBrowser(startDir);

        IsCommandPaletteOpen = false;
        IsFolderBrowserOpen = true;
        RequestFocusFolderBrowserInput?.Invoke();
    }

    [RelayCommand]
    private void BrowseNewProjectTargetDir()
    {
        OpenBuiltInFolderBrowser(FolderBrowserTargetKind.NewProjectParentDir, NewProjectTargetDir);
    }

    [RelayCommand]
    private void CloseFolderBrowser()
    {
        IsFolderBrowserOpen = false;
        IsCreatingBrowseSubfolder = false;
        FolderBrowserError = string.Empty;
    }

    [RelayCommand]
    private void NavigateFolderBrowserUp()
    {
        if (string.IsNullOrWhiteSpace(FolderBrowserCurrentPath))
        {
            return;
        }

        try
        {
            var parent = Directory.GetParent(FolderBrowserCurrentPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (parent is not null && parent.Exists)
            {
                NavigateFolderBrowser(parent.FullName);
            }
        }
        catch (Exception ex)
        {
            FolderBrowserError = ex.Message;
        }
    }

    [RelayCommand]
    private void NavigateFolderBrowserQuickPlace(FolderQuickPlaceViewModel? place)
    {
        if (place is not null && Directory.Exists(place.FullPath))
        {
            NavigateFolderBrowser(place.FullPath);
        }
    }

    [RelayCommand]
    private void ToggleFolderBrowserHidden() => FolderBrowserShowHidden = !FolderBrowserShowHidden;

    [RelayCommand]
    private void BeginCreateBrowseSubfolder()
    {
        IsCreatingBrowseSubfolder = !IsCreatingBrowseSubfolder;
        NewBrowseSubfolderName = string.Empty;
        FolderBrowserError = string.Empty;
    }

    [RelayCommand]
    private void ConfirmCreateBrowseSubfolder()
    {
        var name = NewBrowseSubfolderName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            FolderBrowserError = "Введите имя новой папки.";
            return;
        }

        if (name.Contains('/') || name.Contains('\\') || name is "." or "..")
        {
            FolderBrowserError = "Недопустимое имя папки.";
            return;
        }

        try
        {
            var targetPath = Path.Combine(FolderBrowserCurrentPath, name);
            Directory.CreateDirectory(targetPath);
            IsCreatingBrowseSubfolder = false;
            NewBrowseSubfolderName = string.Empty;
            FolderBrowserError = string.Empty;
            NavigateFolderBrowser(targetPath);
        }
        catch (Exception ex)
        {
            FolderBrowserError = $"Не удалось создать папку: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SelectBrowseFolderEntry(FolderBrowserEntryViewModel? entry)
    {
        if (entry is null)
        {
            return;
        }

        SelectedBrowseFolder = ReferenceEquals(SelectedBrowseFolder, entry) ? null : entry;
        FolderBrowserPathInput = SelectedBrowseFolder?.FullPath ?? FolderBrowserCurrentPath;
        FolderBrowserError = string.Empty;
    }

    [RelayCommand]
    private void EnterBrowseFolderEntry(FolderBrowserEntryViewModel? entry)
    {
        if (entry is null)
        {
            return;
        }

        NavigateFolderBrowser(entry.FullPath);
    }

    [RelayCommand]
    private async Task SubmitFolderBrowserPathInputAsync()
    {
        var expanded = ExpandUserPath(FolderBrowserPathInput);
        if (string.IsNullOrWhiteSpace(expanded))
        {
            FolderBrowserError = "Укажите путь к папке.";
            return;
        }

        try
        {
            var full = Path.GetFullPath(expanded);
            if (!Directory.Exists(full))
            {
                FolderBrowserError = $"Папка не найдена: {full}";
                return;
            }

            // If user pressed Enter on the exact currently displayed path (or selected folder), open it immediately!
            if (string.Equals(NormalizeDirPath(full), NormalizeDirPath(FolderBrowserCurrentPath), StringComparison.OrdinalIgnoreCase) ||
                (SelectedBrowseFolder is not null && string.Equals(NormalizeDirPath(full), NormalizeDirPath(SelectedBrowseFolder.FullPath), StringComparison.OrdinalIgnoreCase)))
            {
                await CommitSelectedBrowseDirectoryAsync(full);
                return;
            }

            NavigateFolderBrowser(full);
        }
        catch (Exception ex)
        {
            FolderBrowserError = $"Некорректный путь: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ConfirmFolderBrowserSelectionAsync()
    {
        var candidate = SelectedBrowseFolder?.FullPath;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            var expanded = ExpandUserPath(FolderBrowserPathInput);
            if (!string.IsNullOrWhiteSpace(expanded) && Directory.Exists(expanded))
            {
                candidate = Path.GetFullPath(expanded);
            }
            else
            {
                candidate = FolderBrowserCurrentPath;
            }
        }

        if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
        {
            FolderBrowserError = "Выберите существующую папку.";
            return;
        }

        await CommitSelectedBrowseDirectoryAsync(candidate);
    }

    [RelayCommand]
    private async Task UseSystemFolderDialogFromBrowserAsync()
    {
        if (RequestOpenFolderDialog is null)
        {
            FolderBrowserError = "Системный диалог ОС недоступен в текущей среде.";
            return;
        }

        try
        {
            var sw = Stopwatch.StartNew();
            var path = await RequestOpenFolderDialog.Invoke();
            sw.Stop();

            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                await CommitSelectedBrowseDirectoryAsync(path);
                return;
            }

            if (sw.ElapsedMilliseconds < 250)
            {
                FolderBrowserError = "Системный портал ОС не открылся (xdg-desktop-portal) — выберите папку прямо здесь.";
            }
        }
        catch (Exception ex)
        {
            FolderBrowserError = $"Системный диалог ОС недоступен: {ex.Message}";
        }
    }

    private async Task CommitSelectedBrowseDirectoryAsync(string directoryPath)
    {
        var full = Path.GetFullPath(directoryPath);
        IsFolderBrowserOpen = false;
        FolderBrowserError = string.Empty;

        if (_folderBrowserTarget == FolderBrowserTargetKind.NewProjectParentDir)
        {
            NewProjectTargetDir = full;
            StatusMessage = $"Папка для нового проекта: {full}";
            return;
        }

        await OpenWorkspaceDirectoryAsync(full);
    }

    public void NavigateFolderBrowser(string directoryPath)
    {
        try
        {
            var full = Path.GetFullPath(ExpandUserPath(directoryPath));
            if (!Directory.Exists(full))
            {
                FolderBrowserError = $"Папка не найдена: {full}";
                return;
            }

            FolderBrowserCurrentPath = full;
            FolderBrowserPathInput = full;
            SelectedBrowseFolder = null;
            FolderBrowserError = string.Empty;
            RefreshFolderBrowserListing();
        }
        catch (Exception ex)
        {
            FolderBrowserError = $"Нет доступа к папке: {ex.Message}";
        }
    }

    private void RefreshFolderBrowserListing()
    {
        FolderBrowserEntries.Clear();
        SelectedBrowseFolder = null;

        if (string.IsNullOrWhiteSpace(FolderBrowserCurrentPath) || !Directory.Exists(FolderBrowserCurrentPath))
        {
            OnPropertyChanged(nameof(IsFolderBrowserEmpty));
            return;
        }

        var filter = FolderBrowserFilterQuery.Trim();
        try
        {
            var dirs = Directory.EnumerateDirectories(FolderBrowserCurrentPath, "*", BrowserDirEnumOptions)
                .Select(d => new DirectoryInfo(d))
                .Where(di => FolderBrowserShowHidden || !di.Name.StartsWith('.'))
                .Where(di => string.IsNullOrWhiteSpace(filter) || di.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(di => di.Name, StringComparer.OrdinalIgnoreCase)
                .Take(250);

            foreach (var di in dirs)
            {
                FolderBrowserEntries.Add(new FolderBrowserEntryViewModel(
                    di.Name,
                    di.FullName,
                    DetectQuickProjectHint(di.FullName)));
            }
        }
        catch (Exception ex)
        {
            FolderBrowserError = $"Ошибка чтения каталога: {ex.Message}";
        }

        OnPropertyChanged(nameof(IsFolderBrowserEmpty));
    }

    private void RebuildFolderQuickPlaces()
    {
        FolderQuickPlaces.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string label, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (Directory.Exists(full) && seen.Add(NormalizeDirPath(full)))
                {
                    FolderQuickPlaces.Add(new FolderQuickPlaceViewModel(label, full));
                }
            }
            catch
            {
                // Ignore invalid paths
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        TryAdd("~ Дом", home);

        if (_workspaceService.HasRealWorkspace && _workspaceService.CurrentAnalysis?.RootPath is { } openRoot)
        {
            TryAdd("Текущий проект", openRoot);
        }

        if (!string.IsNullOrWhiteSpace(RecentWorkspacePath))
        {
            var recentName = Path.GetFileName(RecentWorkspacePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            TryAdd(string.IsNullOrWhiteSpace(recentName) ? "Недавний" : $"Недавний: {recentName}", RecentWorkspacePath);
        }

        TryAdd("Рабочий стол", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        TryAdd("Документы", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        if (!string.IsNullOrWhiteSpace(home))
        {
            TryAdd("Projects", Path.Combine(home, "Projects"));
            TryAdd("Загрузки", Path.Combine(home, "Downloads"));
        }

        TryAdd("Корень /", Path.GetPathRoot(home) ?? "/");
    }

    private string ResolveInitialBrowseDirectory(string? preferred)
    {
        foreach (var candidate in new[]
                 {
                     preferred,
                     _workspaceService.HasRealWorkspace ? _workspaceService.CurrentAnalysis?.RootPath : null,
                     RecentWorkspacePath,
                     Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     Environment.CurrentDirectory
                 })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var expanded = ExpandUserPath(candidate);
            if (Directory.Exists(expanded))
            {
                return Path.GetFullPath(expanded);
            }
        }

        return Path.GetPathRoot(Environment.CurrentDirectory) ?? "/";
    }

    private static string ExpandUserPath(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, trimmed[2..]);
        }

        return trimmed;
    }

    private static string NormalizeDirPath(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string DetectQuickProjectHint(string dirPath)
    {
        try
        {
            if (File.Exists(Path.Combine(dirPath, "CMakeLists.txt"))) return "C/C++";
            if (File.Exists(Path.Combine(dirPath, "package.json"))) return "Web";
            if (File.Exists(Path.Combine(dirPath, "Cargo.toml"))) return "Rust";
            if (Directory.EnumerateFiles(dirPath, "*.sln*", BrowserDirEnumOptions).Any() ||
                Directory.EnumerateFiles(dirPath, "*.csproj", BrowserDirEnumOptions).Any())
            {
                return "C#";
            }
            if (File.Exists(Path.Combine(dirPath, "index.html"))) return "Web";
            if (Directory.Exists(Path.Combine(dirPath, ".git"))) return "Git";
        }
        catch
        {
            // Ignore unreadable directories
        }

        return string.Empty;
    }
}

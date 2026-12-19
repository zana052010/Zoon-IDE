using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoon.Core.Commands;
using Zoon.Core.Settings;
using Zoon.Sdk.Models;

namespace Zoon.App.ViewModels;

public enum WorkspacePanelId
{
    Explorer = 0,
    Editor = 1,
    Terminal = 2,
    AiAgent = 3
}

public enum PanelPlacementMode
{
    DockLeft = 0,
    DockTop = 1,
    DockBottom = 2,
    DockRight = 3,
    Floating = 4,
    DetachedWindow = 5,
    Hidden = 6
}

public sealed class WorkspacePanelLayoutState
{
    public WorkspacePanelId PanelId { get; init; }
    public PanelPlacementMode DefaultDockMode { get; init; }
    public PanelPlacementMode Mode { get; set; }
    public PanelPlacementMode LastVisibleMode { get; set; }
    public double FloatingX { get; set; }
    public double FloatingY { get; set; }
    public double FloatingWidth { get; set; }
    public double FloatingHeight { get; set; }
    public int ZIndex { get; set; } = 1;
}

public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<WorkspacePanelId, WorkspacePanelLayoutState> _panelLayouts = new();
    private int _floatingZCounter = 10;
    private bool _isSyncingPanelVisibility;

    [ObservableProperty]
    private bool _isExplorerVisible = true;

    [ObservableProperty]
    private bool _isEditorVisible = true;

    public event Action? WindowLayoutChanged;

    public IReadOnlyDictionary<WorkspacePanelId, WorkspacePanelLayoutState> PanelLayouts => _panelLayouts;

    public bool IsFreeCanvasMode =>
        _panelLayouts.Values.Any(p => p.Mode != PanelPlacementMode.Hidden) &&
        _panelLayouts.Values.Where(p => p.Mode != PanelPlacementMode.Hidden)
            .All(p => p.Mode is PanelPlacementMode.Floating or PanelPlacementMode.DetachedWindow);

    private void InitializeWindowLayout()
    {
        SeedDefaultPanelStates();
        LoadWindowLayoutFromSettings();
        SyncVisibilityPropertiesFromLayout();
        RegisterWindowLayoutCommands();
    }

    private void SeedDefaultPanelStates()
    {
        _panelLayouts[WorkspacePanelId.Explorer] = new WorkspacePanelLayoutState
        {
            PanelId = WorkspacePanelId.Explorer,
            DefaultDockMode = PanelPlacementMode.DockLeft,
            Mode = PanelPlacementMode.DockLeft,
            LastVisibleMode = PanelPlacementMode.DockLeft,
            FloatingX = 16,
            FloatingY = 12,
            FloatingWidth = 264,
            FloatingHeight = 660,
            ZIndex = 11
        };

        _panelLayouts[WorkspacePanelId.Editor] = new WorkspacePanelLayoutState
        {
            PanelId = WorkspacePanelId.Editor,
            DefaultDockMode = PanelPlacementMode.DockTop,
            Mode = PanelPlacementMode.DockTop,
            LastVisibleMode = PanelPlacementMode.DockTop,
            FloatingX = 296,
            FloatingY = 12,
            FloatingWidth = 720,
            FloatingHeight = 456,
            ZIndex = 12
        };

        _panelLayouts[WorkspacePanelId.Terminal] = new WorkspacePanelLayoutState
        {
            PanelId = WorkspacePanelId.Terminal,
            DefaultDockMode = PanelPlacementMode.DockBottom,
            Mode = PanelPlacementMode.DockBottom,
            LastVisibleMode = PanelPlacementMode.DockBottom,
            FloatingX = 296,
            FloatingY = 482,
            FloatingWidth = 720,
            FloatingHeight = 190,
            ZIndex = 13
        };

        _panelLayouts[WorkspacePanelId.AiAgent] = new WorkspacePanelLayoutState
        {
            PanelId = WorkspacePanelId.AiAgent,
            DefaultDockMode = PanelPlacementMode.DockRight,
            Mode = PanelPlacementMode.DockRight,
            LastVisibleMode = PanelPlacementMode.DockRight,
            FloatingX = 1032,
            FloatingY = 12,
            FloatingWidth = 340,
            FloatingHeight = 660,
            ZIndex = 14
        };

        _floatingZCounter = 20;
    }

    public WorkspacePanelLayoutState GetPanelState(WorkspacePanelId panelId) => _panelLayouts[panelId];

    public PanelPlacementMode GetPanelMode(WorkspacePanelId panelId) => _panelLayouts[panelId].Mode;

    public static string GetPanelDisplayTitle(WorkspacePanelId panelId) => panelId switch
    {
        WorkspacePanelId.Explorer => "EXPLORER & TOOLS",
        WorkspacePanelId.Editor => "CODE EDITOR",
        WorkspacePanelId.Terminal => "TERMINAL & DEBUG",
        WorkspacePanelId.AiAgent => "AI AGENT",
        _ => "ZOON PANEL"
    };

    partial void OnIsExplorerVisibleChanged(bool value) => SyncPanelVisibilityFlag(WorkspacePanelId.Explorer, value);
    partial void OnIsEditorVisibleChanged(bool value) => SyncPanelVisibilityFlag(WorkspacePanelId.Editor, value);
    partial void OnIsTerminalVisibleChanged(bool value) => SyncPanelVisibilityFlag(WorkspacePanelId.Terminal, value);
    partial void OnIsAiAgentVisibleChanged(bool value) => SyncPanelVisibilityFlag(WorkspacePanelId.AiAgent, value);

    private void SyncPanelVisibilityFlag(WorkspacePanelId panelId, bool visible)
    {
        if (_isSyncingPanelVisibility || !_panelLayouts.TryGetValue(panelId, out var state))
        {
            return;
        }

        if (!visible && state.Mode != PanelPlacementMode.Hidden)
        {
            if (state.Mode != PanelPlacementMode.DetachedWindow)
            {
                state.LastVisibleMode = state.Mode;
            }
            state.Mode = PanelPlacementMode.Hidden;
            NotifyAndPersistWindowLayout();
        }
        else if (visible && state.Mode == PanelPlacementMode.Hidden)
        {
            var restore = state.LastVisibleMode is PanelPlacementMode.Hidden or PanelPlacementMode.DetachedWindow
                ? state.DefaultDockMode
                : state.LastVisibleMode;
            state.Mode = restore;
            NotifyAndPersistWindowLayout();
        }
    }

    private void SyncVisibilityPropertiesFromLayout()
    {
        _isSyncingPanelVisibility = true;
        try
        {
            IsExplorerVisible = _panelLayouts[WorkspacePanelId.Explorer].Mode != PanelPlacementMode.Hidden;
            IsEditorVisible = _panelLayouts[WorkspacePanelId.Editor].Mode != PanelPlacementMode.Hidden;
            IsTerminalVisible = _panelLayouts[WorkspacePanelId.Terminal].Mode != PanelPlacementMode.Hidden;
            IsAiAgentVisible = _panelLayouts[WorkspacePanelId.AiAgent].Mode != PanelPlacementMode.Hidden;
        }
        finally
        {
            _isSyncingPanelVisibility = false;
        }
    }

    /// <summary>
    /// Применяет режим размещения окна по строковому параметру вида "Explorer:Floating", "Terminal:DockTop", "AiAgent:DetachedWindow".
    /// </summary>
    [RelayCommand]
    private void SetPanelPlacement(string? placementSpec)
    {
        if (string.IsNullOrWhiteSpace(placementSpec))
        {
            return;
        }

        var parts = placementSpec.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return;
        }

        if (!Enum.TryParse<WorkspacePanelId>(parts[0], ignoreCase: true, out var panelId) ||
            !Enum.TryParse<PanelPlacementMode>(parts[1], ignoreCase: true, out var mode))
        {
            return;
        }

        ApplyPanelPlacement(panelId, mode, swapIfOccupied: false);
    }

    public void ApplyPanelPlacement(
        WorkspacePanelId panelId,
        PanelPlacementMode targetMode,
        bool swapIfOccupied = false,
        PanelPlacementMode? originDockForSwap = null)
    {
        if (!_panelLayouts.TryGetValue(panelId, out var state))
        {
            return;
        }

        var previousMode = originDockForSwap ?? state.Mode;

        if (swapIfOccupied && IsDockSlot(targetMode) && IsDockSlot(previousMode) && targetMode != previousMode)
        {
            var occupant = _panelLayouts.Values.FirstOrDefault(p => p.PanelId != panelId && p.Mode == targetMode);
            if (occupant is not null)
            {
                occupant.Mode = previousMode;
                occupant.LastVisibleMode = previousMode;
            }
        }

        if (targetMode == PanelPlacementMode.Hidden && state.Mode != PanelPlacementMode.Hidden)
        {
            if (state.Mode != PanelPlacementMode.DetachedWindow)
            {
                state.LastVisibleMode = state.Mode;
            }
        }
        else if (targetMode != PanelPlacementMode.Hidden)
        {
            if (targetMode != PanelPlacementMode.DetachedWindow)
            {
                state.LastVisibleMode = targetMode;
            }

            if (targetMode == PanelPlacementMode.Floating)
            {
                state.ZIndex = ++_floatingZCounter;
            }
        }

        state.Mode = targetMode;
        SyncVisibilityPropertiesFromLayout();
        NotifyAndPersistWindowLayout();
    }

    public void FloatPanelAt(
        WorkspacePanelId panelId,
        double x,
        double y,
        double width,
        double height,
        bool persist = false)
    {
        if (!_panelLayouts.TryGetValue(panelId, out var state))
        {
            return;
        }

        state.FloatingX = Math.Round(x, 1);
        state.FloatingY = Math.Round(y, 1);
        state.FloatingWidth = Math.Round(Math.Max(240, width), 1);
        state.FloatingHeight = Math.Round(Math.Max(140, height), 1);
        state.ZIndex = ++_floatingZCounter;
        state.Mode = PanelPlacementMode.Floating;
        state.LastVisibleMode = PanelPlacementMode.Floating;

        SyncVisibilityPropertiesFromLayout();
        OnPropertyChanged(nameof(IsFreeCanvasMode));
        WindowLayoutChanged?.Invoke();

        if (persist)
        {
            SaveWindowLayoutToSettings();
        }
    }

    public void UpdateFloatingBounds(
        WorkspacePanelId panelId,
        double x,
        double y,
        double width,
        double height,
        bool persist = false)
    {
        if (!_panelLayouts.TryGetValue(panelId, out var state))
        {
            return;
        }

        state.FloatingX = Math.Round(x, 1);
        state.FloatingY = Math.Round(y, 1);
        state.FloatingWidth = Math.Round(Math.Max(240, width), 1);
        state.FloatingHeight = Math.Round(Math.Max(140, height), 1);

        if (persist)
        {
            SaveWindowLayoutToSettings();
        }
    }

    public int BringPanelToFront(WorkspacePanelId panelId)
    {
        if (!_panelLayouts.TryGetValue(panelId, out var state))
        {
            return 1;
        }

        state.ZIndex = ++_floatingZCounter;
        return state.ZIndex;
    }

    public void RestorePanelFromDetachedWindow(WorkspacePanelId panelId)
    {
        if (!_panelLayouts.TryGetValue(panelId, out var state))
        {
            return;
        }

        if (state.Mode == PanelPlacementMode.DetachedWindow)
        {
            var restore = state.LastVisibleMode is PanelPlacementMode.Hidden or PanelPlacementMode.DetachedWindow
                ? state.DefaultDockMode
                : state.LastVisibleMode;
            state.Mode = restore;
            SyncVisibilityPropertiesFromLayout();
            NotifyAndPersistWindowLayout();
        }
    }

    [RelayCommand]
    private void ToggleExplorer() => IsExplorerVisible = !IsExplorerVisible;

    [RelayCommand]
    private void ToggleEditor() => IsEditorVisible = !IsEditorVisible;

    [RelayCommand]
    private void EnableFreeCanvasLayout() => ArrangeAllPanelsOnFreeCanvas(1390, 740);

    public void ArrangeAllPanelsOnFreeCanvas(double canvasWidth, double canvasHeight)
    {
        var w = Math.Max(920, canvasWidth);
        var h = Math.Max(520, canvasHeight);
        const double gap = 14;

        var leftW = Math.Clamp(Math.Round(w * 0.19), 230, 300);
        var rightW = Math.Clamp(Math.Round(w * 0.23), 260, 360);
        var centerW = Math.Max(340, w - leftW - rightW - gap * 4);
        var innerH = Math.Max(320, h - gap * 2);
        var editorH = Math.Max(200, Math.Round(innerH * 0.68));
        var termH = Math.Max(140, innerH - editorH - gap);

        SetFloatingRect(WorkspacePanelId.Explorer, gap, gap, leftW, innerH);
        SetFloatingRect(WorkspacePanelId.Editor, gap * 2 + leftW, gap, centerW, editorH);
        SetFloatingRect(WorkspacePanelId.Terminal, gap * 2 + leftW, gap * 2 + editorH, centerW, termH);
        SetFloatingRect(WorkspacePanelId.AiAgent, gap * 3 + leftW + centerW, gap, rightW, innerH);

        SyncVisibilityPropertiesFromLayout();
        StatusMessage = "Свободный режим: перетаскивайте окна за заголовок в любое место";
        NotifyAndPersistWindowLayout();
    }

    private void SetFloatingRect(WorkspacePanelId id, double x, double y, double width, double height)
    {
        var st = _panelLayouts[id];
        st.FloatingX = Math.Round(x, 1);
        st.FloatingY = Math.Round(y, 1);
        st.FloatingWidth = Math.Round(width, 1);
        st.FloatingHeight = Math.Round(height, 1);
        st.Mode = PanelPlacementMode.Floating;
        st.LastVisibleMode = PanelPlacementMode.Floating;
        st.ZIndex = ++_floatingZCounter;
    }

    [RelayCommand]
    private void ResetWindowLayout()
    {
        SeedDefaultPanelStates();
        SyncVisibilityPropertiesFromLayout();
        StatusMessage = "Стандартная раскладка окон восстановлена";
        NotifyAndPersistWindowLayout();
    }

    [RelayCommand]
    private void SwapLeftRightPanels()
    {
        foreach (var state in _panelLayouts.Values)
        {
            if (state.Mode == PanelPlacementMode.DockLeft)
            {
                state.Mode = PanelPlacementMode.DockRight;
                state.LastVisibleMode = PanelPlacementMode.DockRight;
            }
            else if (state.Mode == PanelPlacementMode.DockRight)
            {
                state.Mode = PanelPlacementMode.DockLeft;
                state.LastVisibleMode = PanelPlacementMode.DockLeft;
            }
        }

        NotifyAndPersistWindowLayout();
    }

    [RelayCommand]
    private void SwapTopBottomPanels()
    {
        foreach (var state in _panelLayouts.Values)
        {
            if (state.Mode == PanelPlacementMode.DockTop)
            {
                state.Mode = PanelPlacementMode.DockBottom;
                state.LastVisibleMode = PanelPlacementMode.DockBottom;
            }
            else if (state.Mode == PanelPlacementMode.DockBottom)
            {
                state.Mode = PanelPlacementMode.DockTop;
                state.LastVisibleMode = PanelPlacementMode.DockTop;
            }
        }

        NotifyAndPersistWindowLayout();
    }

    public static bool IsDockSlot(PanelPlacementMode mode) =>
        mode is PanelPlacementMode.DockLeft
            or PanelPlacementMode.DockTop
            or PanelPlacementMode.DockBottom
            or PanelPlacementMode.DockRight;

    private void NotifyAndPersistWindowLayout()
    {
        OnPropertyChanged(nameof(IsFreeCanvasMode));
        WindowLayoutChanged?.Invoke();
        SaveWindowLayoutToSettings();
    }

    public void SaveWindowLayoutToSettings()
    {
        var dict = new Dictionary<string, PanelPlacementSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, st) in _panelLayouts)
        {
            // Persist DetachedWindow as its last in-app mode so extra OS windows don't spawn unexpectedly on cold boot
            var persistedMode = st.Mode == PanelPlacementMode.DetachedWindow
                ? st.LastVisibleMode
                : st.Mode;

            dict[id.ToString()] = new PanelPlacementSnapshot
            {
                Mode = persistedMode.ToString(),
                FloatingX = st.FloatingX,
                FloatingY = st.FloatingY,
                FloatingWidth = st.FloatingWidth,
                FloatingHeight = st.FloatingHeight,
                ZIndex = st.ZIndex
            };
        }

        _settingsService.Current.WindowPanels = dict;
        try
        {
            _settingsService.Save();
        }
        catch
        {
            // Ignore read-only config dir during sandboxed runs
        }
    }

    private void LoadWindowLayoutFromSettings()
    {
        var saved = _settingsService.Current.WindowPanels;
        if (saved is null || saved.Count == 0)
        {
            return;
        }

        foreach (var (key, snap) in saved)
        {
            if (!Enum.TryParse<WorkspacePanelId>(key, ignoreCase: true, out var id) ||
                !_panelLayouts.TryGetValue(id, out var state))
            {
                continue;
            }

            if (Enum.TryParse<PanelPlacementMode>(snap.Mode, ignoreCase: true, out var mode))
            {
                if (mode == PanelPlacementMode.DetachedWindow)
                {
                    mode = PanelPlacementMode.Floating;
                }
                state.Mode = mode;
                if (mode != PanelPlacementMode.Hidden)
                {
                    state.LastVisibleMode = mode;
                }
            }

            state.FloatingX = Math.Max(0, snap.FloatingX);
            state.FloatingY = Math.Max(0, snap.FloatingY);
            state.FloatingWidth = Math.Max(240, snap.FloatingWidth);
            state.FloatingHeight = Math.Max(140, snap.FloatingHeight);
            state.ZIndex = Math.Max(1, snap.ZIndex);
            _floatingZCounter = Math.Max(_floatingZCounter, state.ZIndex + 1);
        }
    }

    private void RegisterWindowLayoutCommands()
    {
        _commandRegistry.Register(new ZoonCommand("layout.freeCanvas", "Free Window Layout (Все окна свободно)", "Window", null, _ => { EnableFreeCanvasLayout(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("layout.reset", "Reset Window Layout (Стандартная раскладка)", "Window", null, _ => { ResetWindowLayout(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("layout.swapSides", "Swap Left & Right Panels (Explorer ↔ AI Agent)", "Window", null, _ => { SwapLeftRightPanels(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("layout.swapVertical", "Swap Top & Bottom Panels (Editor ↔ Terminal)", "Window", null, _ => { SwapTopBottomPanels(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("layout.popoutTerminal", "Pop Out Terminal to OS Window", "Window", null, _ => { ApplyPanelPlacement(WorkspacePanelId.Terminal, PanelPlacementMode.DetachedWindow); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("layout.popoutAi", "Pop Out AI Agent to OS Window", "Window", null, _ => { ApplyPanelPlacement(WorkspacePanelId.AiAgent, PanelPlacementMode.DetachedWindow); return Task.CompletedTask; }));
    }
}

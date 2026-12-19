using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Zoon.App.ViewModels;

namespace Zoon.App.Views;

public partial class MainWindow
{
    [Flags]
    private enum ResizeEdges
    {
        None = 0,
        Left = 1,
        Right = 2,
        Top = 4,
        Bottom = 8
    }

    private static readonly IBrush InactiveDockPillBg = SolidColorBrush.Parse("#22FFFFFF");
    private static readonly IBrush ActiveDockPillBg = SolidColorBrush.Parse("#44FFFFFF");
    private static readonly IBrush InactiveDockPillBorder = SolidColorBrush.Parse("#42FFFFFF");
    private static readonly IBrush ActiveDockPillBorder = SolidColorBrush.Parse("#99FFFFFF");
    private static readonly IBrush ResizeCornerGripStroke = SolidColorBrush.Parse("#54FFFFFF");

    private readonly Dictionary<WorkspacePanelId, Grid> _floatingFrames = new();
    private readonly Dictionary<WorkspacePanelId, DetachedPanelWindow> _detachedWindows = new();

    private double _lastLeftDockWidth = 254;
    private double _lastRightDockWidth = 320;
    private double _lastBottomDockHeight = 182;
    private bool _wasLeftNonEmpty = true;
    private bool _wasRightNonEmpty = true;
    private bool _wasTopNonEmpty = true;
    private bool _wasBottomNonEmpty = true;
    private bool _wasLeftStar;
    private bool _wasRightStar;

    // Header Drag State
    private WorkspacePanelId? _pendingDragPanel;
    private Point _dragPressPoint;
    private bool _isDraggingPanel;
    private double _dragGrabOffsetX;
    private double _dragGrabOffsetY;
    private PanelPlacementMode? _dragOriginDockMode;
    private PanelPlacementMode? _hoveredDockDropMode;

    // Edge/Corner Resize State
    private WorkspacePanelId? _resizingPanel;
    private ResizeEdges _activeResizeEdges;
    private Point _resizeStartPoint;
    private Rect _resizeStartRect;

    private void InitializeWindowPlacementSystem()
    {
        AttachPanelDragHeader(ExplorerDragHeader, WorkspacePanelId.Explorer);
        AttachPanelDragHeader(EditorDragHeader, WorkspacePanelId.Editor);
        AttachPanelDragHeader(TerminalDragHeader, WorkspacePanelId.Terminal);
        AttachPanelDragHeader(AiAgentDragHeader, WorkspacePanelId.AiAgent);

        WorkspaceRootLayer.AddHandler(PointerMovedEvent, OnWorkspacePointerMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        WorkspaceRootLayer.AddHandler(PointerReleasedEvent, OnWorkspacePointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        WorkspaceRootLayer.PointerCaptureLost += (_, _) => CancelActiveDragOrResize();
    }

    private void AttachPanelDragHeader(Control header, WorkspacePanelId panelId)
    {
        header.PointerPressed += (_, e) => OnPanelHeaderPointerPressed(panelId, header, e);
    }

    private Control GetPanelControl(WorkspacePanelId panelId) => panelId switch
    {
        WorkspacePanelId.Explorer => ExplorerIsland,
        WorkspacePanelId.Editor => EditorIsland,
        WorkspacePanelId.Terminal => TerminalIsland,
        WorkspacePanelId.AiAgent => AiAgentIsland,
        _ => EditorIsland
    };

    private void OnPanelHeaderPointerPressed(WorkspacePanelId panelId, Control header, PointerPressedEventArgs e)
    {
        if (_boundVm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        // Do not hijack clicks on buttons, tabs, text inputs, sliders, or scrollbars inside the header
        if (IsInteractiveChildHit(e.Source as Visual, header))
        {
            return;
        }

        if (_boundVm.GetPanelMode(panelId) == PanelPlacementMode.Floating)
        {
            BringFloatingFrameToFront(panelId);
        }

        _pendingDragPanel = panelId;
        _dragPressPoint = e.GetPosition(WorkspaceRootLayer);
        _isDraggingPanel = false;
        _hoveredDockDropMode = null;
        _dragOriginDockMode = _boundVm.GetPanelMode(panelId);
    }

    private static bool IsInteractiveChildHit(Visual? source, Control stopAtHeader)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, stopAtHeader))
        {
            if (current is Button or TextBox or Slider or CheckBox or ComboBox or Avalonia.Controls.Primitives.ScrollBar)
            {
                return true;
            }
            current = current.GetVisualParent();
        }
        return false;
    }

    private void OnWorkspacePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_boundVm is null)
        {
            return;
        }

        if (_resizingPanel is { } resizeId)
        {
            UpdateActivePanelResize(resizeId, e.GetPosition(WorkspaceRootLayer));
            e.Handled = true;
            return;
        }

        if (_pendingDragPanel is not { } panelId)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            CancelActiveDragOrResize();
            return;
        }

        var currentPos = e.GetPosition(WorkspaceRootLayer);
        if (!_isDraggingPanel)
        {
            var dx = currentPos.X - _dragPressPoint.X;
            var dy = currentPos.Y - _dragPressPoint.Y;
            if (Math.Abs(dx) <= 6 && Math.Abs(dy) <= 6)
            {
                return;
            }

            // Capture pointer on WorkspaceRootLayer BEFORE reparenting the panel so capture is never dropped
            e.Pointer.Capture(WorkspaceRootLayer);
            BeginLiveFloatingDrag(panelId, currentPos);
        }

        UpdateLiveFloatingDrag(panelId, currentPos);
        e.Handled = true;
    }

    private void BeginLiveFloatingDrag(WorkspacePanelId panelId, Point cursorInWorkspace)
    {
        if (_boundVm is null)
        {
            return;
        }

        _isDraggingPanel = true;
        var island = GetPanelControl(panelId);
        var state = _boundVm.GetPanelState(panelId);

        var wsWidth = Math.Max(600, WorkspaceRootLayer.Bounds.Width);
        var wsHeight = Math.Max(400, WorkspaceRootLayer.Bounds.Height);

        if (state.Mode == PanelPlacementMode.Floating && _floatingFrames.TryGetValue(panelId, out var existingFrame))
        {
            var left = Canvas.GetLeft(existingFrame);
            var top = Canvas.GetTop(existingFrame);
            if (double.IsNaN(left)) left = state.FloatingX;
            if (double.IsNaN(top)) top = state.FloatingY;
            _dragGrabOffsetX = Math.Clamp(_dragPressPoint.X - left, 24, Math.Max(40, existingFrame.Width - 24));
            _dragGrabOffsetY = Math.Clamp(_dragPressPoint.Y - top, 8, 38);
        }
        else
        {
            var actualSize = island.Bounds.Size;
            var originInWs = island.TranslatePoint(new Point(0, 0), WorkspaceRootLayer) ?? new Point(cursorInWorkspace.X - 120, cursorInWorkspace.Y - 18);

            var floatW = actualSize.Width >= 220
                ? Math.Clamp(actualSize.Width, 260, Math.Max(320, wsWidth * 0.72))
                : state.FloatingWidth;
            var floatH = actualSize.Height >= 140
                ? Math.Clamp(actualSize.Height, 180, Math.Max(220, wsHeight * 0.74))
                : state.FloatingHeight;

            var grabRatioX = actualSize.Width > 10
                ? Math.Clamp((_dragPressPoint.X - originInWs.X) / actualSize.Width, 0.08, 0.92)
                : 0.35;

            _dragGrabOffsetX = floatW * grabRatioX;
            _dragGrabOffsetY = Math.Clamp(_dragPressPoint.Y - originInWs.Y, 10, 34);

            var startX = ClampFloatingX(cursorInWorkspace.X - _dragGrabOffsetX, floatW, wsWidth);
            var startY = ClampFloatingY(cursorInWorkspace.Y - _dragGrabOffsetY, floatH, wsHeight);

            _boundVm.FloatPanelAt(panelId, startX, startY, floatW, floatH, persist: false);
        }

        BringFloatingFrameToFront(panelId);
        DockDropTargetsOverlay.IsVisible = true;
        UpdateDockTargetHover(cursorInWorkspace);
    }

    private void UpdateLiveFloatingDrag(WorkspacePanelId panelId, Point cursorInWorkspace)
    {
        if (_boundVm is null || !_floatingFrames.TryGetValue(panelId, out var frame))
        {
            return;
        }

        var wsWidth = Math.Max(400, WorkspaceRootLayer.Bounds.Width);
        var wsHeight = Math.Max(300, WorkspaceRootLayer.Bounds.Height);
        var width = double.IsNaN(frame.Width) ? _boundVm.GetPanelState(panelId).FloatingWidth : frame.Width;
        var height = double.IsNaN(frame.Height) ? _boundVm.GetPanelState(panelId).FloatingHeight : frame.Height;

        var newX = ClampFloatingX(cursorInWorkspace.X - _dragGrabOffsetX, width, wsWidth);
        var newY = ClampFloatingY(cursorInWorkspace.Y - _dragGrabOffsetY, height, wsHeight);

        Canvas.SetLeft(frame, newX);
        Canvas.SetTop(frame, newY);
        _boundVm.UpdateFloatingBounds(panelId, newX, newY, width, height, persist: false);

        UpdateDockTargetHover(cursorInWorkspace);
    }

    private void UpdateDockTargetHover(Point cursorInWorkspace)
    {
        PanelPlacementMode? hit = null;

        if (IsPointInsideTarget(DockTargetLeft, cursorInWorkspace))
        {
            hit = PanelPlacementMode.DockLeft;
        }
        else if (IsPointInsideTarget(DockTargetRight, cursorInWorkspace))
        {
            hit = PanelPlacementMode.DockRight;
        }
        else if (IsPointInsideTarget(DockTargetTop, cursorInWorkspace))
        {
            hit = PanelPlacementMode.DockTop;
        }
        else if (IsPointInsideTarget(DockTargetBottom, cursorInWorkspace))
        {
            hit = PanelPlacementMode.DockBottom;
        }

        _hoveredDockDropMode = hit;

        HighlightDockPill(DockTargetLeft, hit == PanelPlacementMode.DockLeft);
        HighlightDockPill(DockTargetTop, hit == PanelPlacementMode.DockTop);
        HighlightDockPill(DockTargetBottom, hit == PanelPlacementMode.DockBottom);
        HighlightDockPill(DockTargetRight, hit == PanelPlacementMode.DockRight);

        if (hit is null)
        {
            DockPreviewHighlight.IsVisible = false;
            return;
        }

        var wsW = Math.Max(400, WorkspaceRootLayer.Bounds.Width);
        var wsH = Math.Max(300, WorkspaceRootLayer.Bounds.Height);
        var rect = hit.Value switch
        {
            PanelPlacementMode.DockLeft => new Rect(0, 0, Math.Min(280, wsW * 0.28), wsH),
            PanelPlacementMode.DockRight => new Rect(wsW - Math.Min(330, wsW * 0.30), 0, Math.Min(330, wsW * 0.30), wsH),
            PanelPlacementMode.DockTop => new Rect(wsW * 0.16, 0, wsW * 0.68, wsH * 0.62),
            PanelPlacementMode.DockBottom => new Rect(wsW * 0.16, wsH * 0.60, wsW * 0.68, wsH * 0.40),
            _ => new Rect(0, 0, wsW, wsH)
        };

        Canvas.SetLeft(DockPreviewHighlight, rect.X);
        Canvas.SetTop(DockPreviewHighlight, rect.Y);
        DockPreviewHighlight.Width = rect.Width;
        DockPreviewHighlight.Height = rect.Height;
        DockPreviewHighlight.IsVisible = true;
    }

    private bool IsPointInsideTarget(Border pill, Point cursorInWorkspace)
    {
        var origin = pill.TranslatePoint(new Point(0, 0), WorkspaceRootLayer);
        if (origin is null || pill.Bounds.Width <= 0 || pill.Bounds.Height <= 0)
        {
            return false;
        }

        var inflated = new Rect(origin.Value, pill.Bounds.Size).Inflate(10);
        return inflated.Contains(cursorInWorkspace);
    }

    private static void HighlightDockPill(Border pill, bool active)
    {
        pill.Background = active ? ActiveDockPillBg : InactiveDockPillBg;
        pill.BorderBrush = active ? ActiveDockPillBorder : InactiveDockPillBorder;
    }

    private void OnWorkspacePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizingPanel is { } resizeId)
        {
            e.Pointer.Capture(null);
            if (_boundVm is not null && _floatingFrames.TryGetValue(resizeId, out var frame))
            {
                _boundVm.UpdateFloatingBounds(
                    resizeId,
                    Canvas.GetLeft(frame),
                    Canvas.GetTop(frame),
                    frame.Width,
                    frame.Height,
                    persist: true);
            }
            _resizingPanel = null;
            _activeResizeEdges = ResizeEdges.None;
            e.Handled = true;
            return;
        }

        if (_pendingDragPanel is not { } panelId)
        {
            return;
        }

        var wasDragging = _isDraggingPanel;
        var dropTarget = _hoveredDockDropMode;
        var originMode = _dragOriginDockMode;

        _pendingDragPanel = null;
        _isDraggingPanel = false;
        _hoveredDockDropMode = null;
        _dragOriginDockMode = null;

        DockDropTargetsOverlay.IsVisible = false;
        DockPreviewHighlight.IsVisible = false;

        if (wasDragging)
        {
            e.Pointer.Capture(null);
            if (_boundVm is not null)
            {
                if (dropTarget is { } targetDock)
                {
                    var canSwap = originMode is { } orig && MainWindowViewModel.IsDockSlot(orig);
                    _boundVm.ApplyPanelPlacement(panelId, targetDock, swapIfOccupied: canSwap, originDockForSwap: originMode);
                }
                else
                {
                    _boundVm.SaveWindowLayoutToSettings();
                }
            }
            e.Handled = true;
        }
    }

    private void CancelActiveDragOrResize()
    {
        _pendingDragPanel = null;
        _isDraggingPanel = false;
        _hoveredDockDropMode = null;
        _dragOriginDockMode = null;
        _resizingPanel = null;
        _activeResizeEdges = ResizeEdges.None;
        DockDropTargetsOverlay.IsVisible = false;
        DockPreviewHighlight.IsVisible = false;
    }

    private static double ClampFloatingX(double x, double width, double workspaceWidth)
    {
        var minVisible = Math.Min(100, width);
        return Math.Clamp(x, -width + minVisible, Math.Max(0, workspaceWidth - minVisible));
    }

    private static double ClampFloatingY(double y, double height, double workspaceHeight)
    {
        return Math.Clamp(y, -4, Math.Max(0, workspaceHeight - 44));
    }

    // ==================== FLOATING FRAME + 8-DIRECTION FREE RESIZE ====================

    private Grid EnsureFloatingFrame(WorkspacePanelId panelId, Control island)
    {
        if (!_floatingFrames.TryGetValue(panelId, out var frame))
        {
            frame = CreateFloatingFrame(panelId);
            _floatingFrames[panelId] = frame;
        }

        if (!ReferenceEquals(island.Parent, frame))
        {
            DetachPanelFromCurrentParent(panelId, island);
            frame.Children.Insert(0, island);
        }

        return frame;
    }

    private Grid CreateFloatingFrame(WorkspacePanelId panelId)
    {
        var frame = new Grid
        {
            ClipToBounds = false
        };

        frame.AddHandler(
            PointerPressedEvent,
            (_, _) => BringFloatingFrameToFront(panelId),
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        // 4 Edge grips + 4 Corner grips
        frame.Children.Add(CreateResizeGrip(panelId, ResizeEdges.Top, StandardCursorType.TopSide, HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 6, new Thickness(12, 0, 12, 0)));
        frame.Children.Add(CreateResizeGrip(panelId, ResizeEdges.Bottom, StandardCursorType.BottomSide, HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 6, new Thickness(12, 0, 18, 0)));
        frame.Children.Add(CreateResizeGrip(panelId, ResizeEdges.Left, StandardCursorType.LeftSide, HorizontalAlignment.Left, VerticalAlignment.Stretch, 6, double.NaN, new Thickness(0, 12, 0, 12)));
        frame.Children.Add(CreateResizeGrip(panelId, ResizeEdges.Right, StandardCursorType.RightSide, HorizontalAlignment.Right, VerticalAlignment.Stretch, 6, double.NaN, new Thickness(0, 12, 0, 18)));

        frame.Children.Add(CreateResizeGrip(panelId, ResizeEdges.Top | ResizeEdges.Left, StandardCursorType.TopLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Top, 12, 12, default));
        frame.Children.Add(CreateResizeGrip(panelId, ResizeEdges.Top | ResizeEdges.Right, StandardCursorType.TopRightCorner, HorizontalAlignment.Right, VerticalAlignment.Top, 12, 12, default));
        frame.Children.Add(CreateResizeGrip(panelId, ResizeEdges.Bottom | ResizeEdges.Left, StandardCursorType.BottomLeftCorner, HorizontalAlignment.Left, VerticalAlignment.Bottom, 12, 12, default));

        var bottomRightGrip = CreateResizeGrip(panelId, ResizeEdges.Bottom | ResizeEdges.Right, StandardCursorType.BottomRightCorner, HorizontalAlignment.Right, VerticalAlignment.Bottom, 18, 18, default);
        bottomRightGrip.Child = new Viewbox
        {
            Width = 11,
            Height = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 5, 5),
            IsHitTestVisible = false,
            Child = new Avalonia.Controls.Shapes.Path
            {
                Width = 16,
                Height = 16,
                Stroke = ResizeCornerGripStroke,
                StrokeThickness = 1.4,
                StrokeLineCap = PenLineCap.Round,
                Data = Geometry.Parse("M14,6 L6,14 M14,11 L11,14")
            }
        };
        frame.Children.Add(bottomRightGrip);

        return frame;
    }

    private Border CreateResizeGrip(
        WorkspacePanelId panelId,
        ResizeEdges edges,
        StandardCursorType cursorType,
        HorizontalAlignment hAlign,
        VerticalAlignment vAlign,
        double width,
        double height,
        Thickness margin)
    {
        var grip = new Border
        {
            Background = Brushes.Transparent,
            Cursor = new Cursor(cursorType),
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign,
            Width = width,
            Height = height,
            Margin = margin
        };

        grip.PointerPressed += (_, e) =>
        {
            if (_boundVm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                return;
            }

            if (!_floatingFrames.TryGetValue(panelId, out var frame))
            {
                return;
            }

            BringFloatingFrameToFront(panelId);
            _resizingPanel = panelId;
            _activeResizeEdges = edges;
            _resizeStartPoint = e.GetPosition(WorkspaceRootLayer);
            var left = Canvas.GetLeft(frame);
            var top = Canvas.GetTop(frame);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;
            _resizeStartRect = new Rect(left, top, frame.Width, frame.Height);

            e.Pointer.Capture(WorkspaceRootLayer);
            e.Handled = true;
        };

        return grip;
    }

    private void UpdateActivePanelResize(WorkspacePanelId panelId, Point currentPos)
    {
        if (_boundVm is null || !_floatingFrames.TryGetValue(panelId, out var frame))
        {
            return;
        }

        const double minW = 240;
        const double minH = 140;

        var dx = currentPos.X - _resizeStartPoint.X;
        var dy = currentPos.Y - _resizeStartPoint.Y;

        var left = _resizeStartRect.X;
        var top = _resizeStartRect.Y;
        var width = _resizeStartRect.Width;
        var height = _resizeStartRect.Height;

        if (_activeResizeEdges.HasFlag(ResizeEdges.Right))
        {
            width = Math.Max(minW, _resizeStartRect.Width + dx);
        }
        if (_activeResizeEdges.HasFlag(ResizeEdges.Bottom))
        {
            height = Math.Max(minH, _resizeStartRect.Height + dy);
        }
        if (_activeResizeEdges.HasFlag(ResizeEdges.Left))
        {
            var newW = Math.Max(minW, _resizeStartRect.Width - dx);
            left = _resizeStartRect.Right - newW;
            width = newW;
        }
        if (_activeResizeEdges.HasFlag(ResizeEdges.Top))
        {
            var newH = Math.Max(minH, _resizeStartRect.Height - dy);
            top = Math.Max(-4, _resizeStartRect.Bottom - newH);
            height = _resizeStartRect.Bottom - top;
        }

        Canvas.SetLeft(frame, left);
        Canvas.SetTop(frame, top);
        frame.Width = width;
        frame.Height = height;

        _boundVm.UpdateFloatingBounds(panelId, left, top, width, height, persist: false);
    }

    private void BringFloatingFrameToFront(WorkspacePanelId panelId)
    {
        if (_boundVm is null)
        {
            return;
        }

        var z = _boundVm.BringPanelToFront(panelId);
        if (_floatingFrames.TryGetValue(panelId, out var frame))
        {
            frame.ZIndex = z;
        }
    }

    // ==================== LAYOUT RECONCILIATION (DOCK SLOTS + FLOATING + DETACHED OS WINDOWS) ====================

    private void SyncWorkspaceWindowLayout()
    {
        if (_boundVm is null)
        {
            return;
        }

        // Preserve user-adjusted splitter tracks before reconfiguring
        if (_wasLeftNonEmpty && !_wasLeftStar && WorkspaceColumnsGrid.ColumnDefinitions[0].ActualWidth >= 180)
        {
            _lastLeftDockWidth = WorkspaceColumnsGrid.ColumnDefinitions[0].ActualWidth;
        }
        if (_wasRightNonEmpty && !_wasRightStar && WorkspaceColumnsGrid.ColumnDefinitions[4].ActualWidth >= 200)
        {
            _lastRightDockWidth = WorkspaceColumnsGrid.ColumnDefinitions[4].ActualWidth;
        }
        if (_wasTopNonEmpty && _wasBottomNonEmpty && CenterRowsGrid.RowDefinitions[2].ActualHeight >= 110)
        {
            _lastBottomDockHeight = CenterRowsGrid.RowDefinitions[2].ActualHeight;
        }

        // 1. Close detached OS windows for panels that transitioned back into MainWindow
        foreach (var (id, detachedWin) in _detachedWindows.ToList())
        {
            if (_boundVm.GetPanelMode(id) != PanelPlacementMode.DetachedWindow)
            {
                _detachedWindows.Remove(id);
                detachedWin.ReleasePanelControl();
                detachedWin.Close();
            }
        }

        // 2. Remove floating frames for panels that are no longer Floating
        foreach (var (id, frame) in _floatingFrames.ToList())
        {
            if (_boundVm.GetPanelMode(id) != PanelPlacementMode.Floating)
            {
                var island = GetPanelControl(id);
                frame.Children.Remove(island);
                FloatingWorkspaceCanvas.Children.Remove(frame);
            }
        }

        var allPanels = new[]
        {
            WorkspacePanelId.Explorer,
            WorkspacePanelId.Editor,
            WorkspacePanelId.Terminal,
            WorkspacePanelId.AiAgent
        };

        var leftPanels = allPanels.Where(id => _boundVm.GetPanelMode(id) == PanelPlacementMode.DockLeft).ToList();
        var topPanels = allPanels.Where(id => _boundVm.GetPanelMode(id) == PanelPlacementMode.DockTop).ToList();
        var bottomPanels = allPanels.Where(id => _boundVm.GetPanelMode(id) == PanelPlacementMode.DockBottom).ToList();
        var rightPanels = allPanels.Where(id => _boundVm.GetPanelMode(id) == PanelPlacementMode.DockRight).ToList();
        var floatingPanels = allPanels.Where(id => _boundVm.GetPanelMode(id) == PanelPlacementMode.Floating).ToList();
        var detachedPanels = allPanels.Where(id => _boundVm.GetPanelMode(id) == PanelPlacementMode.DetachedWindow).ToList();
        var hiddenPanels = allPanels.Where(id => _boundVm.GetPanelMode(id) == PanelPlacementMode.Hidden).ToList();

        foreach (var hiddenId in hiddenPanels)
        {
            DetachPanelFromCurrentParent(hiddenId, GetPanelControl(hiddenId));
        }

        // 3. Populate Dock Hosts (supporting 0, 1, or multiple stacked panels per zone)
        PopulateDockZone(DockLeftHost, leftPanels);
        PopulateDockZone(DockTopHost, topPanels);
        PopulateDockZone(DockBottomHost, bottomPanels);
        PopulateDockZone(DockRightHost, rightPanels);

        // 4. Populate Free-Floating Canvas Windows
        foreach (var floatId in floatingPanels)
        {
            var st = _boundVm.GetPanelState(floatId);
            var island = GetPanelControl(floatId);
            var frame = EnsureFloatingFrame(floatId, island);
            frame.Width = st.FloatingWidth;
            frame.Height = st.FloatingHeight;
            frame.ZIndex = st.ZIndex;
            Canvas.SetLeft(frame, st.FloatingX);
            Canvas.SetTop(frame, st.FloatingY);

            if (!FloatingWorkspaceCanvas.Children.Contains(frame))
            {
                FloatingWorkspaceCanvas.Children.Add(frame);
            }
        }

        // 5. Open Detached Native OS Desktop Windows
        foreach (var detachedId in detachedPanels)
        {
            if (_detachedWindows.ContainsKey(detachedId))
            {
                continue;
            }

            var st = _boundVm.GetPanelState(detachedId);
            var island = GetPanelControl(detachedId);
            DetachPanelFromCurrentParent(detachedId, island);

            var detachedWin = new DetachedPanelWindow(
                detachedId,
                _boundVm,
                island,
                OnDetachedWindowRequestedReturn,
                OnWindowKeyDown)
            {
                Width = Math.Max(420, st.FloatingWidth + 28),
                Height = Math.Max(320, st.FloatingHeight + 82)
            };

            _detachedWindows[detachedId] = detachedWin;
            if (IsVisible)
            {
                detachedWin.Show(this);
            }
            else
            {
                detachedWin.Show();
            }
        }

        // 6. Configure Responsive Grid Tracks & Splitters
        ConfigureDockedGridTracks(
            hasLeft: leftPanels.Count > 0,
            hasTop: topPanels.Count > 0,
            hasBottom: bottomPanels.Count > 0,
            hasRight: rightPanels.Count > 0);
    }

    private void PopulateDockZone(Grid host, IReadOnlyList<WorkspacePanelId> panelIds)
    {
        // Remove controls that no longer belong to this host (or if stacking count changed)
        var targetControls = panelIds.Select(GetPanelControl).ToList();
        var needsRebuild = host.Children.OfType<Control>().Where(c => c is not GridSplitter).SequenceEqual(targetControls) == false;

        if (!needsRebuild)
        {
            return;
        }

        host.Children.Clear();
        host.RowDefinitions.Clear();

        if (panelIds.Count == 0)
        {
            return;
        }

        if (panelIds.Count == 1)
        {
            var ctrl = targetControls[0];
            DetachPanelFromCurrentParent(panelIds[0], ctrl);
            Grid.SetRow(ctrl, 0);
            Grid.SetColumn(ctrl, 0);
            host.Children.Add(ctrl);
            return;
        }

        for (var i = 0; i < panelIds.Count; i++)
        {
            if (i > 0)
            {
                host.RowDefinitions.Add(new RowDefinition(12, GridUnitType.Pixel));
                var splitter = new GridSplitter
                {
                    ResizeDirection = GridResizeDirection.Rows
                };
                splitter.Classes.Add("glass-splitter-h");
                Grid.SetRow(splitter, host.RowDefinitions.Count - 1);
                host.Children.Add(splitter);
            }

            host.RowDefinitions.Add(new RowDefinition(1, GridUnitType.Star) { MinHeight = 120 });
            var ctrl = targetControls[i];
            DetachPanelFromCurrentParent(panelIds[i], ctrl);
            Grid.SetRow(ctrl, host.RowDefinitions.Count - 1);
            Grid.SetColumn(ctrl, 0);
            host.Children.Add(ctrl);
        }
    }

    private void ConfigureDockedGridTracks(bool hasLeft, bool hasTop, bool hasBottom, bool hasRight)
    {
        var hasCenter = hasTop || hasBottom;

        // Center Rows (Top / Bottom)
        var rowTop = CenterRowsGrid.RowDefinitions[0];
        var rowSplit = CenterRowsGrid.RowDefinitions[1];
        var rowBottom = CenterRowsGrid.RowDefinitions[2];

        if (hasTop && hasBottom)
        {
            rowTop.MinHeight = 140;
            rowTop.Height = new GridLength(1, GridUnitType.Star);
            rowSplit.Height = new GridLength(15, GridUnitType.Pixel);
            TopBottomSplitter.IsVisible = true;
            rowBottom.MinHeight = 110;
            rowBottom.MaxHeight = 480;
            rowBottom.Height = new GridLength(_lastBottomDockHeight, GridUnitType.Pixel);
        }
        else if (hasTop)
        {
            rowTop.MinHeight = 140;
            rowTop.Height = new GridLength(1, GridUnitType.Star);
            rowSplit.Height = new GridLength(0, GridUnitType.Pixel);
            TopBottomSplitter.IsVisible = false;
            rowBottom.MinHeight = 0;
            rowBottom.MaxHeight = double.PositiveInfinity;
            rowBottom.Height = new GridLength(0, GridUnitType.Pixel);
        }
        else if (hasBottom)
        {
            rowTop.MinHeight = 0;
            rowTop.Height = new GridLength(0, GridUnitType.Pixel);
            rowSplit.Height = new GridLength(0, GridUnitType.Pixel);
            TopBottomSplitter.IsVisible = false;
            rowBottom.MinHeight = 140;
            rowBottom.MaxHeight = double.PositiveInfinity;
            rowBottom.Height = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            rowTop.MinHeight = 0;
            rowTop.Height = new GridLength(0, GridUnitType.Pixel);
            rowSplit.Height = new GridLength(0, GridUnitType.Pixel);
            TopBottomSplitter.IsVisible = false;
            rowBottom.MinHeight = 0;
            rowBottom.Height = new GridLength(0, GridUnitType.Pixel);
        }

        // Outer Columns (Left / Center / Right)
        var colLeft = WorkspaceColumnsGrid.ColumnDefinitions[0];
        var colSplitL = WorkspaceColumnsGrid.ColumnDefinitions[1];
        var colCenter = WorkspaceColumnsGrid.ColumnDefinitions[2];
        var colSplitR = WorkspaceColumnsGrid.ColumnDefinitions[3];
        var colRight = WorkspaceColumnsGrid.ColumnDefinitions[4];

        if (hasCenter)
        {
            _wasLeftStar = false;
            _wasRightStar = false;

            if (hasLeft)
            {
                colLeft.MinWidth = 180;
                colLeft.MaxWidth = 460;
                colLeft.Width = new GridLength(_lastLeftDockWidth, GridUnitType.Pixel);
                colSplitL.Width = new GridLength(15, GridUnitType.Pixel);
                LeftCenterSplitter.IsVisible = true;
            }
            else
            {
                colLeft.MinWidth = 0;
                colLeft.Width = new GridLength(0, GridUnitType.Pixel);
                colSplitL.Width = new GridLength(0, GridUnitType.Pixel);
                LeftCenterSplitter.IsVisible = false;
            }

            colCenter.MinWidth = 240;
            colCenter.Width = new GridLength(1, GridUnitType.Star);

            if (hasRight)
            {
                colSplitR.Width = new GridLength(15, GridUnitType.Pixel);
                CenterRightSplitter.IsVisible = true;
                colRight.MinWidth = 220;
                colRight.MaxWidth = 520;
                colRight.Width = new GridLength(_lastRightDockWidth, GridUnitType.Pixel);
            }
            else
            {
                colSplitR.Width = new GridLength(0, GridUnitType.Pixel);
                CenterRightSplitter.IsVisible = false;
                colRight.MinWidth = 0;
                colRight.Width = new GridLength(0, GridUnitType.Pixel);
            }
        }
        else
        {
            // Center is empty: let remaining docked columns expand cleanly across the workspace
            LeftCenterSplitter.IsVisible = false;
            CenterRightSplitter.IsVisible = false;
            colSplitL.Width = new GridLength(0, GridUnitType.Pixel);
            colSplitR.Width = new GridLength(0, GridUnitType.Pixel);

            if (hasLeft && hasRight)
            {
                _wasLeftStar = true;
                _wasRightStar = true;
                colLeft.MinWidth = 180;
                colLeft.MaxWidth = double.PositiveInfinity;
                colLeft.Width = new GridLength(1, GridUnitType.Star);
                colCenter.MinWidth = 0;
                colCenter.Width = new GridLength(15, GridUnitType.Pixel);
                colRight.MinWidth = 180;
                colRight.MaxWidth = double.PositiveInfinity;
                colRight.Width = new GridLength(1, GridUnitType.Star);
            }
            else if (hasLeft)
            {
                _wasLeftStar = true;
                _wasRightStar = false;
                colLeft.MinWidth = 180;
                colLeft.MaxWidth = double.PositiveInfinity;
                colLeft.Width = new GridLength(1, GridUnitType.Star);
                colCenter.MinWidth = 0;
                colCenter.Width = new GridLength(0, GridUnitType.Pixel);
                colRight.MinWidth = 0;
                colRight.Width = new GridLength(0, GridUnitType.Pixel);
            }
            else if (hasRight)
            {
                _wasLeftStar = false;
                _wasRightStar = true;
                colLeft.MinWidth = 0;
                colLeft.Width = new GridLength(0, GridUnitType.Pixel);
                colCenter.MinWidth = 0;
                colCenter.Width = new GridLength(0, GridUnitType.Pixel);
                colRight.MinWidth = 180;
                colRight.MaxWidth = double.PositiveInfinity;
                colRight.Width = new GridLength(1, GridUnitType.Star);
            }
            else
            {
                // All 4 panels are Floating / Detached / Hidden
                _wasLeftStar = false;
                _wasRightStar = false;
                colLeft.MinWidth = 0;
                colLeft.Width = new GridLength(0, GridUnitType.Pixel);
                colCenter.MinWidth = 0;
                colCenter.Width = new GridLength(0, GridUnitType.Pixel);
                colRight.MinWidth = 0;
                colRight.Width = new GridLength(0, GridUnitType.Pixel);
            }
        }

        _wasLeftNonEmpty = hasLeft;
        _wasTopNonEmpty = hasTop;
        _wasBottomNonEmpty = hasBottom;
        _wasRightNonEmpty = hasRight;
    }

    private void DetachPanelFromCurrentParent(WorkspacePanelId panelId, Control island)
    {
        island.Width = double.NaN;
        island.Height = double.NaN;

        switch (island.Parent)
        {
            case Panel p:
                p.Children.Remove(island);
                break;
            case Decorator dec:
                dec.Child = null;
                break;
            case ContentControl cc:
                cc.Content = null;
                break;
        }

        if (_floatingFrames.TryGetValue(panelId, out var frame) && !frame.Children.Contains(island))
        {
            FloatingWorkspaceCanvas.Children.Remove(frame);
        }
    }

    private void OnDetachedWindowRequestedReturn(WorkspacePanelId panelId)
    {
        _detachedWindows.Remove(panelId);
        _boundVm?.RestorePanelFromDetachedWindow(panelId);
    }

    private void CloseAllDetachedPanelWindows()
    {
        foreach (var (_, win) in _detachedWindows.ToList())
        {
            win.ReleasePanelControl();
            win.Close();
        }
        _detachedWindows.Clear();
    }
}

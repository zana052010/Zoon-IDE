using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Zoon.Terminal.Emulation;
using Zoon.Terminal.Pty;

namespace Zoon.Terminal.Controls;

/// <summary>
/// Полноценный встроенный интерактивный терминал уровня VS Code (VT100/xterm-256color)
/// в стиле Dark Monochrome Liquid Glass: прямой ввод с клавиатуры, мигающий курсор,
/// прокрутка истории (scrollback), выделение текста мышью, копирование/вставка (Ctrl+Shift+C/V),
/// поиск по выводу, кликабельные ссылки на файлы и URL, и переключаемый монохромный режим.
/// </summary>
public sealed class ZoonTerminalControl : Control
{
    public static readonly StyledProperty<TerminalBuffer?> BufferProperty =
        AvaloniaProperty.Register<ZoonTerminalControl, TerminalBuffer?>(nameof(Buffer));

    public static readonly StyledProperty<IPtySession?> SessionProperty =
        AvaloniaProperty.Register<ZoonTerminalControl, IPtySession?>(nameof(Session));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<ZoonTerminalControl, double>(nameof(FontSize), 12.0);

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<ZoonTerminalControl, FontFamily>(
            nameof(FontFamily),
            new FontFamily("JetBrains Mono, Cascadia Code, Fira Code, DejaVu Sans Mono, monospace"));

    public static readonly StyledProperty<bool> MonochromeModeProperty =
        AvaloniaProperty.Register<ZoonTerminalControl, bool>(nameof(MonochromeMode), false);

    public static readonly StyledProperty<string> SearchQueryProperty =
        AvaloniaProperty.Register<ZoonTerminalControl, string>(nameof(SearchQuery), string.Empty);

    private const double PaddingX = 4.0;
    private const double PaddingY = 2.0;

    private static readonly IBrush SelectionBrush = new SolidColorBrush(Color.FromArgb(58, 255, 255, 255));
    private static readonly IBrush SearchMatchBrush = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255));
    private static readonly IBrush ActiveSearchMatchBrush = new SolidColorBrush(Color.FromArgb(92, 255, 255, 255));
    private static readonly IPen ActiveSearchBorderPen = new Pen(new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)), 1.0);
    private static readonly IBrush CursorBarBrush = new SolidColorBrush(Color.FromArgb(238, 240, 240, 240));
    private static readonly IBrush CursorGlowBrush = new SolidColorBrush(Color.FromArgb(26, 255, 255, 255));
    private static readonly IPen UnfocusedCursorPen = new Pen(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), 1.0);
    private static readonly IBrush ScrollThumbBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255));
    private static readonly IPen LinkUnderlinePen = new Pen(new SolidColorBrush(Color.FromArgb(200, 235, 235, 235)), 1.0);

    private readonly Dictionary<Color, SolidColorBrush> _brushCache = [];
    private DispatcherTimer? _blinkTimer;
    private bool _cursorBlinkOn = true;
    private int _renderPending;

    private double _cellWidth = 7.4;
    private double _cellHeight = 18.0;
    private int _scrollOffset;
    private int _lastTopBufferRow;

    private bool _isSelecting;
    private TerminalCellPosition? _selectionStart;
    private TerminalCellPosition? _selectionEnd;
    private TerminalLinkHit? _hoveredLink;

    private IReadOnlyList<TerminalSearchMatch> _searchMatches = [];
    private int _activeSearchMatchIndex = -1;

    public TerminalBuffer? Buffer
    {
        get => GetValue(BufferProperty);
        set => SetValue(BufferProperty, value);
    }

    public IPtySession? Session
    {
        get => GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public bool MonochromeMode
    {
        get => GetValue(MonochromeModeProperty);
        set => SetValue(MonochromeModeProperty, value);
    }

    public string SearchQuery
    {
        get => GetValue(SearchQueryProperty);
        set => SetValue(SearchQueryProperty, value);
    }

    public bool HasSelection => _selectionStart.HasValue && _selectionEnd.HasValue;
    public int SearchMatchCount => _searchMatches.Count;
    public int ActiveSearchMatchNumber => _activeSearchMatchIndex >= 0 ? _activeSearchMatchIndex + 1 : 0;

    public event Action<TerminalLinkHit>? LinkActivated;
    public event Action? FindRequested;
    public event Action<string>? SearchStatusChanged;
    public event Action? ClearRequested;

    public ZoonTerminalControl()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);

        TextOptions.SetTextOptions(this, new TextOptions
        {
            TextRenderingMode = TextRenderingMode.Antialias
        });

        ContextMenu = BuildContextMenu();
        MeasureCellMetrics();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == BufferProperty)
        {
            if (change.OldValue is TerminalBuffer oldBuf)
            {
                oldBuf.BufferChanged -= OnBufferChanged;
            }
            if (change.NewValue is TerminalBuffer newBuf)
            {
                newBuf.BufferChanged += OnBufferChanged;
            }
            _scrollOffset = 0;
            ClearSelection();
            SyncGridSizeToBounds(Bounds.Size);
            RefreshSearchMatches(scrollToActive: false);
            InvalidateVisual();
        }
        else if (change.Property == SessionProperty)
        {
            SyncGridSizeToBounds(Bounds.Size);
        }
        else if (change.Property == FontSizeProperty || change.Property == FontFamilyProperty)
        {
            MeasureCellMetrics();
            SyncGridSizeToBounds(Bounds.Size);
            InvalidateVisual();
        }
        else if (change.Property == MonochromeModeProperty)
        {
            InvalidateVisual();
        }
        else if (change.Property == SearchQueryProperty)
        {
            RefreshSearchMatches(scrollToActive: true);
            InvalidateVisual();
        }
        else if (change.Property == BoundsProperty)
        {
            SyncGridSizeToBounds(Bounds.Size);
        }
        else if (change.Property == IsFocusedProperty)
        {
            _cursorBlinkOn = IsFocused;
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _blinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(540) };
        _blinkTimer.Tick += (_, _) =>
        {
            if (IsFocused)
            {
                _cursorBlinkOn = !_cursorBlinkOn;
                InvalidateVisual();
            }
        };
        _blinkTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _blinkTimer?.Stop();
        _blinkTimer = null;
    }

    public void FindNext()
    {
        if (_searchMatches.Count == 0)
        {
            RefreshSearchMatches(scrollToActive: true);
            return;
        }

        _activeSearchMatchIndex = (_activeSearchMatchIndex + 1) % _searchMatches.Count;
        ScrollToBufferRow(_searchMatches[_activeSearchMatchIndex].BufferRow);
        PublishSearchStatus();
        InvalidateVisual();
    }

    public void FindPrevious()
    {
        if (_searchMatches.Count == 0)
        {
            RefreshSearchMatches(scrollToActive: true);
            return;
        }

        _activeSearchMatchIndex = (_activeSearchMatchIndex - 1 + _searchMatches.Count) % _searchMatches.Count;
        ScrollToBufferRow(_searchMatches[_activeSearchMatchIndex].BufferRow);
        PublishSearchStatus();
        InvalidateVisual();
    }

    public void SelectAll()
    {
        var buf = Buffer;
        if (buf is null) return;
        _selectionStart = new TerminalCellPosition(0, 0);
        _selectionEnd = new TerminalCellPosition(Math.Max(0, buf.TotalLineCount - 1), Math.Max(0, buf.Columns - 1));
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        _selectionStart = null;
        _selectionEnd = null;
        _isSelecting = false;
    }

    public string GetSelectedText()
    {
        var buf = Buffer;
        if (buf is null || !_selectionStart.HasValue || !_selectionEnd.HasValue)
        {
            return string.Empty;
        }

        return buf.ExtractText(_selectionStart.Value, _selectionEnd.Value);
    }

    public async Task CopySelectionAsync()
    {
        var selected = GetSelectedText();
        if (string.IsNullOrEmpty(selected))
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(selected);
        }
    }

    public async Task PasteFromClipboardAsync()
    {
        var session = Session;
        if (session is null || !session.IsRunning)
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _scrollOffset = 0;
        var payload = Buffer?.BracketedPasteMode == true
            ? $"\x1b[200~{text}\x1b[201~"
            : text;

        session.Write(payload);
    }

    public override void Render(DrawingContext context)
    {
        // Transparent hit-test fill so clicks anywhere inside the glass card focus the terminal
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        var buf = Buffer;
        if (buf is null || Bounds.Width < 16 || Bounds.Height < 12)
        {
            return;
        }

        var (rows, topBufferRow, cursorBufRow, cursorCol, cursorVisible, maxScroll) = buf.CaptureSnapshot(_scrollOffset);
        _lastTopBufferRow = topBufferRow;
        _scrollOffset = Math.Clamp(_scrollOffset, 0, maxScroll);

        var monoMode = MonochromeMode;
        var hasSel = TryGetNormalizedSelection(out var selStart, out var selEnd);
        var activeMatch = _activeSearchMatchIndex >= 0 && _activeSearchMatchIndex < _searchMatches.Count
            ? _searchMatches[_activeSearchMatchIndex]
            : null;

        // 1. Background cells, Selection & Search match rectangles
        for (var r = 0; r < rows.Length; r++)
        {
            var bufRow = topBufferRow + r;
            var y = PaddingY + r * _cellHeight;
            if (y > Bounds.Height) break;

            var row = rows[r];
            for (var c = 0; c < row.Length; c++)
            {
                var cell = row[c];
                Color? bgColor = null;

                if (cell.Flags.HasFlag(TerminalCellFlags.Inverse))
                {
                    bgColor = cell.Foreground.Kind == TerminalColorKind.Default
                        ? TerminalPalette.DefaultInverseBackground
                        : TerminalPalette.ResolveForeground(cell.Foreground, cell.Flags, monoMode);
                }
                else
                {
                    bgColor = TerminalPalette.ResolveBackground(cell.Background, monoMode);
                }

                if (bgColor.HasValue)
                {
                    var x = PaddingX + c * _cellWidth;
                    context.FillRectangle(GetCachedBrush(bgColor.Value), new Rect(x, y, _cellWidth + 0.5, _cellHeight));
                }

                if (hasSel && IsCellSelected(bufRow, c, selStart, selEnd))
                {
                    var x = PaddingX + c * _cellWidth;
                    context.FillRectangle(SelectionBrush, new Rect(x, y, _cellWidth + 0.5, _cellHeight));
                }
            }
        }

        // Search match overlays
        if (_searchMatches.Count > 0)
        {
            for (var i = 0; i < _searchMatches.Count; i++)
            {
                var m = _searchMatches[i];
                var visRow = m.BufferRow - topBufferRow;
                if (visRow < 0 || visRow >= rows.Length) continue;

                var rect = new Rect(
                    PaddingX + m.StartCol * _cellWidth,
                    PaddingY + visRow * _cellHeight,
                    m.Length * _cellWidth,
                    _cellHeight);

                var isCurrent = activeMatch == m;
                context.FillRectangle(isCurrent ? ActiveSearchMatchBrush : SearchMatchBrush, rect);
                if (isCurrent)
                {
                    context.DrawRectangle(null, ActiveSearchBorderPen, rect);
                }
            }
        }

        // 2. Batched text runs per row (high-FPS Skia rendering)
        var runSb = new StringBuilder(128);
        for (var r = 0; r < rows.Length; r++)
        {
            var y = PaddingY + r * _cellHeight;
            if (y > Bounds.Height) break;

            var row = rows[r];
            var c = 0;
            while (c < row.Length)
            {
                var cell = row[c];
                if (cell.Character is ' ' or '\0' && !cell.Flags.HasFlag(TerminalCellFlags.Underline))
                {
                    c++;
                    continue;
                }

                var startCol = c;
                var fgColor = ResolveEffectiveForeground(cell, monoMode);
                var bold = cell.Flags.HasFlag(TerminalCellFlags.Bold);
                var italic = cell.Flags.HasFlag(TerminalCellFlags.Italic);
                var underline = cell.Flags.HasFlag(TerminalCellFlags.Underline);

                runSb.Clear();
                while (c < row.Length)
                {
                    var cur = row[c];
                    var curFg = ResolveEffectiveForeground(cur, monoMode);
                    var curBold = cur.Flags.HasFlag(TerminalCellFlags.Bold);
                    var curItalic = cur.Flags.HasFlag(TerminalCellFlags.Italic);
                    var curUnderline = cur.Flags.HasFlag(TerminalCellFlags.Underline);

                    if (curFg != fgColor || curBold != bold || curItalic != italic || curUnderline != underline)
                    {
                        break;
                    }

                    runSb.Append(cur.Character == '\0' ? ' ' : cur.Character);
                    c++;
                }

                var text = runSb.ToString().TrimEnd();
                if (text.Length == 0 && !underline)
                {
                    continue;
                }

                var x = PaddingX + startCol * _cellWidth;
                if (text.Length > 0)
                {
                    var typeface = new Typeface(
                        FontFamily,
                        italic ? FontStyle.Italic : FontStyle.Normal,
                        bold ? FontWeight.SemiBold : FontWeight.Normal);

                    var ft = new FormattedText(
                        text,
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        FontSize,
                        GetCachedBrush(fgColor));

                    context.DrawText(ft, new Point(x, y + 1));
                }

                if (underline)
                {
                    var ulY = y + _cellHeight - 2.0;
                    context.DrawLine(new Pen(GetCachedBrush(fgColor), 1.0), new Point(x, ulY), new Point(x + runSb.Length * _cellWidth, ulY));
                }
            }
        }

        // 3. Hovered link underline (clickable URL or file:line)
        if (_hoveredLink is not null)
        {
            var visRow = _hoveredLink.BufferRow - topBufferRow;
            if (visRow >= 0 && visRow < rows.Length)
            {
                var x1 = PaddingX + _hoveredLink.StartCol * _cellWidth;
                var x2 = x1 + _hoveredLink.Length * _cellWidth;
                var ulY = PaddingY + (visRow + 1) * _cellHeight - 2.0;
                context.DrawLine(LinkUnderlinePen, new Point(x1, ulY), new Point(x2, ulY));
            }
        }

        // 4. Blinking Liquid Glass Cursor
        var cursorVisRow = cursorBufRow - topBufferRow;
        if (cursorVisible && cursorVisRow >= 0 && cursorVisRow < rows.Length)
        {
            var cx = PaddingX + cursorCol * _cellWidth;
            var cy = PaddingY + cursorVisRow * _cellHeight;

            if (IsFocused)
            {
                if (_cursorBlinkOn)
                {
                    context.FillRectangle(CursorGlowBrush, new Rect(cx, cy + 1, _cellWidth, _cellHeight - 2));
                    context.FillRectangle(CursorBarBrush, new Rect(cx, cy + 1.5, 2.0, _cellHeight - 3.0));
                }
            }
            else
            {
                context.DrawRectangle(null, UnfocusedCursorPen, new Rect(cx + 0.5, cy + 1.5, Math.Max(6, _cellWidth - 1), _cellHeight - 3.0));
            }
        }

        // 5. Ultra-thin frosted scrollback indicator when scrolled up or history exists
        if (maxScroll > 0)
        {
            var trackHeight = Math.Max(20, Bounds.Height - 8);
            var totalLines = maxScroll + rows.Length;
            var thumbHeight = Math.Clamp(trackHeight * rows.Length / totalLines, 18, trackHeight);
            var progress = 1.0 - (double)_scrollOffset / maxScroll;
            var thumbTop = 4.0 + progress * (trackHeight - thumbHeight);
            context.FillRectangle(ScrollThumbBrush, new Rect(Bounds.Width - 4.5, thumbTop, 3.0, thumbHeight), 1.5f);
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (Session is not { IsRunning: true } session || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        // Filter out control characters handled in OnKeyDown
        if (e.Text.Length == 1 && e.Text[0] < 0x20)
        {
            return;
        }

        ClearSelection();
        _scrollOffset = 0;
        _cursorBlinkOn = true;
        session.Write(e.Text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var meta = e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var ctrlOrMeta = ctrl || meta;

        // IDE-level VS Code terminal shortcuts
        if (ctrlOrMeta && shift && e.Key == Key.C)
        {
            _ = CopySelectionAsync();
            e.Handled = true;
            return;
        }

        if (ctrlOrMeta && shift && e.Key == Key.V)
        {
            _ = PasteFromClipboardAsync();
            e.Handled = true;
            return;
        }

        if (ctrlOrMeta && shift && e.Key == Key.F)
        {
            FindRequested?.Invoke();
            e.Handled = true;
            return;
        }

        if (ctrlOrMeta && shift && e.Key == Key.A)
        {
            SelectAll();
            e.Handled = true;
            return;
        }

        // Let global IDE Command Palette (Ctrl+K) and Terminal toggle (Ctrl+`) bubble up cleanly
        if (ctrlOrMeta && !shift && (e.Key is Key.K or Key.OemTilde))
        {
            return;
        }

        if (ctrlOrMeta && shift && (e.Key is Key.P or Key.OemTilde or Key.B or Key.M))
        {
            return;
        }

        if (e.Key == Key.F5)
        {
            return;
        }

        // Scrollback shortcuts (Shift + PageUp / PageDown)
        if (shift && e.Key == Key.PageUp)
        {
            ScrollBy(Math.Max(3, (Buffer?.Rows ?? 20) - 2));
            e.Handled = true;
            return;
        }

        if (shift && e.Key == Key.PageDown)
        {
            ScrollBy(-Math.Max(3, (Buffer?.Rows ?? 20) - 2));
            e.Handled = true;
            return;
        }

        // VS Code Ctrl+C behavior: if text is selected, copy it; otherwise send SIGINT (\x03)
        if (ctrl && !shift && e.Key == Key.C)
        {
            if (HasSelection)
            {
                _ = CopySelectionAsync();
                ClearSelection();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        var session = Session;
        if (session is not { IsRunning: true })
        {
            return;
        }

        var seq = EncodeKeyToVt100(e.Key, e.KeyModifiers, Buffer?.ApplicationCursorKeys == true);
        if (seq is not null)
        {
            ClearSelection();
            _scrollOffset = 0;
            _cursorBlinkOn = true;
            session.Write(seq);
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();

        var pt = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;

        if (props.IsMiddleButtonPressed)
        {
            _ = PasteFromClipboardAsync();
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
        {
            return;
        }

        var cellPos = PointToCellPosition(pt);

        // Ctrl+Click (or Meta+Click) opens file:line or URL link immediately (just like VS Code!)
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            var link = Buffer?.DetectLinkAt(cellPos.BufferRow, cellPos.Col);
            if (link is not null)
            {
                LinkActivated?.Invoke(link);
                e.Handled = true;
                return;
            }
        }

        if (e.ClickCount == 2 && Buffer is not null)
        {
            var (startCol, endCol) = Buffer.GetWordBoundsAt(cellPos.BufferRow, cellPos.Col);
            _selectionStart = new TerminalCellPosition(cellPos.BufferRow, startCol);
            _selectionEnd = new TerminalCellPosition(cellPos.BufferRow, endCol);
            _isSelecting = false;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 3 && Buffer is not null)
        {
            _selectionStart = new TerminalCellPosition(cellPos.BufferRow, 0);
            _selectionEnd = new TerminalCellPosition(cellPos.BufferRow, Math.Max(0, Buffer.Columns - 1));
            _isSelecting = false;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        _selectionStart = cellPos;
        _selectionEnd = null;
        _isSelecting = true;
        e.Pointer.Capture(this);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pt = e.GetPosition(this);
        var cellPos = PointToCellPosition(pt);

        if (_isSelecting)
        {
            _selectionEnd = cellPos;
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        var link = Buffer?.DetectLinkAt(cellPos.BufferRow, cellPos.Col);
        if (!Equals(link, _hoveredLink))
        {
            _hoveredLink = link;
            Cursor = link is not null
                ? new Cursor(StandardCursorType.Hand)
                : new Cursor(StandardCursorType.Ibeam);

            ToolTip.SetTip(this, link is not null
                ? $"Ctrl+Click: открыть {link.DisplayText}"
                : null);

            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isSelecting)
        {
            _isSelecting = false;
            e.Pointer.Capture(null);

            if (_selectionStart.HasValue && _selectionEnd.HasValue && _selectionStart.Value == _selectionEnd.Value)
            {
                ClearSelection();
            }

            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var deltaLines = (int)Math.Round(e.Delta.Y * 3.0);
        if (deltaLines != 0)
        {
            ScrollBy(deltaLines);
            e.Handled = true;
        }
    }

    private void ScrollBy(int deltaLines)
    {
        var maxScroll = Buffer?.ScrollbackCount ?? 0;
        var next = Math.Clamp(_scrollOffset + deltaLines, 0, maxScroll);
        if (next != _scrollOffset)
        {
            _scrollOffset = next;
            InvalidateVisual();
        }
    }

    private void ScrollToBufferRow(int targetBufferRow)
    {
        var buf = Buffer;
        if (buf is null) return;

        var total = buf.TotalLineCount;
        var rows = buf.Rows;
        var maxScroll = buf.ScrollbackCount;
        if (maxScroll == 0)
        {
            _scrollOffset = 0;
            return;
        }

        var desiredTop = Math.Clamp(targetBufferRow - rows / 2, 0, Math.Max(0, total - rows));
        _scrollOffset = Math.Clamp(total - rows - desiredTop, 0, maxScroll);
    }

    private void RefreshSearchMatches(bool scrollToActive)
    {
        var buf = Buffer;
        var query = SearchQuery;
        if (buf is null || string.IsNullOrEmpty(query))
        {
            _searchMatches = [];
            _activeSearchMatchIndex = -1;
            PublishSearchStatus();
            return;
        }

        _searchMatches = buf.Search(query, matchCase: false);
        if (_searchMatches.Count == 0)
        {
            _activeSearchMatchIndex = -1;
            PublishSearchStatus();
            return;
        }

        // Start from the most recent (bottom-most) match, just like VS Code terminal search
        _activeSearchMatchIndex = _searchMatches.Count - 1;
        if (scrollToActive)
        {
            ScrollToBufferRow(_searchMatches[_activeSearchMatchIndex].BufferRow);
        }

        PublishSearchStatus();
    }

    private void PublishSearchStatus()
    {
        var status = string.IsNullOrEmpty(SearchQuery)
            ? string.Empty
            : _searchMatches.Count == 0
                ? "0 / 0"
                : $"{_activeSearchMatchIndex + 1} / {_searchMatches.Count}";

        SearchStatusChanged?.Invoke(status);
    }

    private void OnBufferChanged()
    {
        if (Interlocked.Exchange(ref _renderPending, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _renderPending, 0);
            if (!string.IsNullOrEmpty(SearchQuery))
            {
                RefreshSearchMatches(scrollToActive: false);
            }
            InvalidateVisual();
        }, DispatcherPriority.Render);
    }

    private void MeasureCellMetrics()
    {
        var ft = new FormattedText(
            "MMMMMMMMMM",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily),
            FontSize,
            Brushes.White);

        _cellWidth = Math.Max(5.5, ft.Width / 10.0);
        _cellHeight = Math.Max(13.0, Math.Ceiling(ft.Height * 1.18));
    }

    private void SyncGridSizeToBounds(Size size)
    {
        if (Buffer is null || size.Width < 40 || size.Height < 24)
        {
            return;
        }

        var cols = Math.Clamp((int)((size.Width - PaddingX * 2 - 6) / _cellWidth), 20, 300);
        var rows = Math.Clamp((int)((size.Height - PaddingY * 2) / _cellHeight), 4, 120);

        if (Buffer.Columns != cols || Buffer.Rows != rows)
        {
            Buffer.Resize(cols, rows);
            Session?.Resize(cols, rows);
        }
    }

    private TerminalCellPosition PointToCellPosition(Point pt)
    {
        var buf = Buffer;
        if (buf is null) return new TerminalCellPosition(0, 0);

        var visRow = Math.Clamp((int)((pt.Y - PaddingY) / _cellHeight), 0, Math.Max(0, buf.Rows - 1));
        var col = Math.Clamp((int)((pt.X - PaddingX) / _cellWidth), 0, Math.Max(0, buf.Columns - 1));
        return new TerminalCellPosition(_lastTopBufferRow + visRow, col);
    }

    private bool TryGetNormalizedSelection(out TerminalCellPosition start, out TerminalCellPosition end)
    {
        if (!_selectionStart.HasValue || !_selectionEnd.HasValue)
        {
            start = default;
            end = default;
            return false;
        }

        start = _selectionStart.Value;
        end = _selectionEnd.Value;
        if (start.CompareTo(end) > 0)
        {
            (start, end) = (end, start);
        }
        return true;
    }

    private static bool IsCellSelected(int row, int col, TerminalCellPosition start, TerminalCellPosition end)
    {
        if (row < start.BufferRow || row > end.BufferRow) return false;
        if (row == start.BufferRow && col < start.Col) return false;
        if (row == end.BufferRow && col > end.Col) return false;
        return true;
    }

    private static Color ResolveEffectiveForeground(TerminalCell cell, bool monoMode)
    {
        if (cell.Flags.HasFlag(TerminalCellFlags.Inverse))
        {
            return cell.Background.Kind == TerminalColorKind.Default
                ? TerminalPalette.DefaultInverseForeground
                : TerminalPalette.ResolveForeground(cell.Background, TerminalCellFlags.None, monoMode);
        }

        return TerminalPalette.ResolveForeground(cell.Foreground, cell.Flags, monoMode);
    }

    private SolidColorBrush GetCachedBrush(Color color)
    {
        if (!_brushCache.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush(color);
            _brushCache[color] = brush;
        }
        return brush;
    }

    private ContextMenu BuildContextMenu()
    {
        var copyItem = new MenuItem { Header = "Копировать (Ctrl+Shift+C)" };
        copyItem.Click += (_, _) => _ = CopySelectionAsync();

        var pasteItem = new MenuItem { Header = "Вставить (Ctrl+Shift+V)" };
        pasteItem.Click += (_, _) => _ = PasteFromClipboardAsync();

        var selectAllItem = new MenuItem { Header = "Выделить всё (Ctrl+Shift+A)" };
        selectAllItem.Click += (_, _) => SelectAll();

        var findItem = new MenuItem { Header = "Поиск в терминале (Ctrl+Shift+F)" };
        findItem.Click += (_, _) => FindRequested?.Invoke();

        var openLinkItem = new MenuItem { Header = "Открыть ссылку / файл под курсором" };
        openLinkItem.Click += (_, _) =>
        {
            if (_hoveredLink is not null)
            {
                LinkActivated?.Invoke(_hoveredLink);
            }
        };

        var clearItem = new MenuItem { Header = "Очистить терминал" };
        clearItem.Click += (_, _) =>
        {
            Buffer?.ClearAll();
            ClearRequested?.Invoke();
        };

        var menu = new ContextMenu
        {
            Items =
            {
                copyItem,
                pasteItem,
                selectAllItem,
                new Separator(),
                findItem,
                openLinkItem,
                new Separator(),
                clearItem
            }
        };

        menu.Opening += (_, _) =>
        {
            copyItem.IsEnabled = HasSelection;
            openLinkItem.IsEnabled = _hoveredLink is not null;
        };

        return menu;
    }

    public static string? EncodeKeyToVt100(Key key, KeyModifiers modifiers, bool appCursorKeys)
    {
        var ctrl = modifiers.HasFlag(KeyModifiers.Control);

        if (ctrl && key is >= Key.A and <= Key.Z)
        {
            var ctrlCode = (char)(key - Key.A + 1);
            return ctrlCode.ToString();
        }

        if (ctrl && key == Key.OemOpenBrackets) return "\x1b";
        if (ctrl && key == Key.OemCloseBrackets) return "\x1d";
        if (ctrl && key == Key.OemPipe) return "\x1c";

        var arrowPrefix = appCursorKeys ? "\x1bO" : "\x1b[";

        return key switch
        {
            Key.Enter or Key.Return => "\r",
            Key.Back => "\x7f",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up => arrowPrefix + "A",
            Key.Down => arrowPrefix + "B",
            Key.Right => arrowPrefix + "C",
            Key.Left => arrowPrefix + "D",
            Key.Home => appCursorKeys ? "\x1bOH" : "\x1b[H",
            Key.End => appCursorKeys ? "\x1bOF" : "\x1b[F",
            Key.Insert => "\x1b[2~",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            Key.F1 => "\x1bOP",
            Key.F2 => "\x1bOQ",
            Key.F3 => "\x1bOR",
            Key.F4 => "\x1bOS",
            Key.F5 => "\x1b[15~",
            Key.F6 => "\x1b[17~",
            Key.F7 => "\x1b[18~",
            Key.F8 => "\x1b[19~",
            Key.F9 => "\x1b[20~",
            Key.F10 => "\x1b[21~",
            Key.F11 => "\x1b[23~",
            Key.F12 => "\x1b[24~",
            _ => null
        };
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Folding;
using AvaloniaEdit.TextMate;
using TextMateSharp.Grammars;
using TextMateSharp.Themes;
using Zoon.Core.Documents;
using Zoon.Editor.Editing;
using Zoon.Editor.Highlighting;
using Zoon.Editor.Margins;
using Zoon.Editor.Search;
using Zoon.Sdk.Models;

namespace Zoon.Editor.Controls;

/// <summary>
/// Полноценная переиспользуемая панель редактора кода Zoon IDE:
/// TextMateSharp + Code Folding + Auto-Pairs/Auto-Tags + Bracket Highlight + Find/Replace Highlight + Интерактивная миникарта.
/// </summary>
public partial class ZoonCodeEditorPane : UserControl
{
    public static readonly StyledProperty<double> EditorFontSizeProperty =
        AvaloniaProperty.Register<ZoonCodeEditorPane, double>(nameof(EditorFontSize), 13.0);

    public static readonly StyledProperty<bool> ShowMinimapProperty =
        AvaloniaProperty.Register<ZoonCodeEditorPane, bool>(nameof(ShowMinimap), true);

    public double EditorFontSize
    {
        get => GetValue(EditorFontSizeProperty);
        set => SetValue(EditorFontSizeProperty, value);
    }

    public bool ShowMinimap
    {
        get => GetValue(ShowMinimapProperty);
        set => SetValue(ShowMinimapProperty, value);
    }

    public TextEditor Editor => InnerEditor;
    public OpenDocument? CurrentDocument { get; private set; }

    public event Action<OpenDocument, string>? DocumentTextChanged;
    public event Action? SaveRequested;
    public event Action<ZoonCodeEditorPane>? PaneFocused;
    public event Action<int>? BreakpointToggled;
    public event Action<OpenDocument, int>? CompletionRequested;
    public event Action<OpenDocument, int>? HoverRequested;
    public event Action<OpenDocument, int>? GoToDefinitionRequested;
    public event Action<OpenDocument, int>? QuickFixRequested;
    public event Func<OpenDocument, string, string?>? EmmetExpandRequested;

    private readonly CodeFoldingStrategy _foldingStrategy = new();
    private readonly DispatcherTimer _foldingDebounce;

    private RegistryOptions? _textMateRegistry;
    private TextMate.Installation? _textMateInstallation;
    private FoldingManager? _foldingManager;
    private MonochromeBracketHighlightRenderer? _bracketRenderer;
    private SearchMatchHighlightRenderer? _searchRenderer;
    private DiagnosticSquiggleRenderer? _diagnosticRenderer;
    private EditorGutterMargin? _gutterMargin;
    private LanguageId _currentLanguage = LanguageId.PlainText;
    private bool _isSyncingText;
    private bool _isSyncingMinimapScroll;

    static ZoonCodeEditorPane()
    {
        EditorFontSizeProperty.Changed.AddClassHandler<ZoonCodeEditorPane>((pane, _) =>
        {
            pane.InnerEditor.FontSize = pane.EditorFontSize;
        });

        ShowMinimapProperty.Changed.AddClassHandler<ZoonCodeEditorPane>((pane, _) =>
        {
            pane.Minimap.IsVisible = pane.ShowMinimap;
        });
    }

    public ZoonCodeEditorPane()
    {
        InitializeComponent();

        InnerEditor.FontSize = EditorFontSize;
        Minimap.IsVisible = ShowMinimap;

        _foldingDebounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _foldingDebounce.Tick += (_, _) =>
        {
            _foldingDebounce.Stop();
            UpdateFoldingsNow();
        };

        InitializeEditorFeatures();
    }

    public void ApplyTheme(IRawTheme rawTheme)
    {
        try
        {
            _textMateInstallation?.SetTheme(rawTheme);
        }
        catch
        {
            // Keep existing theme if loading fails
        }

        ApplyMonochromeChrome();
    }

    public void LoadDocument(OpenDocument? document)
    {
        DismissIntelliSense();
        DismissSignatureHelp();
        CurrentDocument = document;
        _currentLanguage = document?.Language.Id ?? LanguageId.PlainText;

        _isSyncingText = true;
        try
        {
            var text = document?.Content ?? string.Empty;
            InnerEditor.Text = text;
            Minimap.SourceText = text;

            if (document is not null && _textMateRegistry is not null && _textMateInstallation is not null)
            {
                var ext = document.Language.TextMateExtension;
                var lang = _textMateRegistry.GetLanguageByExtension(ext);
                if (lang is not null)
                {
                    var scope = _textMateRegistry.GetScopeByLanguageId(lang.Id);
                    if (!string.IsNullOrEmpty(scope))
                    {
                        _textMateInstallation.SetGrammar(scope);
                        ApplyMonochromeChrome();
                    }
                }
            }

            UpdateFoldingsNow();
            _bracketRenderer?.UpdateCaretOffset(InnerEditor.Document, InnerEditor.CaretOffset);
            SyncMinimapViewport();
        }
        catch
        {
            // Ignore grammar resolution edge cases
        }
        finally
        {
            _isSyncingText = false;
        }
    }

    public void SyncExternalText(string text)
    {
        if (string.Equals(InnerEditor.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        _isSyncingText = true;
        try
        {
            var caret = Math.Clamp(InnerEditor.CaretOffset, 0, text.Length);
            InnerEditor.Text = text;
            InnerEditor.CaretOffset = caret;
            Minimap.SourceText = text;
            ScheduleFoldingUpdate();
        }
        finally
        {
            _isSyncingText = false;
        }
    }

    public void HighlightSearchMatches(IReadOnlyList<SearchMatch> matches, int activeIndex, bool scrollToActive)
    {
        _searchRenderer?.UpdateMatches(matches, activeIndex);
        if (scrollToActive && activeIndex >= 0 && activeIndex < matches.Count)
        {
            var match = matches[activeIndex];
            InnerEditor.Select(match.StartOffset, match.Length);
            InnerEditor.ScrollTo(match.LineNumber, match.Column);
            SyncMinimapViewport();
        }
    }

    public void ClearSearchHighlights()
    {
        _searchRenderer?.Clear();
    }

    public void UpdateDiagnostics(IReadOnlyList<DiagnosticItem> diagnostics)
    {
        _diagnosticRenderer?.UpdateDiagnostics(diagnostics);
    }

    public void UpdateBreakpoints(IEnumerable<int> lines)
    {
        _gutterMargin?.SetBreakpoints(lines);
    }

    public void UpdateGutterDiff(IReadOnlyDictionary<int, EditorGutterDiffKind> diffLines)
    {
        _gutterMargin?.SetGutterDiff(diffLines);
    }

    public void UpdateActiveDebugLine(int? line)
    {
        _gutterMargin?.SetActiveDebugLine(line);
        if (line.HasValue)
        {
            ScrollToLine(line.Value);
        }
    }

    public int GetCaretOffset() => Math.Clamp(InnerEditor.CaretOffset, 0, InnerEditor.Document?.TextLength ?? 0);

    public string GetCurrentLineText()
    {
        if (InnerEditor.Document is null || InnerEditor.Document.LineCount == 0) return string.Empty;
        var line = InnerEditor.Document.GetLineByOffset(GetCaretOffset());
        return InnerEditor.Document.GetText(line.Offset, line.Length);
    }

    public void ReplaceCurrentLineSegment(string oldValue, string newValue)
    {
        if (InnerEditor.Document is null || string.IsNullOrEmpty(oldValue)) return;
        var line = InnerEditor.Document.GetLineByOffset(GetCaretOffset());
        var lineText = InnerEditor.Document.GetText(line.Offset, line.Length);
        var idx = lineText.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            InnerEditor.Document.Replace(line.Offset + idx, oldValue.Length, newValue);
        }
    }

    public void InsertCompletionText(string insertText)
    {
        if (InnerEditor.Document is null || string.IsNullOrEmpty(insertText)) return;
        var caret = GetCaretOffset();
        var start = caret;
        while (start > 0 && (char.IsLetterOrDigit(InnerEditor.Document.GetCharAt(start - 1)) ||
                             InnerEditor.Document.GetCharAt(start - 1) is '_' or '-' or '$'))
        {
            start--;
        }

        InnerEditor.Document.Replace(start, caret - start, insertText);
        InnerEditor.CaretOffset = start + insertText.Length;
        InnerEditor.Focus();
    }

    public void ApplyTextEdit(int startOffset, int length, string replacement)
    {
        if (InnerEditor.Document is null) return;
        var clampedStart = Math.Clamp(startOffset, 0, InnerEditor.Document.TextLength);
        var clampedLen = Math.Clamp(length, 0, InnerEditor.Document.TextLength - clampedStart);
        InnerEditor.Document.Replace(clampedStart, clampedLen, replacement);
        InnerEditor.CaretOffset = clampedStart + replacement.Length;
        InnerEditor.Focus();
    }

    public void ScrollToLine(int lineNumber)
    {
        if (InnerEditor.Document is null || InnerEditor.Document.LineCount == 0)
        {
            return;
        }

        var clamped = Math.Clamp(lineNumber, 1, InnerEditor.Document.LineCount);
        var line = InnerEditor.Document.GetLineByNumber(clamped);
        InnerEditor.CaretOffset = line.Offset;
        InnerEditor.ScrollTo(clamped, 1);
        InnerEditor.Focus();
        SyncMinimapViewport();
    }

    public void FoldAll()
    {
        if (_foldingManager is null) return;
        foreach (var section in _foldingManager.AllFoldings)
        {
            section.IsFolded = true;
        }
    }

    public void UnfoldAll()
    {
        if (_foldingManager is null) return;
        foreach (var section in _foldingManager.AllFoldings)
        {
            section.IsFolded = false;
        }
    }

    private void InitializeEditorFeatures()
    {
        try
        {
            _textMateRegistry = new RegistryOptions(ThemeName.DarkPlus);
            _textMateInstallation = InnerEditor.InstallTextMate(_textMateRegistry, true);
        }
        catch
        {
            // Fallback to plain monochrome rendering
        }

        ApplyMonochromeChrome();

        // Code Folding Manager with subtle monochrome markers
        try
        {
            _foldingManager = FoldingManager.Install(InnerEditor.TextArea);
            foreach (var margin in InnerEditor.TextArea.LeftMargins)
            {
                if (margin is FoldingMargin foldingMargin)
                {
                    foldingMargin.FoldingMarkerBrush = SolidColorBrush.Parse("#666666");
                    foldingMargin.SelectedFoldingMarkerBrush = SolidColorBrush.Parse("#D4D4D4");
                    foldingMargin.FoldingMarkerBackgroundBrush = Brushes.Transparent;
                    foldingMargin.SelectedFoldingMarkerBackgroundBrush = SolidColorBrush.Parse("#14FFFFFF");
                }
                else if (margin is LineNumberMargin lineMargin)
                {
                    lineMargin.Margin = new Thickness(10, 0, 14, 0);
                }
            }
        }
        catch
        {
            // Continue without folding if margin fails
        }

        _gutterMargin = new EditorGutterMargin();
        _gutterMargin.BreakpointToggled += line => BreakpointToggled?.Invoke(line);
        InnerEditor.TextArea.LeftMargins.Insert(0, _gutterMargin);

        _bracketRenderer = new MonochromeBracketHighlightRenderer(InnerEditor.TextArea.TextView);
        _searchRenderer = new SearchMatchHighlightRenderer(InnerEditor.TextArea.TextView);
        _diagnosticRenderer = new DiagnosticSquiggleRenderer(InnerEditor.TextArea.TextView);
        InnerEditor.TextArea.TextView.BackgroundRenderers.Add(_bracketRenderer);
        InnerEditor.TextArea.TextView.BackgroundRenderers.Add(_searchRenderer);
        InnerEditor.TextArea.TextView.BackgroundRenderers.Add(_diagnosticRenderer);

        InnerEditor.TextArea.TextView.Margin = new Thickness(4, 4, 16, 8);
        InnerEditor.Options.IndentationSize = 2;
        InnerEditor.Options.ConvertTabsToSpaces = true;
        InnerEditor.Options.LineHeightFactor = 1.40;
        InnerEditor.Options.HighlightCurrentLine = true;
        InnerEditor.Options.EnableHyperlinks = false;

        InnerEditor.TextChanged += OnEditorTextChanged;
        InnerEditor.TextArea.TextEntered += OnTextAreaTextEntered;
        InnerEditor.TextArea.KeyDown += OnTextAreaKeyDown;
        InnerEditor.TextArea.Caret.PositionChanged += OnCaretPositionChanged;
        InnerEditor.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            SyncMinimapViewport();
            if (IsCompletionPopupOpen || IsSignatureHelpOpen)
            {
                PositionIntelliSenseOverlays();
            }
        };
        InnerEditor.GotFocus += (_, _) => PaneFocused?.Invoke(this);

        Minimap.ScrollRequested += OnMinimapScrollRequested;
        InitializeVisualStudioIntelliSense();
    }

    private void ApplyMonochromeChrome()
    {
        InnerEditor.Background = Brushes.Transparent;
        InnerEditor.Foreground = SolidColorBrush.Parse("#E5E5E5");
        InnerEditor.LineNumbersForeground = SolidColorBrush.Parse("#595959");
        InnerEditor.TextArea.SelectionBrush = SolidColorBrush.Parse("#2EFFFFFF");
        InnerEditor.TextArea.SelectionForeground = null;
        InnerEditor.TextArea.Caret.CaretBrush = Brushes.White;

        var textView = InnerEditor.TextArea.TextView;
        textView.CurrentLineBackground = SolidColorBrush.Parse("#08FFFFFF");
        textView.CurrentLineBorder = new Pen(SolidColorBrush.Parse("#12FFFFFF"), 1);
        textView.LinkTextForegroundBrush = SolidColorBrush.Parse("#D4D4D4");
        textView.NonPrintableCharacterBrush = SolidColorBrush.Parse("#38FFFFFF");
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_isSyncingText)
        {
            return;
        }

        var text = InnerEditor.Text ?? string.Empty;
        Minimap.SourceText = text;

        if (CurrentDocument is not null)
        {
            DocumentTextChanged?.Invoke(CurrentDocument, text);
        }

        ScheduleFoldingUpdate();
        _bracketRenderer?.UpdateCaretOffset(InnerEditor.Document, InnerEditor.CaretOffset);
        SyncMinimapViewport();
        HandleIntelliSenseOnDocumentChanged();
    }

    private void OnTextAreaTextEntered(object? sender, TextInputEventArgs e)
    {
        if (_isSyncingText || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        AutoPairHandler.HandleTextEntered(InnerEditor, e.Text, _currentLanguage);
        HandleIntelliSenseOnTextEntered(e.Text);
    }

    private void OnTextAreaKeyDown(object? sender, KeyEventArgs e)
    {
        if (_isSyncingText)
        {
            return;
        }

        var ctrlOrMeta = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        if (ctrlOrMeta && e.Key == Key.Space && CurrentDocument is not null)
        {
            CompletionRequested?.Invoke(CurrentDocument, GetCaretOffset());
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F12 && CurrentDocument is not null)
        {
            GoToDefinitionRequested?.Invoke(CurrentDocument, GetCaretOffset());
            e.Handled = true;
            return;
        }

        if ((alt && e.Key == Key.Enter || (ctrlOrMeta && e.Key == Key.OemPeriod)) && CurrentDocument is not null)
        {
            QuickFixRequested?.Invoke(CurrentDocument, GetCaretOffset());
            e.Handled = true;
            return;
        }

        if (ctrlOrMeta && e.Key == Key.I && CurrentDocument is not null)
        {
            HoverRequested?.Invoke(CurrentDocument, GetCaretOffset());
            e.Handled = true;
            return;
        }

        // Emmet Tab expansion for HTML / TSX / JSX / AXAML
        if (e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None &&
            CurrentDocument is not null && EmmetExpandRequested is not null &&
            _currentLanguage is LanguageId.Html or LanguageId.TypeScriptReact or LanguageId.JavaScriptReact or LanguageId.Axaml)
        {
            var caret = GetCaretOffset();
            var line = InnerEditor.Document.GetLineByOffset(caret);
            var before = InnerEditor.Document.GetText(line.Offset, caret - line.Offset);
            var tokenStart = before.Length;
            while (tokenStart > 0 && !char.IsWhiteSpace(before[tokenStart - 1]))
            {
                tokenStart--;
            }

            var abbr = before[tokenStart..];
            if (!string.IsNullOrWhiteSpace(abbr))
            {
                var expanded = EmmetExpandRequested.Invoke(CurrentDocument, abbr);
                if (!string.IsNullOrEmpty(expanded))
                {
                    InnerEditor.Document.Replace(line.Offset + tokenStart, abbr.Length, expanded);
                    e.Handled = true;
                    return;
                }
            }
        }

        AutoPairHandler.HandleKeyDown(InnerEditor, e);
    }

    private void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        _bracketRenderer?.UpdateCaretOffset(InnerEditor.Document, InnerEditor.CaretOffset);
        HandleIntelliSenseOnCaretMoved();
    }

    private void ScheduleFoldingUpdate()
    {
        _foldingDebounce.Stop();
        _foldingDebounce.Start();
    }

    private void UpdateFoldingsNow()
    {
        if (_foldingManager is null || InnerEditor.Document is null)
        {
            return;
        }

        try
        {
            _foldingStrategy.UpdateFoldings(_foldingManager, InnerEditor.Document, _currentLanguage);
        }
        catch
        {
            // Safe guard against transient edits
        }
    }

    private void SyncMinimapViewport()
    {
        if (_isSyncingMinimapScroll || InnerEditor.Document is null)
        {
            return;
        }

        var textView = InnerEditor.TextArea.TextView;
        var docHeight = Math.Max(textView.DocumentHeight, 1.0);
        var viewHeight = Math.Max(textView.Bounds.Height, 1.0);

        Minimap.ViewportHeightRatio = Math.Clamp(viewHeight / docHeight, 0.14, 1.0);
        var maxScroll = Math.Max(docHeight - viewHeight, 1.0);
        Minimap.ViewportStartRatio = Math.Clamp(textView.ScrollOffset.Y / maxScroll, 0.0, 1.0);
    }

    private void OnMinimapScrollRequested(double ratio)
    {
        if (InnerEditor.Document is null || InnerEditor.Document.LineCount == 0)
        {
            return;
        }

        _isSyncingMinimapScroll = true;
        try
        {
            var targetLine = Math.Clamp((int)Math.Round(1 + ratio * (InnerEditor.Document.LineCount - 1)), 1, InnerEditor.Document.LineCount);
            InnerEditor.ScrollTo(targetLine, 1);
        }
        finally
        {
            _isSyncingMinimapScroll = false;
        }
    }

    private void OnCutClick(object? sender, RoutedEventArgs e) => InnerEditor.Cut();
    private void OnCopyClick(object? sender, RoutedEventArgs e) => InnerEditor.Copy();
    private void OnPasteClick(object? sender, RoutedEventArgs e) => InnerEditor.Paste();
    private void OnSelectAllClick(object? sender, RoutedEventArgs e) => InnerEditor.SelectAll();
    private void OnFoldAllClick(object? sender, RoutedEventArgs e) => FoldAll();
    private void OnUnfoldAllClick(object? sender, RoutedEventArgs e) => UnfoldAll();
    private void OnSaveClick(object? sender, RoutedEventArgs e) => SaveRequested?.Invoke();
}

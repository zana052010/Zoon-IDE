using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Zoon.Core.Documents;
using Zoon.Lsp.Completion;
using Zoon.Lsp.Orchestration;
using Zoon.Lsp.Protocol;
using Zoon.Sdk.Models;

namespace Zoon.Editor.Controls;

public partial class ZoonCodeEditorPane
{
    private static readonly IBrush RowSelectedBg = SolidColorBrush.Parse("#24FFFFFF");
    private static readonly IBrush RowSelectedBorder = SolidColorBrush.Parse("#48FFFFFF");
    private static readonly IBrush RowHoverBg = SolidColorBrush.Parse("#14FFFFFF");
    private static readonly IBrush RowActiveAccentBar = SolidColorBrush.Parse("#F2F2F2");
    private static readonly IBrush MatchBoldForeground = SolidColorBrush.Parse("#FFFFFF");
    private static readonly IBrush SelectedNormalForeground = SolidColorBrush.Parse("#D8D8D8");
    private static readonly IBrush UnselectedNormalForeground = SolidColorBrush.Parse("#B4B4B4");
    private static readonly IBrush RightTypeForeground = SolidColorBrush.Parse("#7C7C7C");
    private static readonly IBrush IconStrokeActive = SolidColorBrush.Parse("#F5F5F5");
    private static readonly IBrush IconStrokeNormal = SolidColorBrush.Parse("#A8A8A8");
    private static readonly IBrush FilterActiveBg = SolidColorBrush.Parse("#2AFFFFFF");
    private static readonly IBrush FilterActiveFg = SolidColorBrush.Parse("#FFFFFF");
    private static readonly IBrush FilterInactiveFg = SolidColorBrush.Parse("#969696");

    private static readonly Dictionary<CompletionKind, Geometry> VsKindIcons = new()
    {
        // Method / Function: Isometric 3D cube (Visual Studio Method glyph)
        [CompletionKind.Method] = Geometry.Parse("M12,3 L20,7.5 V16.5 L12,21 L4,16.5 V7.5 Z M12,12 L20,7.5 M12,12 L4,7.5 M12,12 V21"),
        // Class / Struct / Type: Connected hierarchy nodes
        [CompletionKind.Class] = Geometry.Parse("M4,4 H11 V9.5 H4 Z M13,14.5 H20 V20 H13 Z M7.5,9.5 V17.2 H13"),
        // Property: Slider / Wrench control
        [CompletionKind.Property] = Geometry.Parse("M4,8 H20 M9,5 V11 M4,16 H20 M15,13 V19"),
        // Field: Diamond field block
        [CompletionKind.Field] = Geometry.Parse("M12,4 L20,12 L12,20 L4,12 Z"),
        // Variable / Parameter: Rounded box with inner dot
        [CompletionKind.Variable] = Geometry.Parse("M5,6 A2,2 0 0,1 7,4 H17 A2,2 0 0,1 19,6 V18 A2,2 0 0,1 17,20 H7 A2,2 0 0,1 5,18 Z M9,12 H15"),
        // Enum: Stacked enum list
        [CompletionKind.Enum] = Geometry.Parse("M4,5 H20 V9.5 H4 Z M8,14 H20 M8,18.5 H17"),
        // Namespace: Curly braces { }
        [CompletionKind.Namespace] = Geometry.Parse("M8.5,4 C6.5,4 5.5,5 5.5,7 V10 C5.5,11 4.2,12 3,12 C4.2,12 5.5,13 5.5,14 V17 C5.5,19 6.5,20 8.5,20 M15.5,4 C17.5,4 18.5,5 18.5,7 V10 C18.5,11 19.8,12 21,12 C19.8,12 18.5,13 18.5,14 V17 C18.5,19 17.5,20 15.5,20"),
        // Header file: Document with # header
        [CompletionKind.Header] = Geometry.Parse("M6,3 H14.5 L19,7.5 V21 H6 Z M14.5,3 V7.5 H19 M9.5,13 H15.5 M9.5,16.5 H14"),
        // Snippet: Code template card with dashed bottom
        [CompletionKind.Snippet] = Geometry.Parse("M4.5,4.5 H19.5 V15 H4.5 Z M5,19.5 H8.5 M10.5,19.5 H14 M16,19.5 H19.5"),
        // Keyword: Code chevrons
        [CompletionKind.Keyword] = Geometry.Parse("M8,8 L4,12 L8,16 M16,8 L20,12 L16,16"),
        // HTML / JSX Tag: < / >
        [CompletionKind.Tag] = Geometry.Parse("M8,7 L3.5,12 L8,17 M16,7 L20.5,12 L16,17 M13.5,5.5 L10.5,18.5"),
        // CSS Property: Style cascade
        [CompletionKind.CssProperty] = Geometry.Parse("M4,7 H16 M8,12 H20 M6,17 H18")
    };

    private IReadOnlyList<CompletionSuggestion> _sessionAllCandidates = [];
    private IReadOnlyList<ScoredCompletionItem> _filteredItems = [];
    private readonly List<Border> _renderedRowBorders = [];
    private CompletionKind? _activeKindFilter;
    private int _selectedIndex;
    private int _sessionReplaceStart;
    private int _sessionLineNumber;
    private bool _sessionExplicitOrTriggerChar;
    private bool _isApplyingCompletionEdit;
    private bool _isUpdatingTextFromUserTyping;
    private CancellationTokenSource? _completionCts;

    private SignatureHelpResult? _activeSignatureHelp;
    private int _activeSignatureIndex;
    private CompletionSuggestion? _activeGhostSuggestion;

    public LanguageIntelligenceService? IntelligenceService { get; set; }

    public bool IsCompletionPopupOpen => CompletionListCard.IsVisible;
    public bool IsSignatureHelpOpen => SignatureHelpCard.IsVisible;
    public IReadOnlyList<CompletionSuggestion> ActiveCompletions => _filteredItems.Select(f => f.Suggestion).ToList();
    public CompletionSuggestion? SelectedCompletion =>
        _selectedIndex >= 0 && _selectedIndex < _filteredItems.Count ? _filteredItems[_selectedIndex].Suggestion : null;

    public event Action<IReadOnlyList<CompletionSuggestion>, bool>? CompletionStateChanged;

    private void InitializeVisualStudioIntelliSense()
    {
        // Intercept navigation/commit keys in Tunnel BEFORE AvaloniaEdit's TextArea consumes Up/Down/Enter/Tab!
        InnerEditor.TextArea.AddHandler(
            KeyDownEvent,
            OnTextAreaTunnelKeyDown,
            RoutingStrategies.Tunnel);

        InnerEditor.TextArea.PointerPressed += (_, _) =>
        {
            DismissIntelliSense();
        };

        InnerEditor.LostFocus += (_, _) =>
        {
            if (!IsKeyboardFocusWithin)
            {
                DismissIntelliSense();
                DismissSignatureHelp();
            }
        };
    }

    private void OnTextAreaTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (_isSyncingText || CurrentDocument is null)
        {
            return;
        }

        var ctrlOrMeta = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        // Ctrl+Shift+Space -> Explicit Parameter Info (Signature Help)
        if (ctrlOrMeta && shift && e.Key == Key.Space)
        {
            _ = ShowSignatureHelpAtOffsetAsync(GetCaretOffset());
            e.Handled = true;
            return;
        }

        // Ctrl+Space -> Explicit IntelliSense Popup
        if (ctrlOrMeta && !shift && e.Key == Key.Space)
        {
            _ = ShowCompletionsAtOffsetAsync(GetCaretOffset(), explicitTrigger: true);
            e.Handled = true;
            return;
        }

        // Active Completion Dropdown Keyboard Control (Visual Studio ergonomics)
        if (IsCompletionPopupOpen && _filteredItems.Count > 0)
        {
            if (e.Key == Key.Down && !ctrlOrMeta && !alt)
            {
                MoveCompletionSelection(+1);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up && !ctrlOrMeta && !alt)
            {
                MoveCompletionSelection(-1);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.PageDown)
            {
                MoveCompletionSelection(+8);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.PageUp)
            {
                MoveCompletionSelection(-8);
                e.Handled = true;
                return;
            }

            if ((e.Key == Key.Tab || e.Key == Key.Enter) && !ctrlOrMeta && !alt)
            {
                CommitSelectedCompletion();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                DismissIntelliSense();
                e.Handled = true;
                return;
            }

            // Visual Studio quick category filters: Alt+M (Methods), Alt+T (Types), Alt+P (Properties), Alt+A (All)
            if (alt && e.Key == Key.M) { SetKindFilter(CompletionKind.Method); e.Handled = true; return; }
            if (alt && e.Key == Key.T) { SetKindFilter(CompletionKind.Class); e.Handled = true; return; }
            if (alt && e.Key == Key.P) { SetKindFilter(CompletionKind.Property); e.Handled = true; return; }
            if (alt && e.Key == Key.A) { SetKindFilter(null); e.Handled = true; return; }
        }
        else if (IsSignatureHelpOpen && _activeSignatureHelp is not null)
        {
            if (e.Key == Key.Escape)
            {
                DismissSignatureHelp();
                e.Handled = true;
                return;
            }

            if (_activeSignatureHelp.Signatures.Count > 1 && (alt || !CurrentCallContainsNewline()))
            {
                if (e.Key == Key.Down)
                {
                    CycleSignatureOverload(+1);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Up)
                {
                    CycleSignatureOverload(-1);
                    e.Handled = true;
                    return;
                }
            }
        }
        else if (_activeGhostSuggestion is not null && GhostInlineHint.IsVisible &&
                 e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None)
        {
            CommitCompletion(_activeGhostSuggestion);
            e.Handled = true;
        }
    }

    private void HandleIntelliSenseOnTextEntered(string enteredText)
    {
        if (_isApplyingCompletionEdit || string.IsNullOrEmpty(enteredText) || CurrentDocument is null)
        {
            return;
        }

        _isUpdatingTextFromUserTyping = true;
        try
        {
            var ch = enteredText[^1];
            var caret = GetCaretOffset();
            var docText = InnerEditor.Text ?? string.Empty;

            // 1. Parameter Info triggers: '(', ',', ')'
            if (ch is '(' or ',')
            {
                if (ch == '(')
                {
                    DismissIntelliSense();
                }
                _ = ShowSignatureHelpAtOffsetAsync(caret);
                return;
            }

            if (ch == ')')
            {
                DismissIntelliSense();
                _ = ShowSignatureHelpAtOffsetAsync(caret);
                return;
            }

            // 2. Member / Scope / Preprocessor / Tag triggers
            if (IsTriggerSequenceAtCaret(docText, caret, ch, _currentLanguage))
            {
                _ = ShowCompletionsAtOffsetAsync(caret, explicitTrigger: true);
                return;
            }

            // 3. Space triggers after 'new ', 'using ', '#include ', or CSS 'prop: '
            if (ch == ' ')
            {
                if (IsContextualSpaceTrigger(docText, caret, _currentLanguage))
                {
                    _ = ShowCompletionsAtOffsetAsync(caret, explicitTrigger: true);
                }
                else
                {
                    DismissIntelliSense();
                }
                return;
            }

            // 4. Identifier typing -> Auto-open or instantaneously live-filter active session!
            if (IsIdentifierContinueChar(ch, _currentLanguage))
            {
                if (IsInsideCommentOrNormalString(docText, caret, _currentLanguage))
                {
                    DismissIntelliSense();
                    return;
                }

                if (IsCompletionPopupOpen && caret >= _sessionReplaceStart && GetCurrentCaretLine() == _sessionLineNumber)
                {
                    RefilterActiveCompletionSession(caret);
                }
                else
                {
                    _ = ShowCompletionsAtOffsetAsync(caret, explicitTrigger: false);
                }
                return;
            }

            // 5. Any other punctuation (';', '{', '}', '=', '+', etc.) closes completion
            DismissIntelliSense();
        }
        finally
        {
            _isUpdatingTextFromUserTyping = false;
        }
    }

    private void HandleIntelliSenseOnDocumentChanged()
    {
        if (_isApplyingCompletionEdit || _isSyncingText || _isUpdatingTextFromUserTyping)
        {
            return;
        }

        // Handles Backspace / Delete / Cut while IntelliSense or Signature Help is active
        var caret = GetCaretOffset();
        if (IsCompletionPopupOpen)
        {
            if (caret < _sessionReplaceStart || GetCurrentCaretLine() != _sessionLineNumber)
            {
                DismissIntelliSense();
            }
            else if (caret == _sessionReplaceStart && !_sessionExplicitOrTriggerChar)
            {
                DismissIntelliSense();
            }
            else
            {
                RefilterActiveCompletionSession(caret);
            }
        }
        else
        {
            HideGhostHint();
        }

        if (IsSignatureHelpOpen)
        {
            _ = ShowSignatureHelpAtOffsetAsync(caret);
        }
    }

    private void HandleIntelliSenseOnCaretMoved()
    {
        if (_isApplyingCompletionEdit || _isSyncingText || _isUpdatingTextFromUserTyping)
        {
            return;
        }

        var caret = GetCaretOffset();
        if (IsCompletionPopupOpen)
        {
            if (GetCurrentCaretLine() != _sessionLineNumber || caret < _sessionReplaceStart)
            {
                DismissIntelliSense();
            }
            else if (InnerEditor.Document is not null)
            {
                var len = caret - _sessionReplaceStart;
                var spanText = len > 0 ? InnerEditor.Document.GetText(_sessionReplaceStart, len) : string.Empty;
                if (spanText.Any(c => char.IsWhiteSpace(c) || c is ';' or '(' or ')' or ',' or '{' or '}'))
                {
                    DismissIntelliSense();
                }
                else
                {
                    PositionIntelliSenseOverlays();
                }
            }
        }
        else
        {
            HideGhostHint();
        }

        if (IsSignatureHelpOpen)
        {
            _ = ShowSignatureHelpAtOffsetAsync(caret);
        }
    }

    public async Task ShowCompletionsAtOffsetAsync(int caretOffset, bool explicitTrigger = true)
    {
        if (CurrentDocument is null || InnerEditor.Document is null)
        {
            return;
        }

        _completionCts?.Cancel();
        var cts = new CancellationTokenSource();
        _completionCts = cts;

        var docText = InnerEditor.Text ?? CurrentDocument.Content;
        caretOffset = Math.Clamp(caretOffset, 0, docText.Length);

        IReadOnlyList<CompletionSuggestion> items;
        try
        {
            if (IntelligenceService is not null)
            {
                // Sync latest buffer snapshot before querying
                CurrentDocument.Content = docText;
                items = await IntelligenceService.GetCompletionsAsync(CurrentDocument, caretOffset, cts.Token);
            }
            else
            {
                CompletionRequested?.Invoke(CurrentDocument, caretOffset);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (cts.IsCancellationRequested || items.Count == 0)
        {
            if (items.Count == 0)
            {
                DismissIntelliSense();
            }
            return;
        }

        // Determine replacement anchor offset from first suggestion or token scan
        var first = items[0];
        var replaceStart = first.ReplaceStartOffset ?? ScanTokenStart(docText, caretOffset, _currentLanguage);
        replaceStart = Math.Clamp(replaceStart, 0, InnerEditor.Document.TextLength);

        _sessionAllCandidates = items;
        _sessionReplaceStart = replaceStart;
        _sessionLineNumber = InnerEditor.Document.GetLocation(replaceStart).Line;
        _sessionExplicitOrTriggerChar = explicitTrigger;
        _activeKindFilter = null;
        UpdateFilterButtonVisuals();

        var liveCaret = GetCaretOffset();
        if (liveCaret < _sessionReplaceStart)
        {
            DismissIntelliSense();
            return;
        }

        var currentQuery = InnerEditor.Document.GetText(_sessionReplaceStart, liveCaret - _sessionReplaceStart);
        _filteredItems = CompletionMatcher.FilterAndRank(_sessionAllCandidates, currentQuery, _activeKindFilter, maxItems: 80);

        if (_filteredItems.Count == 0)
        {
            DismissIntelliSense();
            return;
        }

        _selectedIndex = 0;
        RenderCompletionRows();
        CompletionListCard.IsVisible = true;
        UpdateSideDocumentationFlyout();
        UpdateGhostInlineHint(currentQuery);
        PositionIntelliSenseOverlays();

        CompletionStateChanged?.Invoke(ActiveCompletions, true);
    }

    public async Task ShowSignatureHelpAtOffsetAsync(int caretOffset)
    {
        if (CurrentDocument is null || IntelligenceService is null)
        {
            return;
        }

        var docText = InnerEditor.Text ?? CurrentDocument.Content;
        CurrentDocument.Content = docText;

        SignatureHelpResult? sigHelp;
        try
        {
            sigHelp = await IntelligenceService.GetSignatureHelpAsync(CurrentDocument, caretOffset);
        }
        catch
        {
            sigHelp = null;
        }

        if (sigHelp is null || sigHelp.Signatures.Count == 0)
        {
            DismissSignatureHelp();
            return;
        }

        var preserveIdx = _activeSignatureHelp is not null &&
                          _activeSignatureIndex < sigHelp.Signatures.Count
            ? _activeSignatureIndex
            : Math.Clamp(sigHelp.ActiveSignature, 0, sigHelp.Signatures.Count - 1);

        _activeSignatureHelp = sigHelp;
        _activeSignatureIndex = preserveIdx;
        RenderSignatureHelpCard();
        SignatureHelpCard.IsVisible = true;
        PositionIntelliSenseOverlays();
    }

    private void RefilterActiveCompletionSession(int currentCaret)
    {
        if (InnerEditor.Document is null || _sessionAllCandidates.Count == 0)
        {
            DismissIntelliSense();
            return;
        }

        var len = Math.Max(0, currentCaret - _sessionReplaceStart);
        var query = len > 0 ? InnerEditor.Document.GetText(_sessionReplaceStart, len) : string.Empty;

        _filteredItems = CompletionMatcher.FilterAndRank(_sessionAllCandidates, query, _activeKindFilter, maxItems: 80);
        if (_filteredItems.Count == 0)
        {
            CompletionListCard.IsVisible = false;
            CompletionSideDocCard.IsVisible = false;
            HideGhostHint();
            CompletionStateChanged?.Invoke([], false);
            return;
        }

        _selectedIndex = 0;
        RenderCompletionRows();
        CompletionListCard.IsVisible = true;
        UpdateSideDocumentationFlyout();
        UpdateGhostInlineHint(query);
        PositionIntelliSenseOverlays();

        CompletionStateChanged?.Invoke(ActiveCompletions, true);
    }

    private void MoveCompletionSelection(int delta)
    {
        if (_filteredItems.Count == 0)
        {
            return;
        }

        var count = _filteredItems.Count;
        var next = _selectedIndex + delta;
        if (delta == 1 && next >= count) next = 0;
        else if (delta == -1 && next < 0) next = count - 1;
        else next = Math.Clamp(next, 0, count - 1);

        _selectedIndex = next;
        UpdateRowSelectionVisuals();
        ScrollSelectedRowIntoView();
        UpdateSideDocumentationFlyout();

        if (InnerEditor.Document is not null)
        {
            var caret = GetCaretOffset();
            var q = caret >= _sessionReplaceStart
                ? InnerEditor.Document.GetText(_sessionReplaceStart, caret - _sessionReplaceStart)
                : string.Empty;
            UpdateGhostInlineHint(q);
        }

        PositionIntelliSenseOverlays();
    }

    public void CommitSelectedCompletion()
    {
        var item = SelectedCompletion;
        if (item is not null)
        {
            CommitCompletion(item);
        }
    }

    public void CommitCompletion(CompletionSuggestion suggestion)
    {
        if (InnerEditor.Document is null)
        {
            return;
        }

        CompletionMatcher.RecordAccepted(suggestion.Label);

        var caret = GetCaretOffset();
        var docText = InnerEditor.Text ?? string.Empty;
        var replaceStart = IsCompletionPopupOpen
            ? _sessionReplaceStart
            : (suggestion.ReplaceStartOffset ?? ScanTokenStart(docText, caret, _currentLanguage));

        replaceStart = Math.Clamp(replaceStart, 0, InnerEditor.Document.TextLength);
        var replaceLength = Math.Clamp(caret - replaceStart, 0, InnerEditor.Document.TextLength - replaceStart);

        // Compute leading indentation of current line for multi-line snippets
        var line = InnerEditor.Document.GetLineByOffset(replaceStart);
        var lineText = InnerEditor.Document.GetText(line.Offset, line.Length);
        var indentLen = 0;
        while (indentLen < lineText.Length && (lineText[indentLen] == ' ' || lineText[indentLen] == '\t'))
        {
            indentLen++;
        }
        var lineIndent = lineText[..indentLen];

        var rawTemplate = suggestion.InsertText;
        if (rawTemplate.Contains('\n') && !string.IsNullOrEmpty(lineIndent))
        {
            var lines = rawTemplate.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            rawTemplate = lines[0] + "\n" + string.Join("\n", lines.Skip(1).Select(l => lineIndent + l));
        }

        var markerPos = rawTemplate.IndexOf("$0", StringComparison.Ordinal);
        var cleanInsert = markerPos >= 0 ? rawTemplate.Remove(markerPos, 2) : rawTemplate;
        var finalCaretOffset = replaceStart + (markerPos >= 0 ? markerPos : cleanInsert.Length);

        DismissIntelliSense();

        _isApplyingCompletionEdit = true;
        try
        {
            InnerEditor.Document.Replace(replaceStart, replaceLength, cleanInsert);
            InnerEditor.CaretOffset = Math.Clamp(finalCaretOffset, 0, InnerEditor.Document.TextLength);
        }
        finally
        {
            _isApplyingCompletionEdit = false;
        }

        InnerEditor.Focus();

        // Chained trigger: e.g. committing '#include <$0>' opens header list immediately!
        if (markerPos > 0 && markerPos <= cleanInsert.Length && cleanInsert[markerPos - 1] is '<' or '"' or '(')
        {
            var triggerCh = cleanInsert[markerPos - 1];
            if (triggerCh == '(')
            {
                _ = ShowSignatureHelpAtOffsetAsync(InnerEditor.CaretOffset);
            }
            else
            {
                _ = ShowCompletionsAtOffsetAsync(InnerEditor.CaretOffset, explicitTrigger: true);
            }
        }
    }

    public void DismissIntelliSense()
    {
        _completionCts?.Cancel();
        var wasOpen = CompletionListCard.IsVisible;
        CompletionListCard.IsVisible = false;
        CompletionSideDocCard.IsVisible = false;
        HideGhostHint();

        if (wasOpen)
        {
            CompletionStateChanged?.Invoke([], false);
        }
    }

    public void DismissSignatureHelp()
    {
        _activeSignatureHelp = null;
        SignatureHelpCard.IsVisible = false;
    }

    private void HideGhostHint()
    {
        _activeGhostSuggestion = null;
        GhostInlineHint.IsVisible = false;
    }

    // ==================== RENDERING ROWS, SIDE DOCS, GHOST HINT & PARAMETER INFO ====================

    private void RenderCompletionRows()
    {
        CompletionRowsPanel.Children.Clear();
        _renderedRowBorders.Clear();

        for (var i = 0; i < _filteredItems.Count; i++)
        {
            var capturedIndex = i;
            var entry = _filteredItems[i];
            var isSelected = i == _selectedIndex;

            var rowGrid = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("3,22,*,Auto"),
                Height = 25,
                VerticalAlignment = VerticalAlignment.Center
            };

            // Col 0: Crisp 2px Visual Studio left selection bar
            var accentBar = new Border
            {
                Width = 2,
                Height = 14,
                CornerRadius = new CornerRadius(1),
                Background = isSelected ? RowActiveAccentBar : Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Grid.SetColumn(accentBar, 0);
            rowGrid.Children.Add(accentBar);

            // Col 1: Monochrome vector Visual Studio symbol icon
            var iconGeom = VsKindIcons.TryGetValue(entry.Suggestion.Kind, out var g) ? g : VsKindIcons[CompletionKind.Variable];
            var iconBox = new Viewbox
            {
                Width = 13,
                Height = 13,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Avalonia.Controls.Shapes.Path
                {
                    Width = 24,
                    Height = 24,
                    Data = iconGeom,
                    Stroke = isSelected ? IconStrokeActive : IconStrokeNormal,
                    StrokeThickness = 1.55,
                    StrokeLineCap = PenLineCap.Round,
                    StrokeJoin = PenLineJoin.Round,
                    Fill = Brushes.Transparent
                }
            };
            Grid.SetColumn(iconBox, 1);
            rowGrid.Children.Add(iconBox);

            // Col 2: Label with matched fuzzy/CamelCase characters highlighted in Bold #FFFFFF
            var labelBlock = BuildHighlightedLabelTextBlock(entry.Suggestion.Label, entry.MatchedIndices, isSelected);
            Grid.SetColumn(labelBlock, 2);
            rowGrid.Children.Add(labelBlock);

            // Col 3: Compact clean return type / header tag
            var rightTag = entry.Suggestion.CompactRightTag;
            if (!string.IsNullOrEmpty(rightTag))
            {
                var typeBlock = new TextBlock
                {
                    Text = rightTag,
                    FontSize = 10,
                    Foreground = RightTypeForeground,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 6, 0),
                    MaxWidth = 94,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(typeBlock, 3);
                rowGrid.Children.Add(typeBlock);
            }

            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(4, 0, 2, 0),
                Background = isSelected ? RowSelectedBg : Brushes.Transparent,
                BorderBrush = isSelected ? RowSelectedBorder : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = rowGrid
            };

            rowBorder.PointerEntered += (_, _) =>
            {
                if (_selectedIndex != capturedIndex)
                {
                    rowBorder.Background = RowHoverBg;
                }
            };

            rowBorder.PointerExited += (_, _) =>
            {
                if (_selectedIndex != capturedIndex)
                {
                    rowBorder.Background = Brushes.Transparent;
                }
            };

            rowBorder.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                {
                    _selectedIndex = capturedIndex;
                    CommitSelectedCompletion();
                    e.Handled = true;
                }
            };

            _renderedRowBorders.Add(rowBorder);
            CompletionRowsPanel.Children.Add(rowBorder);
        }

        UpdateCompletionCounter();
    }

    private void UpdateRowSelectionVisuals()
    {
        for (var i = 0; i < _renderedRowBorders.Count && i < _filteredItems.Count; i++)
        {
            var isSelected = i == _selectedIndex;
            var border = _renderedRowBorders[i];
            border.Background = isSelected ? RowSelectedBg : Brushes.Transparent;
            border.BorderBrush = isSelected ? RowSelectedBorder : Brushes.Transparent;

            if (border.Child is Grid rowGrid)
            {
                if (rowGrid.Children[0] is Border bar)
                {
                    bar.Background = isSelected ? RowActiveAccentBar : Brushes.Transparent;
                }
                if (rowGrid.Children[1] is Viewbox { Child: Avalonia.Controls.Shapes.Path p })
                {
                    p.Stroke = isSelected ? IconStrokeActive : IconStrokeNormal;
                }
                if (rowGrid.Children[2] is TextBlock oldLabel)
                {
                    var rebuilt = BuildHighlightedLabelTextBlock(_filteredItems[i].Suggestion.Label, _filteredItems[i].MatchedIndices, isSelected);
                    Grid.SetColumn(rebuilt, 2);
                    rowGrid.Children[2] = rebuilt;
                }
            }
        }

        UpdateCompletionCounter();
    }

    private TextBlock BuildHighlightedLabelTextBlock(string label, IReadOnlyList<int> matchedIndices, bool isSelected)
    {
        var tb = new TextBlock
        {
            FontFamily = InnerEditor.FontFamily,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var normalBrush = isSelected ? SelectedNormalForeground : UnselectedNormalForeground;
        if (matchedIndices.Count == 0)
        {
            tb.Text = label;
            tb.Foreground = isSelected ? MatchBoldForeground : normalBrush;
            if (isSelected) tb.FontWeight = FontWeight.Medium;
            return tb;
        }

        var matchSet = new HashSet<int>(matchedIndices);
        var inlines = tb.Inlines ??= [];
        var idx = 0;
        while (idx < label.Length)
        {
            var isHit = matchSet.Contains(idx);
            var start = idx;
            while (idx < label.Length && matchSet.Contains(idx) == isHit)
            {
                idx++;
            }

            var run = new Run(label[start..idx])
            {
                Foreground = isHit ? MatchBoldForeground : normalBrush,
                FontWeight = isHit ? FontWeight.SemiBold : FontWeight.Normal
            };
            inlines.Add(run);
        }

        return tb;
    }

    private void ScrollSelectedRowIntoView()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _renderedRowBorders.Count)
        {
            return;
        }

        const double approxRowStride = 26.0;
        var itemTop = _selectedIndex * approxRowStride;
        var itemBottom = itemTop + approxRowStride;
        var viewTop = CompletionScrollViewer.Offset.Y;
        var viewHeight = CompletionScrollViewer.Viewport.Height > 10 ? CompletionScrollViewer.Viewport.Height : 220;

        if (itemTop < viewTop)
        {
            CompletionScrollViewer.Offset = new Vector(0, itemTop);
        }
        else if (itemBottom > viewTop + viewHeight)
        {
            CompletionScrollViewer.Offset = new Vector(0, Math.Max(0, itemBottom - viewHeight));
        }
    }

    private void UpdateCompletionCounter()
    {
        CompletionCounterText.Text = _filteredItems.Count > 0
            ? $"Tab ↵ · {_selectedIndex + 1}/{_filteredItems.Count}"
            : "0/0";
    }

    private void UpdateSideDocumentationFlyout()
    {
        var item = SelectedCompletion;
        if (item is null || !CompletionListCard.IsVisible)
        {
            CompletionSideDocCard.IsVisible = false;
            return;
        }

        SideDocKindText.Text = item.KindDisplayName.ToUpperInvariant();
        SideDocSignatureText.Text = item.Detail;

        var hasDoc = !string.IsNullOrWhiteSpace(item.Documentation);
        SideDocDivider.IsVisible = hasDoc;
        SideDocDescriptionText.IsVisible = hasDoc;
        SideDocDescriptionText.Text = item.Documentation ?? string.Empty;

        CompletionSideDocCard.IsVisible = !string.IsNullOrWhiteSpace(item.Detail) || hasDoc;
    }

    private void UpdateGhostInlineHint(string currentQuery)
    {
        var top = SelectedCompletion;
        if (top is null || string.IsNullOrEmpty(currentQuery) || InnerEditor.Document is null)
        {
            HideGhostHint();
            return;
        }

        // Only show ghost inline suffix when caret is at end of word/whitespace on current line and top label starts with query
        var caret = GetCaretOffset();
        if (caret < InnerEditor.Document.TextLength)
        {
            var nextCh = InnerEditor.Document.GetCharAt(caret);
            if (nextCh is not ('\r' or '\n' or ')' or ';' or ' ' or '\t'))
            {
                HideGhostHint();
                return;
            }
        }

        var cleanPreview = top.InsertText.Replace("$0", "", StringComparison.Ordinal);
        if (cleanPreview.Contains('\n') || !cleanPreview.StartsWith(currentQuery, StringComparison.Ordinal))
        {
            HideGhostHint();
            return;
        }

        var suffix = cleanPreview[currentQuery.Length..];
        if (string.IsNullOrEmpty(suffix))
        {
            HideGhostHint();
            return;
        }

        _activeGhostSuggestion = top;
        GhostInlineHint.FontSize = EditorFontSize;
        GhostInlineHint.Text = suffix;
        GhostInlineHint.IsVisible = true;
    }

    private void RenderSignatureHelpCard()
    {
        if (_activeSignatureHelp is null || _activeSignatureHelp.Signatures.Count == 0)
        {
            SignatureHelpCard.IsVisible = false;
            return;
        }

        var sigs = _activeSignatureHelp.Signatures;
        var idx = Math.Clamp(_activeSignatureIndex, 0, sigs.Count - 1);
        var sig = sigs[idx];
        var activeParam = _activeSignatureHelp.ActiveParameter;

        SignatureOverloadPager.IsVisible = sigs.Count > 1;
        SignatureCountText.Text = $"{idx + 1}/{sigs.Count}";

        var inlines = SignatureLabelBlock.Inlines ??= [];
        inlines.Clear();

        var openParen = sig.Label.IndexOf('(');
        var closeParen = sig.Label.LastIndexOf(')');

        if (openParen >= 0 && closeParen > openParen && sig.Parameters.Count > 0)
        {
            inlines.Add(new Run(sig.Label[..(openParen + 1)]) { Foreground = UnselectedNormalForeground });

            for (var p = 0; p < sig.Parameters.Count; p++)
            {
                if (p > 0)
                {
                    inlines.Add(new Run(", ") { Foreground = RightTypeForeground });
                }

                var isCurrentParam = p == activeParam || (p == sig.Parameters.Count - 1 && activeParam >= sig.Parameters.Count && sig.Parameters[p].Label.Contains("..."));
                inlines.Add(new Run(sig.Parameters[p].Label)
                {
                    Foreground = isCurrentParam ? MatchBoldForeground : UnselectedNormalForeground,
                    FontWeight = isCurrentParam ? FontWeight.Bold : FontWeight.Normal,
                    TextDecorations = isCurrentParam ? TextDecorations.Underline : null
                });
            }

            inlines.Add(new Run(sig.Label[closeParen..]) { Foreground = UnselectedNormalForeground });
        }
        else
        {
            inlines.Add(new Run(sig.Label) { Foreground = SelectedNormalForeground });
        }

        var doc = sig.Documentation;
        SignatureDocBlock.IsVisible = !string.IsNullOrWhiteSpace(doc);
        SignatureDocBlock.Text = doc ?? string.Empty;
    }

    private void CycleSignatureOverload(int delta)
    {
        if (_activeSignatureHelp is null || _activeSignatureHelp.Signatures.Count <= 1)
        {
            return;
        }

        var count = _activeSignatureHelp.Signatures.Count;
        _activeSignatureIndex = (_activeSignatureIndex + delta + count) % count;
        RenderSignatureHelpCard();
        PositionIntelliSenseOverlays();
    }

    // ==================== EXACT PIXEL CARET ANCHORING & EDGE FLIPPING ====================

    private void PositionIntelliSenseOverlays()
    {
        if (InnerEditor.Document is null)
        {
            return;
        }

        var paneWidth = Bounds.Width > 80 ? Bounds.Width : 780;
        var paneHeight = Bounds.Height > 80 ? Bounds.Height : 480;

        var (anchorTop, anchorBottom, caretTop) = GetVisualAnchorPoints();

        // 1. Position Inline Ghost Hint right at the caret
        if (GhostInlineHint.IsVisible)
        {
            Canvas.SetLeft(GhostInlineHint, caretTop.X + 1);
            Canvas.SetTop(GhostInlineHint, caretTop.Y);
        }

        // 2. Position Completion Dropdown + Side Documentation Flyout
        const double popupWidth = 338;
        const double sideDocWidth = 312;
        var estimatedRowsHeight = Math.Min(234, _filteredItems.Count * 26 + 8);
        var estimatedPopupHeight = estimatedRowsHeight + 31;

        var popupX = Math.Clamp(anchorBottom.X - 28, 8, Math.Max(8, paneWidth - popupWidth - 8));
        double popupY;
        var placedAbove = false;

        if (anchorBottom.Y + 4 + estimatedPopupHeight <= paneHeight - 6 || anchorTop.Y < estimatedPopupHeight + 8)
        {
            popupY = Math.Clamp(anchorBottom.Y + 4, 4, Math.Max(4, paneHeight - 80));
        }
        else
        {
            popupY = Math.Max(4, anchorTop.Y - estimatedPopupHeight - 4);
            placedAbove = true;
        }

        if (CompletionListCard.IsVisible)
        {
            Canvas.SetLeft(CompletionListCard, popupX);
            Canvas.SetTop(CompletionListCard, popupY);

            if (CompletionSideDocCard.IsVisible)
            {
                var rightX = popupX + popupWidth + 6;
                if (rightX + sideDocWidth <= paneWidth - 6)
                {
                    Canvas.SetLeft(CompletionSideDocCard, rightX);
                    Canvas.SetTop(CompletionSideDocCard, popupY);
                }
                else if (popupX - sideDocWidth - 6 >= 6)
                {
                    Canvas.SetLeft(CompletionSideDocCard, popupX - sideDocWidth - 6);
                    Canvas.SetTop(CompletionSideDocCard, popupY);
                }
                else
                {
                    // Narrow split editor fallback: stack doc card cleanly without covering the caret line
                    CompletionSideDocCard.IsVisible = false;
                }
            }
        }

        // 3. Position Signature Help (Parameter Info) cleanly ABOVE the current line (or below if line 1)
        if (SignatureHelpCard.IsVisible)
        {
            SignatureHelpCard.Measure(new Size(Math.Min(470, Math.Max(220, paneWidth - 24)), double.PositiveInfinity));
            var measuredH = SignatureHelpCard.DesiredSize.Height;
            var sigHeight = measuredH > 12 ? measuredH : (SignatureDocBlock.IsVisible ? 68.0 : 42.0);
            var sigWidth = SignatureHelpCard.DesiredSize.Width > 40 ? SignatureHelpCard.DesiredSize.Width : 340.0;
            var sigX = Math.Clamp(anchorTop.X - 12, 8, Math.Max(8, paneWidth - sigWidth - 12));
            double sigY;

            if (!placedAbove && anchorTop.Y - sigHeight - 8 >= 4)
            {
                sigY = anchorTop.Y - sigHeight - 8;
            }
            else if (!CompletionListCard.IsVisible)
            {
                sigY = Math.Clamp(anchorBottom.Y + 6, 4, Math.Max(4, paneHeight - sigHeight - 6));
            }
            else
            {
                sigY = Math.Max(4, popupY - sigHeight - 8);
            }

            Canvas.SetLeft(SignatureHelpCard, sigX);
            Canvas.SetTop(SignatureHelpCard, sigY);
        }
    }

    private (Point AnchorTop, Point AnchorBottom, Point CaretTop) GetVisualAnchorPoints()
    {
        var fallback = (new Point(68, 12), new Point(68, 34), new Point(76, 12));
        if (InnerEditor.Document is null)
        {
            return fallback;
        }

        try
        {
            var textView = InnerEditor.TextArea.TextView;
            textView.EnsureVisualLines();

            var anchorOffset = IsCompletionPopupOpen
                ? Math.Clamp(_sessionReplaceStart, 0, InnerEditor.Document.TextLength)
                : GetCaretOffset();
            var anchorLoc = InnerEditor.Document.GetLocation(anchorOffset);
            var anchorPos = new TextViewPosition(anchorLoc);

            var topInView = textView.GetVisualPosition(anchorPos, VisualYPosition.LineTop) - textView.ScrollOffset;
            var bottomInView = textView.GetVisualPosition(anchorPos, VisualYPosition.LineBottom) - textView.ScrollOffset;

            var caretLoc = InnerEditor.Document.GetLocation(GetCaretOffset());
            var caretInView = textView.GetVisualPosition(new TextViewPosition(caretLoc), VisualYPosition.TextTop) - textView.ScrollOffset;

            var origin = textView.TranslatePoint(new Point(0, 0), IntelliSenseCanvas) ?? new Point(54, 12);
            return (origin + topInView, origin + bottomInView, origin + caretInView);
        }
        catch
        {
            return fallback;
        }
    }

    // ==================== CATEGORY FILTER HANDLERS ====================

    private void SetKindFilter(CompletionKind? filter)
    {
        _activeKindFilter = _activeKindFilter == filter ? null : filter;
        UpdateFilterButtonVisuals();

        var caret = GetCaretOffset();
        var query = InnerEditor.Document is not null && caret >= _sessionReplaceStart
            ? InnerEditor.Document.GetText(_sessionReplaceStart, caret - _sessionReplaceStart)
            : string.Empty;

        var nextFiltered = CompletionMatcher.FilterAndRank(_sessionAllCandidates, query, _activeKindFilter, maxItems: 80);
        if (nextFiltered.Count > 0)
        {
            _filteredItems = nextFiltered;
            _selectedIndex = 0;
            RenderCompletionRows();
            UpdateSideDocumentationFlyout();
            PositionIntelliSenseOverlays();
        }

        InnerEditor.Focus();
    }

    private void UpdateFilterButtonVisuals()
    {
        SetSingleFilterBtnState(FilterAllBtn, _activeKindFilter is null);
        SetSingleFilterBtnState(FilterFnBtn, _activeKindFilter == CompletionKind.Method);
        SetSingleFilterBtnState(FilterTyBtn, _activeKindFilter == CompletionKind.Class);
        SetSingleFilterBtnState(FilterPrBtn, _activeKindFilter == CompletionKind.Property);
        SetSingleFilterBtnState(FilterVrBtn, _activeKindFilter == CompletionKind.Variable);
        SetSingleFilterBtnState(FilterSnBtn, _activeKindFilter == CompletionKind.Snippet);
    }

    private static void SetSingleFilterBtnState(Button btn, bool active)
    {
        btn.Background = active ? FilterActiveBg : Brushes.Transparent;
        if (btn.Content is TextBlock tb)
        {
            tb.Foreground = active ? FilterActiveFg : FilterInactiveFg;
            tb.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private void OnFilterAllClick(object? sender, RoutedEventArgs e) => SetKindFilter(null);
    private void OnFilterMethodsClick(object? sender, RoutedEventArgs e) => SetKindFilter(CompletionKind.Method);
    private void OnFilterTypesClick(object? sender, RoutedEventArgs e) => SetKindFilter(CompletionKind.Class);
    private void OnFilterPropsClick(object? sender, RoutedEventArgs e) => SetKindFilter(CompletionKind.Property);
    private void OnFilterVarsClick(object? sender, RoutedEventArgs e) => SetKindFilter(CompletionKind.Variable);
    private void OnFilterSnippetsClick(object? sender, RoutedEventArgs e) => SetKindFilter(CompletionKind.Snippet);
    private void OnPrevSignatureClick(object? sender, RoutedEventArgs e) { CycleSignatureOverload(-1); InnerEditor.Focus(); }
    private void OnNextSignatureClick(object? sender, RoutedEventArgs e) { CycleSignatureOverload(+1); InnerEditor.Focus(); }

    // ==================== LEXICAL TRIGGER & CONTEXT HELPERS ====================

    private int GetCurrentCaretLine() =>
        InnerEditor.Document is null ? 1 : InnerEditor.Document.GetLocation(GetCaretOffset()).Line;

    private bool CurrentCallContainsNewline()
    {
        var text = InnerEditor.Text ?? string.Empty;
        var caret = GetCaretOffset();
        if (!Zoon.Lsp.CSharp.RoslynLanguageService.TryFindEnclosingCallSite(text, caret, out var openParen, out _))
        {
            return false;
        }
        return text[openParen..caret].Contains('\n');
    }

    private static bool IsTriggerSequenceAtCaret(string text, int caret, char typedChar, LanguageId lang)
    {
        if (typedChar == '.' && lang is LanguageId.CSharp or LanguageId.C or LanguageId.Cpp
            or LanguageId.TypeScript or LanguageId.TypeScriptReact or LanguageId.JavaScript or LanguageId.JavaScriptReact)
        {
            // Avoid triggering after number literals like '3.'
            return caret < 2 || !char.IsDigit(text[caret - 2]);
        }

        if (typedChar == ':')
        {
            if (lang == LanguageId.Cpp)
            {
                // Trigger ONLY on double colon '::' (e.g. std::), NEVER on single ':'
                return caret >= 2 && text[caret - 2] == ':';
            }
            if (lang is LanguageId.Css or LanguageId.Scss)
            {
                return true;
            }
        }

        if (typedChar == '>' && lang is LanguageId.C or LanguageId.Cpp)
        {
            // Trigger on pointer member access '->'
            return caret >= 2 && text[caret - 2] == '-';
        }

        if (typedChar == '<')
        {
            if (lang is LanguageId.Html or LanguageId.TypeScriptReact or LanguageId.JavaScriptReact or LanguageId.Axaml)
            {
                return true;
            }
            if (lang is LanguageId.C or LanguageId.Cpp)
            {
                var ls = text.LastIndexOf('\n', Math.Max(0, caret - 1)) + 1;
                return text[ls..caret].TrimStart().StartsWith("#include", StringComparison.Ordinal);
            }
        }

        if (typedChar == '"' && lang is LanguageId.C or LanguageId.Cpp)
        {
            var ls = text.LastIndexOf('\n', Math.Max(0, caret - 1)) + 1;
            var linePrefix = text[ls..caret].TrimStart();
            return linePrefix.StartsWith("#include", StringComparison.Ordinal) && linePrefix.Count(c => c == '"') == 1;
        }

        if (typedChar == '#' && lang is LanguageId.C or LanguageId.Cpp)
        {
            var ls = text.LastIndexOf('\n', Math.Max(0, caret - 1)) + 1;
            return string.IsNullOrWhiteSpace(text[ls..(caret - 1)]);
        }

        return false;
    }

    private static bool IsContextualSpaceTrigger(string text, int caret, LanguageId lang)
    {
        var ls = text.LastIndexOf('\n', Math.Max(0, caret - 1)) + 1;
        var line = text[ls..caret];
        var trimmed = line.TrimStart();

        if (lang == LanguageId.CSharp && (line.EndsWith("new ", StringComparison.Ordinal) || trimmed == "using "))
        {
            return true;
        }

        if (lang is LanguageId.Css or LanguageId.Scss && line.TrimEnd().EndsWith(':'))
        {
            return true;
        }

        return false;
    }

    private static bool IsIdentifierContinueChar(char c, LanguageId lang)
    {
        if (char.IsLetterOrDigit(c) || c == '_') return true;
        if (c == '$' && lang is LanguageId.TypeScript or LanguageId.TypeScriptReact or LanguageId.JavaScript or LanguageId.JavaScriptReact) return true;
        if (c == '-' && lang is LanguageId.Css or LanguageId.Scss or LanguageId.Html) return true;
        return false;
    }

    private static int ScanTokenStart(string text, int caret, LanguageId lang)
    {
        var start = Math.Clamp(caret, 0, text.Length);
        while (start > 0 && IsIdentifierContinueChar(text[start - 1], lang))
        {
            start--;
        }
        return start;
    }

    private static bool IsInsideCommentOrNormalString(string text, int caret, LanguageId lang)
    {
        var ls = text.LastIndexOf('\n', Math.Max(0, caret - 1)) + 1;
        var lineSlice = text[ls..caret];

        // Allow #include "..." header completion
        if (lang is LanguageId.C or LanguageId.Cpp && lineSlice.TrimStart().StartsWith("#include", StringComparison.Ordinal))
        {
            return false;
        }

        var inDouble = false;
        var inSingle = false;
        for (var i = 0; i < lineSlice.Length; i++)
        {
            var c = lineSlice[i];
            if (!inDouble && !inSingle && c == '/' && i + 1 < lineSlice.Length && lineSlice[i + 1] == '/')
            {
                return true; // Single-line '//' comment
            }

            if (c == '"' && !inSingle && (i == 0 || lineSlice[i - 1] != '\\'))
            {
                inDouble = !inDouble;
            }
            else if (c == '\'' && !inDouble && (i == 0 || lineSlice[i - 1] != '\\'))
            {
                inSingle = !inSingle;
            }
        }

        return inDouble || inSingle;
    }
}

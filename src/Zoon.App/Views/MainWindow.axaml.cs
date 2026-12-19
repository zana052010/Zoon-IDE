using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Zoon.App.Editor;
using Zoon.App.ViewModels;
using Zoon.Core.Documents;
using Zoon.Editor.Controls;
using Zoon.Editor.Margins;
using Zoon.Editor.Search;
using Zoon.Lsp.Protocol;
using Zoon.Sdk.Models;

namespace Zoon.App.Views;

public partial class MainWindow : Window
{
    private MainWindowViewModel? _boundVm;
    private ZoonCodeEditorPane? _lastFocusedEditorPane;

    public MainWindow()
    {
        InitializeComponent();
        TextOptions.SetTextOptions(this, new TextOptions
        {
            TextRenderingMode = TextRenderingMode.Antialias
        });

        InitializeEditorPanes();
        InitializeTerminalCanvas();
        InitializeWindowPlacementSystem();
        KeyDown += OnWindowKeyDown;
    }

    private void InitializeTerminalCanvas()
    {
        TerminalCanvas.LinkActivated += link => _ = _boundVm?.HandleTerminalLinkAsync(link);
        TerminalCanvas.FindRequested += () => _boundVm?.ToggleTerminalFindCommand.Execute(null);
        TerminalCanvas.SearchStatusChanged += status =>
        {
            if (_boundVm is not null) _boundVm.TerminalFindStatus = status;
        };
        TerminalCanvas.ClearRequested += () =>
        {
            if (_boundVm?.ActiveTerminalSession is { IsRunning: true } session)
            {
                session.Write("\x0c");
            }
        };
    }

    private void InitializeEditorPanes()
    {
        try
        {
            var theme = ZoonTextMateThemeLoader.LoadMonochromeIceTheme();
            PrimaryEditorPane.ApplyTheme(theme);
            SecondaryEditorPane.ApplyTheme(theme);
        }
        catch
        {
            // Keep default dark chrome if theme load fails
        }

        PrimaryEditorPane.DocumentTextChanged += (doc, text) =>
        {
            _boundVm?.OnDocumentTextEdited(doc, text);
            if (SecondaryEditorPane.CurrentDocument == doc)
            {
                SecondaryEditorPane.SyncExternalText(text);
            }
        };

        SecondaryEditorPane.DocumentTextChanged += (doc, text) =>
        {
            _boundVm?.OnDocumentTextEdited(doc, text);
            if (PrimaryEditorPane.CurrentDocument == doc)
            {
                PrimaryEditorPane.SyncExternalText(text);
            }
        };

        PrimaryEditorPane.SaveRequested += () => _boundVm?.SaveActiveDocumentCommand.Execute(null);
        SecondaryEditorPane.SaveRequested += () => _boundVm?.SaveActiveDocumentCommand.Execute(null);

        PrimaryEditorPane.PaneFocused += pane => _lastFocusedEditorPane = pane;
        SecondaryEditorPane.PaneFocused += pane => _lastFocusedEditorPane = pane;
        _lastFocusedEditorPane = PrimaryEditorPane;

        PrimaryEditorPane.BreakpointToggled += line => _boundVm?.ToggleBreakpointAtLine(line);
        PrimaryEditorPane.CompletionRequested += (doc, offset) => { if (_boundVm is not null) _ = _boundVm.TriggerCompletionAsync(offset); };
        PrimaryEditorPane.CompletionStateChanged += (items, isOpen) => _boundVm?.SyncCompletionStateFromEditor(items, isOpen);
        PrimaryEditorPane.HoverRequested += (doc, offset) => { if (_boundVm is not null) _ = _boundVm.TriggerHoverAsync(offset); };
        PrimaryEditorPane.GoToDefinitionRequested += (doc, offset) => { if (_boundVm is not null) _ = _boundVm.TriggerGoToDefinitionAsync(offset); };
        PrimaryEditorPane.QuickFixRequested += (doc, offset) => { if (_boundVm is not null) _ = _boundVm.TriggerQuickFixAsync(offset); };
        PrimaryEditorPane.EmmetExpandRequested += (doc, abbr) => _boundVm?.TryExpandEmmetOrSnippet(doc, abbr);

        SecondaryEditorPane.CompletionStateChanged += (items, isOpen) => _boundVm?.SyncCompletionStateFromEditor(items, isOpen);
        SecondaryEditorPane.HoverRequested += (doc, offset) => { if (_boundVm is not null) _ = _boundVm.TriggerHoverAsync(offset); };
        SecondaryEditorPane.GoToDefinitionRequested += (doc, offset) => { if (_boundVm is not null) _ = _boundVm.TriggerGoToDefinitionAsync(offset); };
        SecondaryEditorPane.QuickFixRequested += (doc, offset) => { if (_boundVm is not null) _ = _boundVm.TriggerQuickFixAsync(offset); };
        SecondaryEditorPane.EmmetExpandRequested += (doc, abbr) => _boundVm?.TryExpandEmmetOrSnippet(doc, abbr);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_boundVm is not null)
        {
            _boundVm.ActiveDocumentSwitched -= OnActiveDocumentSwitched;
            _boundVm.SecondaryDocumentSwitched -= OnSecondaryDocumentSwitched;
            _boundVm.DocumentContentReplacedExternally -= OnDocumentReplacedExternally;
            _boundVm.FindMatchesUpdated -= OnFindMatchesUpdated;
            _boundVm.DiffViewUpdated -= OnDiffViewUpdated;
            _boundVm.ScrollToLineRequested -= OnScrollToLineRequested;
            _boundVm.RequestFocusFindInput -= OnRequestFocusFindInput;
            _boundVm.RequestFocusExplorerPrompt -= OnRequestFocusExplorerPrompt;
            _boundVm.RequestFocusFolderBrowserInput -= OnRequestFocusFolderBrowserInput;
            _boundVm.RequestFocusTerminal -= OnRequestFocusTerminal;
            _boundVm.RequestFocusTerminalFindInput -= OnRequestFocusTerminalFindInput;
            _boundVm.RequestTerminalFindNext -= OnRequestTerminalFindNext;
            _boundVm.RequestTerminalFindPrevious -= OnRequestTerminalFindPrevious;
            _boundVm.RequestFoldAll -= OnRequestFoldAll;
            _boundVm.RequestUnfoldAll -= OnRequestUnfoldAll;
            _boundVm.RequestOpenFolderDialog -= ShowOpenFolderDialogAsync;
            _boundVm.RequestSaveFileDialog -= ShowSaveFileDialogAsync;
            _boundVm.RequestOpenPluginFileDialog -= ShowOpenPluginFileDialogAsync;
            _boundVm.WindowLayoutChanged -= SyncWorkspaceWindowLayout;
            _boundVm.ActiveDiagnosticsChanged -= OnActiveDiagnosticsChanged;
            _boundVm.ActiveBreakpointsChanged -= OnActiveBreakpointsChanged;
            _boundVm.ActiveGutterDiffChanged -= OnActiveGutterDiffChanged;
            _boundVm.ActiveDebugLineChanged -= OnActiveDebugLineChanged;
            _boundVm.RequestInsertCompletion -= OnRequestInsertCompletion;
            _boundVm.RequestShowEditorCompletion -= OnRequestShowEditorCompletionAsync;
            _boundVm.RequestCommitCompletion -= OnRequestCommitCompletion;
            _boundVm.RequestDismissCompletion -= OnRequestDismissCompletion;
            _boundVm.RequestApplyTextEdit -= OnRequestApplyTextEdit;
            _boundVm.RequestCurrentLineText -= OnRequestCurrentLineText;
            _boundVm.RequestReplaceCurrentLineColor -= OnRequestReplaceCurrentLineColor;
            _boundVm.ChatMessages.CollectionChanged -= OnChatMessagesCollectionChanged;
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _boundVm = DataContext as MainWindowViewModel;
        if (_boundVm is not null)
        {
            _boundVm.ActiveDocumentSwitched += OnActiveDocumentSwitched;
            _boundVm.SecondaryDocumentSwitched += OnSecondaryDocumentSwitched;
            _boundVm.DocumentContentReplacedExternally += OnDocumentReplacedExternally;
            _boundVm.FindMatchesUpdated += OnFindMatchesUpdated;
            _boundVm.DiffViewUpdated += OnDiffViewUpdated;
            _boundVm.ScrollToLineRequested += OnScrollToLineRequested;
            _boundVm.RequestFocusFindInput += OnRequestFocusFindInput;
            _boundVm.RequestFocusExplorerPrompt += OnRequestFocusExplorerPrompt;
            _boundVm.RequestFocusFolderBrowserInput += OnRequestFocusFolderBrowserInput;
            _boundVm.RequestFocusTerminal += OnRequestFocusTerminal;
            _boundVm.RequestFocusTerminalFindInput += OnRequestFocusTerminalFindInput;
            _boundVm.RequestTerminalFindNext += OnRequestTerminalFindNext;
            _boundVm.RequestTerminalFindPrevious += OnRequestTerminalFindPrevious;
            _boundVm.RequestFoldAll += OnRequestFoldAll;
            _boundVm.RequestUnfoldAll += OnRequestUnfoldAll;
            _boundVm.RequestOpenFolderDialog += ShowOpenFolderDialogAsync;
            _boundVm.RequestSaveFileDialog += ShowSaveFileDialogAsync;
            _boundVm.RequestOpenPluginFileDialog += ShowOpenPluginFileDialogAsync;
            _boundVm.WindowLayoutChanged += SyncWorkspaceWindowLayout;
            _boundVm.ActiveDiagnosticsChanged += OnActiveDiagnosticsChanged;
            _boundVm.ActiveBreakpointsChanged += OnActiveBreakpointsChanged;
            _boundVm.ActiveGutterDiffChanged += OnActiveGutterDiffChanged;
            _boundVm.ActiveDebugLineChanged += OnActiveDebugLineChanged;
            _boundVm.RequestInsertCompletion += OnRequestInsertCompletion;
            _boundVm.RequestShowEditorCompletion += OnRequestShowEditorCompletionAsync;
            _boundVm.RequestCommitCompletion += OnRequestCommitCompletion;
            _boundVm.RequestDismissCompletion += OnRequestDismissCompletion;
            _boundVm.RequestApplyTextEdit += OnRequestApplyTextEdit;
            _boundVm.RequestCurrentLineText += OnRequestCurrentLineText;
            _boundVm.RequestReplaceCurrentLineColor += OnRequestReplaceCurrentLineColor;
            _boundVm.ChatMessages.CollectionChanged += OnChatMessagesCollectionChanged;
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;

            PrimaryEditorPane.IntelligenceService = _boundVm.LanguageIntelligence;
            SecondaryEditorPane.IntelligenceService = _boundVm.LanguageIntelligence;

            SyncWorkspaceWindowLayout();
            SyncEditorSplitLayout();
            OnActiveDocumentSwitched(_boundVm.ActiveTab?.Document);
            OnSecondaryDocumentSwitched(_boundVm.SecondaryTab?.Document);
        }
    }

    private void OnChatMessagesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => AiChatScroll.ScrollToEnd(),
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.SplitMode))
        {
            SyncEditorSplitLayout();
        }
    }

    private void SyncEditorSplitLayout()
    {
        if (_boundVm is null)
        {
            return;
        }

        var mode = _boundVm.SplitMode;
        if (mode == EditorSplitMode.None)
        {
            EditorSplitGrid.ColumnDefinitions[1].Width = new GridLength(0);
            EditorSplitGrid.ColumnDefinitions[2].Width = new GridLength(0);
            EditorSplitGrid.RowDefinitions[1].Height = new GridLength(0);
            EditorSplitGrid.RowDefinitions[2].Height = new GridLength(0);

            EditorSplitDividerV.IsVisible = false;
            EditorSplitDividerH.IsVisible = false;
            SecondaryPaneHost.IsVisible = false;
            PrimaryEditorPane.ShowMinimap = true;
            return;
        }

        if (mode == EditorSplitMode.Vertical)
        {
            EditorSplitGrid.RowDefinitions[1].Height = new GridLength(0);
            EditorSplitGrid.RowDefinitions[2].Height = new GridLength(0);
            EditorSplitGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            EditorSplitGrid.ColumnDefinitions[1].Width = new GridLength(9, GridUnitType.Pixel);
            EditorSplitGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);

            Grid.SetRow(SecondaryPaneHost, 0);
            Grid.SetColumn(SecondaryPaneHost, 2);
            SecondaryPaneHost.BorderThickness = new Thickness(1, 0, 0, 0);

            EditorSplitDividerV.IsVisible = true;
            EditorSplitDividerH.IsVisible = false;
            SecondaryPaneHost.IsVisible = true;
            PrimaryEditorPane.ShowMinimap = false;
        }
        else
        {
            EditorSplitGrid.ColumnDefinitions[1].Width = new GridLength(0);
            EditorSplitGrid.ColumnDefinitions[2].Width = new GridLength(0);
            EditorSplitGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            EditorSplitGrid.RowDefinitions[1].Height = new GridLength(9, GridUnitType.Pixel);
            EditorSplitGrid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);

            Grid.SetRow(SecondaryPaneHost, 2);
            Grid.SetColumn(SecondaryPaneHost, 0);
            SecondaryPaneHost.BorderThickness = new Thickness(0, 1, 0, 0);

            EditorSplitDividerV.IsVisible = false;
            EditorSplitDividerH.IsVisible = true;
            SecondaryPaneHost.IsVisible = true;
            PrimaryEditorPane.ShowMinimap = false;
        }

        OnSecondaryDocumentSwitched(_boundVm.SecondaryTab?.Document);
    }

    private void OnActiveDocumentSwitched(OpenDocument? doc) => PrimaryEditorPane.LoadDocument(doc);

    private void OnSecondaryDocumentSwitched(OpenDocument? doc) => SecondaryEditorPane.LoadDocument(doc);

    private void OnDocumentReplacedExternally(OpenDocument doc)
    {
        if (PrimaryEditorPane.CurrentDocument == doc)
        {
            PrimaryEditorPane.SyncExternalText(doc.Content);
        }
        if (SecondaryEditorPane.CurrentDocument == doc)
        {
            SecondaryEditorPane.SyncExternalText(doc.Content);
        }
    }

    private void OnFindMatchesUpdated(IReadOnlyList<SearchMatch> matches, int activeIndex, bool scrollToActive)
    {
        if (matches.Count == 0)
        {
            PrimaryEditorPane.ClearSearchHighlights();
        }
        else
        {
            PrimaryEditorPane.HighlightSearchMatches(matches, activeIndex, scrollToActive);
        }
    }

    private void OnDiffViewUpdated(string title, string? original, string? modified)
    {
        DiffViewer.ShowDiff(title, original, modified);
    }

    private void OnScrollToLineRequested(int lineNumber) => PrimaryEditorPane.ScrollToLine(lineNumber);

    private void OnRequestFocusFindInput() => FindQueryInput.Focus();

    private void OnRequestFocusExplorerPrompt() => ExplorerPromptInput.Focus();

    private void OnRequestFocusTerminal() => TerminalCanvas.Focus();

    private void OnRequestFocusTerminalFindInput() => TerminalFindInput.Focus();

    private void OnRequestTerminalFindNext() => TerminalCanvas.FindNext();

    private void OnRequestTerminalFindPrevious() => TerminalCanvas.FindPrevious();

    private void OnRequestFoldAll() => PrimaryEditorPane.FoldAll();

    private void OnRequestUnfoldAll() => PrimaryEditorPane.UnfoldAll();

    private void OnActiveDiagnosticsChanged(IReadOnlyList<DiagnosticItem> diagnostics) =>
        PrimaryEditorPane.UpdateDiagnostics(diagnostics);

    private void OnActiveBreakpointsChanged(IReadOnlyList<int> lines) =>
        PrimaryEditorPane.UpdateBreakpoints(lines);

    private void OnActiveGutterDiffChanged(IReadOnlyDictionary<int, EditorGutterDiffKind> diff) =>
        PrimaryEditorPane.UpdateGutterDiff(diff);

    private void OnActiveDebugLineChanged(int? line) =>
        PrimaryEditorPane.UpdateActiveDebugLine(line);

    private ZoonCodeEditorPane ActiveEditorPane =>
        _lastFocusedEditorPane is { IsVisible: true } focused ? focused : PrimaryEditorPane;

    private void OnRequestInsertCompletion(string text) =>
        ActiveEditorPane.InsertCompletionText(text);

    private async Task OnRequestShowEditorCompletionAsync(int requestedOffset)
    {
        var pane = ActiveEditorPane;
        if (requestedOffset > 0 && pane.Editor.Document is not null)
        {
            pane.Editor.CaretOffset = Math.Clamp(requestedOffset, 0, pane.Editor.Document.TextLength);
        }

        var targetOffset = requestedOffset > 0 ? requestedOffset : pane.GetCaretOffset();
        await pane.ShowCompletionsAtOffsetAsync(targetOffset, explicitTrigger: true);
    }

    private void OnRequestCommitCompletion(CompletionSuggestion suggestion) =>
        ActiveEditorPane.CommitCompletion(suggestion);

    private void OnRequestDismissCompletion()
    {
        PrimaryEditorPane.DismissIntelliSense();
        PrimaryEditorPane.DismissSignatureHelp();
        SecondaryEditorPane.DismissIntelliSense();
        SecondaryEditorPane.DismissSignatureHelp();
    }

    private void OnRequestApplyTextEdit(int startOffset, int length, string replacement) =>
        PrimaryEditorPane.ApplyTextEdit(startOffset, length, replacement);

    private string OnRequestCurrentLineText() =>
        PrimaryEditorPane.GetCurrentLineText();

    private void OnRequestReplaceCurrentLineColor(string oldToken, string newToken) =>
        PrimaryEditorPane.ReplaceCurrentLineSegment(oldToken, newToken);

    private void OnRequestFocusFolderBrowserInput()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            FolderBrowserPathInput.Focus();
            FolderBrowserPathInput.SelectAll();
        });
    }

    private async Task<string?> ShowOpenFolderDialogAsync()
    {
        try
        {
            if (StorageProvider is null || !StorageProvider.CanPickFolder)
            {
                return null;
            }

            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Открыть папку проекта в Zoon IDE",
                AllowMultiple = false
            });

            return folders.FirstOrDefault()?.TryGetLocalPath();
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ShowSaveFileDialogAsync(string suggestedFileName)
    {
        try
        {
            if (StorageProvider is null || !StorageProvider.CanSave)
            {
                return null;
            }

            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить файл как...",
                SuggestedFileName = suggestedFileName
            });

            return file?.TryGetLocalPath();
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ShowOpenPluginFileDialogAsync()
    {
        try
        {
            if (StorageProvider is null || !StorageProvider.CanOpen)
            {
                return null;
            }

            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Загрузить плагин Zoon (.dll или .snippets.json)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Плагины и сниппеты Zoon") { Patterns = ["*.dll", "*.json"] }
                ]
            });

            return files.FirstOrDefault()?.TryGetLocalPath();
        }
        catch
        {
            return null;
        }
    }

    private void OnTopBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is not Button)
        {
            if (e.ClickCount == 2)
            {
                ToggleWindowMaximize();
            }
            else
            {
                BeginMoveDrag(e);
            }
        }
    }

    private void OnCloseWindowClick(object? sender, RoutedEventArgs e) => Close();

    private void OnMinimizeWindowClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeWindowClick(object? sender, RoutedEventArgs e) => ToggleWindowMaximize();

    private void ToggleWindowMaximize()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is null)
        {
            return;
        }

        var ctrlOrMeta = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (ctrlOrMeta && e.Key == Key.K)
        {
            _boundVm.OpenCommandPaletteCommand.Execute(null);
            CommandPaletteInput.Focus();
            e.Handled = true;
        }
        else if (ctrlOrMeta && shift && e.Key == Key.P)
        {
            _boundVm.OpenCommandPaletteCommand.Execute(null);
            CommandPaletteInput.Focus();
            e.Handled = true;
        }
        else if (ctrlOrMeta && e.Key == Key.F && !shift)
        {
            _boundVm.OpenFindBarCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && e.Key == Key.H)
        {
            _boundVm.OpenReplaceBarCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && shift && e.Key == Key.S)
        {
            _boundVm.SaveAllDocumentsCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && e.Key == Key.S)
        {
            _boundVm.SaveActiveDocumentCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && e.Key == Key.OemPipe)
        {
            _boundVm.CycleSplitModeCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && e.Key == Key.D)
        {
            _boundVm.ToggleDiffModeCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            _boundVm.RunActiveFileCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && shift && e.Key == Key.B)
        {
            _boundVm.BuildActiveFileCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && shift && e.Key == Key.M)
        {
            _boundVm.IsTerminalVisible = true;
            _boundVm.SelectBottomTabCommand.Execute("Problems");
            e.Handled = true;
        }
        else if (ctrlOrMeta && shift && e.Key == Key.OemTilde)
        {
            _boundVm.NewTerminalTabCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && e.Key == Key.OemTilde)
        {
            _boundVm.ToggleTerminalCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F9)
        {
            var line = PrimaryEditorPane.Editor.TextArea.Caret.Line;
            _boundVm.ToggleBreakpointAtLine(Math.Max(1, line));
            e.Handled = true;
        }
        else if (e.Key == Key.F10 && _boundVm.IsDebugActive)
        {
            _boundVm.DebugStepOverCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F11 && _boundVm.IsDebugActive)
        {
            if (shift) _boundVm.DebugStepOutCommand.Execute(null);
            else _boundVm.DebugStepIntoCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && shift && e.Key == Key.N)
        {
            _boundVm.OpenNewProjectWizardCommand.Execute(null);
            e.Handled = true;
        }
        else if (ctrlOrMeta && e.Key == Key.N)
        {
            _boundVm.BeginNewFileCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_boundVm.IsFolderBrowserOpen)
            {
                _boundVm.CloseFolderBrowserCommand.Execute(null);
                e.Handled = true;
            }
            else if (_boundVm.IsNewProjectWizardOpen)
            {
                _boundVm.CloseNewProjectWizardCommand.Execute(null);
                e.Handled = true;
            }
            else if (_boundVm.IsCompletionOpen || _boundVm.IsHoverOpen || _boundVm.IsQuickFixOpen || _boundVm.IsColorPickerOpen
                     || ActiveEditorPane.IsCompletionPopupOpen || ActiveEditorPane.IsSignatureHelpOpen)
            {
                _boundVm.CloseLanguageOverlaysCommand.Execute(null);
                e.Handled = true;
            }
            else if (_boundVm.IsCommandPaletteOpen)
            {
                _boundVm.CloseCommandPaletteCommand.Execute(null);
                e.Handled = true;
            }
            else if (_boundVm.IsExplorerPromptOpen)
            {
                _boundVm.CancelExplorerPromptCommand.Execute(null);
                e.Handled = true;
            }
            else if (_boundVm.IsFindBarOpen)
            {
                _boundVm.CloseFindBarCommand.Execute(null);
                e.Handled = true;
            }
            else if (_boundVm.IsTerminalFindOpen)
            {
                _boundVm.CloseTerminalFindCommand.Execute(null);
                e.Handled = true;
            }
            else if (_boundVm.IsDiffModeOpen)
            {
                _boundVm.ToggleDiffModeCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void OnFindInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is null) return;

        if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                _boundVm.FindPreviousMatchCommand.Execute(null);
            else
                _boundVm.FindNextMatchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnReplaceInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _boundVm is not null)
        {
            _boundVm.ReplaceCurrentMatchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnExplorerPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is null) return;

        if (e.Key == Key.Enter)
        {
            _boundVm.ConfirmExplorerPromptCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _boundVm.CancelExplorerPromptCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnTerminalFindKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is null)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                TerminalCanvas.FindPrevious();
            else
                TerminalCanvas.FindNext();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _boundVm.CloseTerminalFindCommand.Execute(null);
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        CloseAllDetachedPanelWindows();
        base.OnClosed(e);
        _boundVm?.Dispose();
    }

    private void OnAiPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _boundVm is not null)
        {
            _boundVm.SendAiPromptCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPaletteBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && _boundVm is not null)
        {
            _boundVm.CloseCommandPaletteCommand.Execute(null);
        }
    }

    private void OnWizardBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && _boundVm is not null)
        {
            _boundVm.CloseNewProjectWizardCommand.Execute(null);
        }
    }

    private void OnFolderBrowserBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && _boundVm is not null)
        {
            _boundVm.CloseFolderBrowserCommand.Execute(null);
        }
    }

    private void OnFolderBrowserPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is null) return;

        if (e.Key == Key.Enter)
        {
            _boundVm.SubmitFolderBrowserPathInputCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _boundVm.CloseFolderBrowserCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnFolderBrowserNewSubfolderKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundVm is null) return;

        if (e.Key == Key.Enter)
        {
            _boundVm.ConfirmCreateBrowseSubfolderCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _boundVm.IsCreatingBrowseSubfolder = false;
            e.Handled = true;
        }
    }

    private void OnBrowseFolderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_boundVm is not null && sender is Control { DataContext: FolderBrowserEntryViewModel entry })
        {
            _boundVm.EnterBrowseFolderEntryCommand.Execute(entry);
            e.Handled = true;
        }
    }

    private void OnDebugWatchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _boundVm is not null)
        {
            _boundVm.AddDebugWatchCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnDebugConsoleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _boundVm is not null)
        {
            _boundVm.RunDebugConsoleEvalCommand.Execute(null);
            e.Handled = true;
        }
    }
}

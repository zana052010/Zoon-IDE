using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Zoon.App.Icons;
using Zoon.Core.Ai;
using Zoon.Core.Ai.Agent;
using Zoon.Core.Documents;
using Zoon.Core.Workspace;
using Zoon.Plugins.Testing;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;
using Zoon.Terminal.Emulation;
using Zoon.Terminal.Pty;

namespace Zoon.App.ViewModels;

public sealed partial class FileTreeItemViewModel : ObservableObject
{
    public WorkspaceNode Node { get; }
    public int Depth { get; }
    public Thickness IndentMargin => new(Depth * 15, 0, 0, 0);
    public bool IsDirectory => Node.IsDirectory;
    public string Name => Node.Name;
    public string DisplayName => IsDirectory ? $"{Node.Name}/" : Node.Name;
    public string RelativePath => Node.RelativePath;
    public Geometry IconGeometry { get; }

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isSelected;

    public FileTreeItemViewModel(WorkspaceNode node, int depth, bool isExpanded = true)
    {
        Node = node;
        Depth = depth;
        _isExpanded = isExpanded;
        IconGeometry = MonochromeIconGeometries.ForLanguage(
            node.Language?.Id ?? LanguageId.PlainText,
            node.IsDirectory);
    }
}

public sealed partial class EditorTabViewModel : ObservableObject
{
    public OpenDocument Document { get; }
    public string Id => Document.Id;
    public string FileName => Document.FileName;
    public string LowerFileName => Document.FileName.ToLowerInvariant();
    public string RelativePath => Document.RelativePath;
    public string LanguageName => Document.Language.DisplayName;
    public string LspEngine => Document.Language.LspEngine;
    public Geometry IconGeometry { get; }

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isDirty;

    public EditorTabViewModel(OpenDocument document)
    {
        Document = document;
        _isDirty = document.IsDirty;
        IconGeometry = MonochromeIconGeometries.ForLanguage(document.Language.Id);
    }
}

public sealed record TerminalLineViewModel(string Text, IBrush ForegroundBrush);

public sealed partial class ChatMessageViewModel : ObservableObject
{
    public string Role { get; }
    public string? ProviderLabel { get; }
    public bool HasProviderLabel => !string.IsNullOrWhiteSpace(ProviderLabel);
    public bool IsUser => Role == "user";
    public bool IsAgentStep => Role == "tool";
    public bool IsAssistant => !IsUser && !IsAgentStep;

    [ObservableProperty]
    private string _content;

    // Cline-style Autonomous Agent Step Card metadata
    public int StepNumber { get; init; }
    public AgentToolKind? ToolKind { get; init; }
    public bool StepSuccess { get; init; } = true;
    public string StepHeaderText => StepNumber > 0 ? $"API Request · #{StepNumber}" : "API Request";
    public string StepStatusSymbol => StepSuccess ? "✓" : "✕";
    public string StepTitle { get; init; } = string.Empty;
    public string StepTargetPath { get; init; } = string.Empty;
    public bool HasStepTargetPath => !string.IsNullOrWhiteSpace(StepTargetPath);
    public string StepDetail { get; init; } = string.Empty;
    public bool HasStepDetail => !string.IsNullOrWhiteSpace(StepDetail);
    public int AddedLines { get; init; }
    public int RemovedLines { get; init; }
    public bool HasDiffStats => AddedLines > 0 || RemovedLines > 0;
    public string DiffStatsText => $"+{AddedLines} / -{RemovedLines}";
    public AgentFileCheckpoint? Checkpoint { get; init; }
    public bool CanInspectDiff => Checkpoint is not null && (Checkpoint.PreviousContent is not null || Checkpoint.NewContent is not null);
    public bool CanOpenTargetFile => ToolKind is AgentToolKind.ReadFile or AgentToolKind.WriteToFile or AgentToolKind.ReplaceInFile && HasStepTargetPath;

    [ObservableProperty]
    private bool _isReverted;

    public bool CanRevertCheckpoint => Checkpoint is not null && !IsReverted;
    public string RevertButtonLabel => Checkpoint?.ExistedBefore == false ? "Удалить" : (ToolKind == AgentToolKind.DeleteFile ? "Восстановить" : "Откатить");

    public Geometry StepIconGeometry => ToolKind switch
    {
        AgentToolKind.ReadFile => Geometry.Parse("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9,13 H15 M9,17 H13"),
        AgentToolKind.ListFiles => Geometry.Parse("M3,6.5 A2,2 0 0,1 5,4.5 H9.5 L11.5,7 H19 A2,2 0 0,1 21,9 V17.5 A2,2 0 0,1 19,19.5 H5 A2,2 0 0,1 3,17.5 Z"),
        AgentToolKind.SearchFiles => Geometry.Parse("M11,4 A7,7 0 1,0 11,18 A7,7 0 1,0 11,4 Z M16.5,16.5 L21,21"),
        AgentToolKind.WriteToFile => Geometry.Parse("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M12,12 V18 M9,15 H15"),
        AgentToolKind.ReplaceInFile => Geometry.Parse("M15.5,4.5 L19.5,8.5 L9,19 H5 V15 Z"),
        AgentToolKind.DeleteFile => Geometry.Parse("M5,7 H19 M9,7 V4.5 H15 V7 M7,7 L8,20 H16 L17,7"),
        AgentToolKind.RenameFile => Geometry.Parse("M4,12 H18 M13,7 L18,12 L13,17"),
        AgentToolKind.ExecuteCommand => Geometry.Parse("M4,6 L10,12 L4,18 M12,18 H20"),
        AgentToolKind.AttemptCompletion => Geometry.Parse("M5,13 L9.5,17.5 L19,7"),
        _ => Geometry.Parse("M6,3 H14 L19,8 V21 H6 Z")
    };

    public ExtractedCodePatch? ExtractedPatch => IsAssistant
        ? AiCodePatchExtractor.ExtractPrimaryCodeBlock(Content)
        : null;

    public bool HasCodePatch => ExtractedPatch is not null;

    public ChatMessageViewModel(string role, string content, string? providerLabel = null)
    {
        Role = role;
        _content = content;
        ProviderLabel = providerLabel;
    }

    public static ChatMessageViewModel CreateAgentStep(
        int stepNumber,
        AgentToolCall call,
        AgentToolExecutionResult result,
        string? providerLabel = null)
    {
        return new ChatMessageViewModel("tool", result.DetailText ?? string.Empty, providerLabel)
        {
            StepNumber = stepNumber,
            ToolKind = call.Kind,
            StepSuccess = result.Success,
            StepTitle = result.UiTitle,
            StepTargetPath = result.TargetPath ?? call.Path ?? call.Command ?? string.Empty,
            StepDetail = result.DetailText ?? string.Empty,
            AddedLines = result.AddedLines,
            RemovedLines = result.RemovedLines,
            Checkpoint = result.Checkpoint
        };
    }

    partial void OnContentChanged(string value)
    {
        OnPropertyChanged(nameof(ExtractedPatch));
        OnPropertyChanged(nameof(HasCodePatch));
    }

    partial void OnIsRevertedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRevertCheckpoint));
    }
}

public sealed record CompilerStatusViewModel(
    string DisplayName,
    string LanguagesText,
    string OriginLabel,
    string Notes,
    bool IsReady,
    IBrush StatusBrush)
{
    public static CompilerStatusViewModel FromInfo(CompilerInfo info)
    {
        var originLabel = info.Origin switch
        {
            CompilerOrigin.EmbeddedInProcess => "EMBEDDED",
            CompilerOrigin.BundledPortable => "BUNDLED",
            CompilerOrigin.SystemInstalled => "SYSTEM",
            _ => "MISSING"
        };

        // Strict monochrome status contrast (no acid green/orange)
        var brush = info.IsReady
            ? SolidColorBrush.Parse("#E5E5E5")
            : SolidColorBrush.Parse("#737373");

        return new CompilerStatusViewModel(
            info.DisplayName,
            string.Join(", ", info.SupportedLanguages),
            originLabel,
            info.Notes,
            info.IsReady,
            brush);
    }
}

public sealed record WorkspaceSearchHitViewModel(
    string FileName,
    string RelativePath,
    int LineNumber,
    string PreviewLine,
    WorkspaceNode Node);

public sealed record CommandPaletteEntryViewModel(
    string Id,
    string Category,
    string Title,
    string? Shortcut,
    Func<CancellationToken, Task> ExecuteAsync);

public sealed record ProblemRowViewModel(
    DiagnosticItem Diagnostic,
    string SeverityTag,
    IBrush SeverityBrush,
    string Code,
    string Message,
    string LocationText,
    string Source)
{
    private static readonly IBrush ErrorBrush = SolidColorBrush.Parse("#FFFFFF");
    private static readonly IBrush WarningBrush = SolidColorBrush.Parse("#B8B8B8");
    private static readonly IBrush InfoBrush = SolidColorBrush.Parse("#8C8C8C");

    public static ProblemRowViewModel FromDiagnostic(DiagnosticItem diag)
    {
        var (tag, brush) = diag.Severity switch
        {
            DiagnosticSeverity.Error => ("ERR", ErrorBrush),
            DiagnosticSeverity.Warning => ("WARN", WarningBrush),
            _ => ("INFO", InfoBrush)
        };

        var fileName = Path.GetFileName(diag.FilePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = diag.FilePath;
        }

        return new ProblemRowViewModel(
            diag,
            tag,
            brush,
            diag.Code,
            diag.Message,
            $"{fileName}:{diag.Line}:{diag.Column}",
            diag.Source);
    }
}

public sealed partial class TerminalTabViewModel : ObservableObject, IDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public TerminalBuffer Buffer { get; } = new(100, 14);
    public Vt100Emulator Emulator { get; }
    public IPtySession? Session { get; private set; }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isLivePty;

    [ObservableProperty]
    private TerminalShellKind _shellKind = TerminalShellKind.SystemPty;

    public TerminalTabViewModel(string title)
    {
        _title = title;
        Emulator = new Vt100Emulator(Buffer);
    }

    public void AttachSession(IPtySession session)
    {
        Session?.Dispose();
        Session = session;
        ShellKind = session.ShellKind;
        IsLivePty = session.IsRunning;
        Title = session.ShellKind == TerminalShellKind.ZoonBuiltIn
            ? "zoon-sh"
            : session.IsNativePty ? $"{session.ShellName} (pty)" : session.ShellName;
    }

    public void MarkExited()
    {
        IsLivePty = false;
    }

    public void WriteSystemLine(string text, string? ansiSgr = null)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(ansiSgr))
        {
            Emulator.Feed($"\x1b[{ansiSgr}m{normalized}\x1b[0m\r\n");
        }
        else
        {
            Emulator.Feed($"{normalized}\r\n");
        }
    }

    public void Clear()
    {
        Buffer.ClearAll();
    }

    public void Dispose()
    {
        Session?.Dispose();
        Session = null;
        IsLivePty = false;
    }
}

public sealed record TestExplorerRowViewModel(
    DiscoveredTestItem Item,
    string StatusBadge,
    string DurationText)
{
    public static TestExplorerRowViewModel FromItem(DiscoveredTestItem item)
    {
        var badge = item.Status switch
        {
            TestExecutionStatus.Passed => "PASS",
            TestExecutionStatus.Failed => "FAIL",
            _ => "PEND"
        };
        return new TestExplorerRowViewModel(item, badge, item.DurationText ?? "—");
    }
}

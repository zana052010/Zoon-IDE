namespace Zoon.Core.Ai.Agent;

public enum AgentMode
{
    Act = 0,
    Plan = 1
}

public enum AgentToolKind
{
    ListFiles = 0,
    ReadFile = 1,
    SearchFiles = 2,
    WriteToFile = 3,
    ReplaceInFile = 4,
    DeleteFile = 5,
    RenameFile = 6,
    ExecuteCommand = 7,
    AttemptCompletion = 8
}

public sealed class AgentAutoApprovePolicy
{
    public bool AutoApproveRead { get; set; } = true;
    public bool AutoApproveEdit { get; set; } = true;
    public bool AutoApproveDelete { get; set; } = true;
    public bool AutoApproveCommands { get; set; } = true;

    public bool IsAutoApproved(AgentToolKind kind) => kind switch
    {
        AgentToolKind.ListFiles or AgentToolKind.ReadFile or AgentToolKind.SearchFiles or AgentToolKind.AttemptCompletion => AutoApproveRead,
        AgentToolKind.WriteToFile or AgentToolKind.ReplaceInFile or AgentToolKind.RenameFile => AutoApproveEdit,
        AgentToolKind.DeleteFile => AutoApproveDelete,
        AgentToolKind.ExecuteCommand => AutoApproveCommands,
        _ => false
    };

    public string SummaryLabel
    {
        get
        {
            if (AutoApproveRead && AutoApproveEdit && AutoApproveDelete && AutoApproveCommands)
            {
                return "Полная автономия (Все действия)";
            }

            var parts = new List<string>(4);
            if (AutoApproveRead) parts.Add("Чтение");
            if (AutoApproveEdit) parts.Add("Файлы");
            if (AutoApproveDelete) parts.Add("Удаление");
            if (AutoApproveCommands) parts.Add("Команды");
            return parts.Count == 0 ? "Ручное подтверждение" : string.Join(", ", parts);
        }
    }
}

public sealed record AgentToolCall(
    AgentToolKind Kind,
    string? Path = null,
    string? Content = null,
    string? Diff = null,
    string? NewPath = null,
    string? Pattern = null,
    string? Command = null,
    bool Recursive = true,
    string? ResultText = null);

public sealed record ParsedAgentResponse(
    string ProseText,
    IReadOnlyList<AgentToolCall> ToolCalls,
    string RawText);

public sealed record AgentFileCheckpoint(
    string RelativePath,
    string FullPath,
    bool ExistedBefore,
    string? PreviousContent,
    string? NewContent,
    string? RenamedFromRelativePath = null,
    string? RenamedFromFullPath = null);

public sealed record AgentToolExecutionResult(
    bool Success,
    AgentToolKind ToolKind,
    string OutputForModel,
    string UiTitle,
    string? TargetPath,
    string? DetailText = null,
    int AddedLines = 0,
    int RemovedLines = 0,
    AgentFileCheckpoint? Checkpoint = null);

public sealed record AgentPendingApproval(
    AgentToolCall ToolCall,
    string ActionHeader,
    string TargetLabel,
    string? PreviewOriginalText,
    string? PreviewModifiedText,
    int AddedLines,
    int RemovedLines);

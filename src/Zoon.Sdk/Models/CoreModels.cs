namespace Zoon.Sdk.Models;

public enum LanguageId
{
    PlainText = 0,
    CSharp,
    Cpp,
    C,
    TypeScript,
    TypeScriptReact,
    JavaScript,
    JavaScriptReact,
    Html,
    Css,
    Scss,
    Json,
    Xml,
    Axaml,
    CMake,
    Markdown,
    Http
}

public enum ProjectKind
{
    Unknown = 0,
    DotNetCSharp,
    CppCMake,
    CppMake,
    CSingleFile,
    WebNode,
    WebStatic,
    MultiStack
}

public enum DiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public sealed record DiagnosticItem(
    string FilePath,
    int Line,
    int Column,
    DiagnosticSeverity Severity,
    string Code,
    string Message,
    string Source);

public sealed record ZoonCommand(
    string Id,
    string Title,
    string Category,
    string? Shortcut,
    Func<CancellationToken, Task> ExecuteAsync);

public sealed record RunProfile(
    string Id,
    string Name,
    ProjectKind Kind,
    string Command,
    string Arguments,
    string WorkingDirectory,
    string Description);

public sealed record AiChatMessage(
    string Id,
    string Role,
    string Content,
    DateTimeOffset Timestamp,
    string? ContextFile = null);

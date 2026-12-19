using Zoon.Sdk.Models;

namespace Zoon.Sdk.Contracts;

public enum CompilerOrigin
{
    EmbeddedInProcess = 0,
    BundledPortable = 1,
    SystemInstalled = 2,
    Missing = 3
}

public sealed record CompilerInfo(
    string Id,
    string DisplayName,
    LanguageId[] SupportedLanguages,
    CompilerOrigin Origin,
    string? ExecutablePath,
    string? Version,
    bool IsReady,
    string Notes);

public sealed record CompilationRequest(
    LanguageId Language,
    string SourcePath,
    string? SourceCode,
    string OutputDirectory,
    bool RunAfterCompile = false,
    string[]? ExtraArguments = null);

public sealed record CompilationResult(
    bool Success,
    int ExitCode,
    string? ArtifactPath,
    string StandardOutput,
    string StandardError,
    IReadOnlyList<DiagnosticItem> Diagnostics,
    TimeSpan Elapsed);

public interface IEmbeddedCompiler
{
    string Id { get; }
    string DisplayName { get; }
    IReadOnlyList<LanguageId> SupportedLanguages { get; }
    CompilerInfo Inspect();
    Task<CompilationResult> CompileAsync(CompilationRequest request, CancellationToken cancellationToken = default);
}

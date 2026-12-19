using Zoon.Compilers.CSharp;
using Zoon.Compilers.Cpp;
using Zoon.Compilers.Web;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Compilers.Orchestration;

/// <summary>
/// Единый координатор встроенных компиляторов Zoon (C# Roslyn, C/C++ Clang/Zig/GCC, Web Bun/esbuild/Node/Built-in).
/// </summary>
public sealed class CompilerOrchestrator(
    InProcessRoslynCompiler csharpCompiler,
    CppToolchainCompiler cppCompiler,
    WebToolchainCompiler webCompiler,
    IEventBus eventBus)
{
    public IEmbeddedCompiler? ResolveCompiler(LanguageId language)
    {
        return language switch
        {
            LanguageId.CSharp => csharpCompiler,
            LanguageId.C or LanguageId.Cpp => cppCompiler,
            LanguageId.TypeScript or LanguageId.TypeScriptReact or LanguageId.JavaScript
                or LanguageId.JavaScriptReact or LanguageId.Html or LanguageId.Css
                or LanguageId.Scss or LanguageId.Json => webCompiler,
            _ => null
        };
    }

    public async Task<CompilationResult> CompileDocumentAsync(
        OpenDocument document,
        bool runAfterCompile = true,
        CancellationToken cancellationToken = default)
    {
        var compiler = ResolveCompiler(document.Language.Id);
        if (compiler is null)
        {
            var msg = $"Язык '{document.Language.DisplayName}' не требует компиляции.";
            return new CompilationResult(true, 0, null, msg, string.Empty, [], TimeSpan.Zero);
        }

        var outputDir = Path.Combine(Path.GetTempPath(), "zoon-build", document.Id[..8]);
        var request = new CompilationRequest(
            Language: document.Language.Id,
            SourcePath: document.FullPath,
            SourceCode: document.Content,
            OutputDirectory: outputDir,
            RunAfterCompile: runAfterCompile);

        var result = await compiler.CompileAsync(request, cancellationToken);
        eventBus.Publish(new DiagnosticsUpdatedEvent(result.Diagnostics));
        return result;
    }
}

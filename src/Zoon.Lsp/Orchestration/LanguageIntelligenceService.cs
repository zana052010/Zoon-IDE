using Microsoft.Extensions.DependencyInjection;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Lsp.Cpp;
using Zoon.Lsp.CSharp;
using Zoon.Lsp.Protocol;
using Zoon.Lsp.Web;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Lsp.Orchestration;

/// <summary>
/// Единый координатор языкового интеллекта Zoon IDE (Roslyn C# 14 + clangd/C++ + Web TS/HTML/CSS/JSON).
/// </summary>
public sealed class LanguageIntelligenceService(
    RoslynLanguageService roslyn,
    CppLanguageService cpp,
    WebLanguageService web,
    IEventBus eventBus) : IDisposable
{
    public ILanguageIntelligenceProvider? ResolveProvider(LanguageId language) => language switch
    {
        LanguageId.CSharp => roslyn,
        LanguageId.C or LanguageId.Cpp => cpp,
        LanguageId.TypeScript or LanguageId.TypeScriptReact or LanguageId.JavaScript
            or LanguageId.JavaScriptReact or LanguageId.Html or LanguageId.Css
            or LanguageId.Scss or LanguageId.Json => web,
        _ => null
    };

    public async Task<IReadOnlyList<DiagnosticItem>> AnalyzeDocumentAsync(
        OpenDocument document,
        bool publishToProblems = true,
        CancellationToken cancellationToken = default)
    {
        var provider = ResolveProvider(document.Language.Id);
        if (provider is null) return [];

        var diags = await provider.AnalyzeAsync(document.FullPath, document.Content, document.Language.Id, cancellationToken);
        if (publishToProblems)
        {
            eventBus.Publish(new DiagnosticsUpdatedEvent(diags));
        }
        return diags;
    }

    public Task<IReadOnlyList<CompletionSuggestion>> GetCompletionsAsync(
        OpenDocument document,
        int caretOffset,
        CancellationToken cancellationToken = default)
    {
        var provider = ResolveProvider(document.Language.Id);
        return provider is null
            ? Task.FromResult<IReadOnlyList<CompletionSuggestion>>([])
            : provider.GetCompletionsAsync(document.FullPath, document.Content, caretOffset, document.Language.Id, cancellationToken);
    }

    public Task<HoverResult?> GetHoverAsync(
        OpenDocument document,
        int caretOffset,
        CancellationToken cancellationToken = default)
    {
        var provider = ResolveProvider(document.Language.Id);
        return provider is null
            ? Task.FromResult<HoverResult?>(null)
            : provider.GetHoverAsync(document.FullPath, document.Content, caretOffset, document.Language.Id, cancellationToken);
    }

    public Task<DefinitionLocation?> GetDefinitionAsync(
        OpenDocument document,
        int caretOffset,
        CancellationToken cancellationToken = default)
    {
        var provider = ResolveProvider(document.Language.Id);
        return provider is null
            ? Task.FromResult<DefinitionLocation?>(null)
            : provider.GetDefinitionAsync(document.FullPath, document.Content, caretOffset, document.Language.Id, cancellationToken);
    }

    public Task<IReadOnlyList<QuickFixAction>> GetQuickFixesAsync(
        OpenDocument document,
        int caretOffset,
        IReadOnlyList<DiagnosticItem> diagnostics,
        CancellationToken cancellationToken = default)
    {
        var provider = ResolveProvider(document.Language.Id);
        return provider is null
            ? Task.FromResult<IReadOnlyList<QuickFixAction>>([])
            : provider.GetQuickFixesAsync(document.FullPath, document.Content, caretOffset, diagnostics, document.Language.Id, cancellationToken);
    }

    public Task<SignatureHelpResult?> GetSignatureHelpAsync(
        OpenDocument document,
        int caretOffset,
        CancellationToken cancellationToken = default)
    {
        var provider = ResolveProvider(document.Language.Id);
        return provider is null
            ? Task.FromResult<SignatureHelpResult?>(null)
            : provider.GetSignatureHelpAsync(document.FullPath, document.Content, caretOffset, document.Language.Id, cancellationToken);
    }

    public Task<bool> InitializeCppWorkspaceAsync(string workspaceRoot, CancellationToken cancellationToken = default) =>
        cpp.TryConnectClangdAsync(workspaceRoot, cancellationToken);

    public void Dispose()
    {
        cpp.Dispose();
    }
}

public static class ZoonLspExtensions
{
    public static IServiceCollection AddZoonLsp(this IServiceCollection services)
    {
        services.AddSingleton<RoslynLanguageService>();
        services.AddSingleton<CppLanguageService>();
        services.AddSingleton<WebLanguageService>();
        services.AddSingleton<LanguageIntelligenceService>();
        return services;
    }
}

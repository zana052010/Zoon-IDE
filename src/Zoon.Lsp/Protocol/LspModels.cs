using Zoon.Sdk.Models;

namespace Zoon.Lsp.Protocol;

public readonly record struct LspPosition(int Line, int Character);

public readonly record struct LspRange(LspPosition Start, LspPosition End);

public enum CompletionKind
{
    Keyword = 0,
    Class = 1,
    Method = 2,
    Property = 3,
    Variable = 4,
    Snippet = 5,
    Tag = 6,
    CssProperty = 7,
    Namespace = 8,
    Header = 9,
    Enum = 10,
    Field = 11
}

public sealed record CompletionSuggestion(
    string Label,
    string InsertText,
    CompletionKind Kind,
    string Detail,
    string? Documentation = null,
    string? ShortType = null,
    int BasePriority = 0,
    int? ReplaceStartOffset = null,
    int? ReplaceLength = null)
{
    public string KindBadge => Kind switch
    {
        CompletionKind.Keyword => "KW",
        CompletionKind.Class => "TY",
        CompletionKind.Method => "FN",
        CompletionKind.Property => "PR",
        CompletionKind.Variable => "VR",
        CompletionKind.Snippet => "SN",
        CompletionKind.Tag => "TG",
        CompletionKind.CssProperty => "CS",
        CompletionKind.Namespace => "NS",
        CompletionKind.Header => "HD",
        CompletionKind.Enum => "EN",
        CompletionKind.Field => "FD",
        _ => "ID"
    };

    public string KindDisplayName => Kind switch
    {
        CompletionKind.Keyword => "Ключевое слово",
        CompletionKind.Class => "Тип / Класс",
        CompletionKind.Method => "Метод / Функция",
        CompletionKind.Property => "Свойство",
        CompletionKind.Variable => "Переменная",
        CompletionKind.Snippet => "Сниппет кода",
        CompletionKind.Tag => "HTML / JSX тег",
        CompletionKind.CssProperty => "CSS свойство",
        CompletionKind.Namespace => "Пространство имён",
        CompletionKind.Header => "Заголовочный файл",
        CompletionKind.Enum => "Перечисление",
        CompletionKind.Field => "Поле",
        _ => "Символ"
    };

    public string CompactRightTag => !string.IsNullOrWhiteSpace(ShortType)
        ? ShortType!
        : Kind switch
        {
            CompletionKind.Keyword => "keyword",
            CompletionKind.Snippet => "snippet",
            CompletionKind.Header => "header",
            CompletionKind.Namespace => "namespace",
            _ => string.Empty
        };
}

public sealed record SignatureParameterInfo(
    string Label,
    string? Documentation = null);

public sealed record SignatureInformation(
    string Label,
    IReadOnlyList<SignatureParameterInfo> Parameters,
    string? Documentation = null);

public sealed record SignatureHelpResult(
    IReadOnlyList<SignatureInformation> Signatures,
    int ActiveSignature,
    int ActiveParameter);

public sealed record HoverResult(
    string Signature,
    string Documentation,
    string SourceEngine);

public sealed record DefinitionLocation(
    string FilePath,
    int Line,
    int Column,
    string SymbolName);

public sealed record TextEditPatch(
    int StartOffset,
    int Length,
    string ReplacementText);

public sealed record QuickFixAction(
    string Title,
    string DiagnosticCode,
    TextEditPatch Edit);

public interface ILanguageIntelligenceProvider
{
    IReadOnlyList<LanguageId> SupportedLanguages { get; }
    string EngineName { get; }

    Task<IReadOnlyList<DiagnosticItem>> AnalyzeAsync(
        string filePath,
        string content,
        LanguageId language,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompletionSuggestion>> GetCompletionsAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default);

    Task<HoverResult?> GetHoverAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default);

    Task<DefinitionLocation?> GetDefinitionAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<QuickFixAction>> GetQuickFixesAsync(
        string filePath,
        string content,
        int caretOffset,
        IReadOnlyList<DiagnosticItem> diagnostics,
        LanguageId language,
        CancellationToken cancellationToken = default);

    Task<SignatureHelpResult?> GetSignatureHelpAsync(
        string filePath,
        string content,
        int caretOffset,
        LanguageId language,
        CancellationToken cancellationToken = default) => Task.FromResult<SignatureHelpResult?>(null);
}

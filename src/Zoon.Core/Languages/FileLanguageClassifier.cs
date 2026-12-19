using Zoon.Sdk.Models;

namespace Zoon.Core.Languages;

public sealed record LanguageDescriptor(
    LanguageId Id,
    string DisplayName,
    string BadgeText,
    string BadgeColorHex,
    string TextMateExtension,
    string LspEngine);

public static class FileLanguageClassifier
{
    private static readonly LanguageDescriptor PlainTextDescriptor = new(
        LanguageId.PlainText, "Plain Text", "TXT", "#A6A6A6", ".txt", "none");

    public static LanguageDescriptor Classify(string fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return PlainTextDescriptor;
        }

        var fileName = Path.GetFileName(fileNameOrPath);
        if (fileName.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase))
        {
            return new(LanguageId.CMake, "CMake", "CM", "#D4D4D4", ".cmake", "cmake-language-server");
        }

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".cs" => new(LanguageId.CSharp, "C#", "C#", "#E5E5E5", ".cs", "roslyn"),
            ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" or ".hxx"
                => new(LanguageId.Cpp, "C++", "C++", "#E5E5E5", ".cpp", "clangd"),
            ".c" or ".h"
                => new(LanguageId.C, "C", "C", "#D4D4D4", ".c", "clangd"),
            ".tsx" => new(LanguageId.TypeScriptReact, "TypeScript React", "TSX", "#E5E5E5", ".tsx", "typescript-language-server"),
            ".ts" or ".mts" or ".cts"
                => new(LanguageId.TypeScript, "TypeScript", "TS", "#D4D4D4", ".ts", "typescript-language-server"),
            ".jsx" => new(LanguageId.JavaScriptReact, "JavaScript React", "JSX", "#E5E5E5", ".jsx", "typescript-language-server"),
            ".js" or ".mjs" or ".cjs"
                => new(LanguageId.JavaScript, "JavaScript", "JS", "#D4D4D4", ".js", "typescript-language-server"),
            ".html" or ".htm"
                => new(LanguageId.Html, "HTML", "<>", "#D4D4D4", ".html", "vscode-html-language-server"),
            ".css" => new(LanguageId.Css, "CSS", "#", "#BFBFBF", ".css", "vscode-css-language-server"),
            ".scss" or ".sass" or ".less"
                => new(LanguageId.Scss, "SCSS", "#", "#BFBFBF", ".scss", "vscode-css-language-server"),
            ".json" or ".jsonc"
                => new(LanguageId.Json, "JSON", "{}", "#BFBFBF", ".json", "vscode-json-language-server"),
            ".axaml" or ".xaml"
                => new(LanguageId.Axaml, "Avalonia XAML", "AX", "#D4D4D4", ".xml", "avalonia-lsp"),
            ".xml" or ".csproj" or ".props" or ".slnx"
                => new(LanguageId.Xml, "XML", "</>", "#BFBFBF", ".xml", "xml-ls"),
            ".cmake"
                => new(LanguageId.CMake, "CMake", "CM", "#D4D4D4", ".cmake", "cmake-language-server"),
            ".md" or ".markdown"
                => new(LanguageId.Markdown, "Markdown", "MD", "#A6A6A6", ".md", "marksman"),
            ".http" or ".rest"
                => new(LanguageId.Http, "HTTP Request", "API", "#D4D4D4", ".http", "zoon-http"),
            _ => PlainTextDescriptor
        };
    }
}

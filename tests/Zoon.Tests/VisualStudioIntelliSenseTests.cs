using Xunit;
using Zoon.Lsp.Completion;
using Zoon.Lsp.Cpp;
using Zoon.Lsp.CSharp;
using Zoon.Lsp.Protocol;
using Zoon.Lsp.Web;
using Zoon.Sdk.Models;

namespace Zoon.Tests;

public sealed class VisualStudioIntelliSenseTests
{
    [Fact]
    public void CompletionMatcher_SupportsCamelCase_SnakeCase_KebabCase_ScopeAndMru()
    {
        CompletionMatcher.ClearMru();

        var items = new[]
        {
            new CompletionSuggestion("WriteLine", "WriteLine", CompletionKind.Method, "void Console.WriteLine(string value)"),
            new CompletionSuggestion("Write", "Write", CompletionKind.Method, "void Console.Write(string value)"),
            new CompletionSuggestion("unique_ptr", "unique_ptr", CompletionKind.Class, "std::unique_ptr<T>"),
            new CompletionSuggestion("unordered_map", "unordered_map", CompletionKind.Class, "std::unordered_map<K, V>"),
            new CompletionSuggestion("backdrop-filter", "backdrop-filter: $0;", CompletionKind.CssProperty, "CSS backdrop-filter"),
            new CompletionSuggestion("querySelectorAll", "querySelectorAll", CompletionKind.Method, "document.querySelectorAll")
        };

        // 1. CamelCase hump matching ("WL" -> "WriteLine")
        var camelHits = CompletionMatcher.FilterAndRank(items, "WL");
        Assert.NotEmpty(camelHits);
        Assert.Equal("WriteLine", camelHits[0].Suggestion.Label);
        Assert.Contains(0, camelHits[0].MatchedIndices); // 'W'
        Assert.Contains(5, camelHits[0].MatchedIndices); // 'L'

        // 2. Multi-hump JS CamelCase ("qSA" -> "querySelectorAll")
        var qsaHits = CompletionMatcher.FilterAndRank(items, "qSA");
        Assert.NotEmpty(qsaHits);
        Assert.Equal("querySelectorAll", qsaHits[0].Suggestion.Label);

        // 3. Snake_case boundary matching ("uptr" -> "unique_ptr", "um" -> "unordered_map")
        var uptrHits = CompletionMatcher.FilterAndRank(items, "uptr");
        Assert.NotEmpty(uptrHits);
        Assert.Equal("unique_ptr", uptrHits[0].Suggestion.Label);

        var umHits = CompletionMatcher.FilterAndRank(items, "um");
        Assert.NotEmpty(umHits);
        Assert.Equal("unordered_map", umHits[0].Suggestion.Label);

        // 4. Kebab-case boundary matching ("bf" -> "backdrop-filter")
        var cssHits = CompletionMatcher.FilterAndRank(items, "bf");
        Assert.NotEmpty(cssHits);
        Assert.Equal("backdrop-filter", cssHits[0].Suggestion.Label);

        // 5. MRU boost promotes recently accepted item on empty query
        CompletionMatcher.RecordAccepted("WriteLine");
        var emptyHits = CompletionMatcher.FilterAndRank(items, "");
        Assert.Equal("WriteLine", emptyHits[0].Suggestion.Label);

        // 6. Kind category filter
        var typeOnly = CompletionMatcher.FilterAndRank(items, "", kindFilter: CompletionKind.Class);
        Assert.All(typeOnly, t => Assert.Equal(CompletionKind.Class, t.Suggestion.Kind));
    }

    [Fact]
    public async Task RoslynLanguageService_SupportsLinqExtensions_ImplicitUsings_TargetNew_Snippets_AndSignatureHelp()
    {
        var ct = TestContext.Current.CancellationToken;
        var roslyn = new RoslynLanguageService();

        // 1. LINQ extension methods without explicit 'using System.Linq;' (Implicit Usings!)
        const string linqCode = """
            var numbers = new[] { 1, 2, 3, 4 };
            var evens = numbers.Wh
            """;
        var caretAfterWh = linqCode.IndexOf("numbers.Wh", StringComparison.Ordinal) + "numbers.Wh".Length;
        var linqItems = await roslyn.GetCompletionsAsync("Program.cs", linqCode, caretAfterWh, LanguageId.CSharp, ct);
        Assert.Contains(linqItems, i => i.Label == "Where" && i.Kind == CompletionKind.Method);

        // 2. Target-typed 'new ' constructor suggestion
        const string newCode = """
            public class Demo
            {
                void M()
                {
                    StringBuilder sb = new 
                }
            }
            """;
        var caretAfterNew = newCode.IndexOf("new ", StringComparison.Ordinal) + "new ".Length;
        var newItems = await roslyn.GetCompletionsAsync("Demo.cs", newCode, caretAfterNew, LanguageId.CSharp, ct);
        Assert.NotEmpty(newItems);
        Assert.Equal("StringBuilder", newItems[0].Label);
        Assert.Equal("StringBuilder($0)", newItems[0].InsertText);

        // 3. C# snippets ('cw' -> 'Console.WriteLine($0);')
        const string snipCode = "cw";
        var snipItems = await roslyn.GetCompletionsAsync("Scratch.cs", snipCode, 2, LanguageId.CSharp, ct);
        Assert.Contains(snipItems, i => i.Label == "cw" && i.Kind == CompletionKind.Snippet && i.InsertText.Contains("$0"));

        // 4. Overload Signature Help with active parameter tracking
        const string callCode = """
            public class Calc
            {
                public int Clamp(int value, int min, int max) => value;
                public double Clamp(double value, double min, double max) => value;

                void Test()
                {
                    Clamp(10, 0, 
                }
            }
            """;
        var caretInArg3 = callCode.IndexOf("Clamp(10, 0, ", StringComparison.Ordinal) + "Clamp(10, 0, ".Length;
        var sigHelp = await roslyn.GetSignatureHelpAsync("Calc.cs", callCode, caretInArg3, LanguageId.CSharp, ct);
        Assert.NotNull(sigHelp);
        Assert.Equal(2, sigHelp!.Signatures.Count);
        Assert.Equal(2, sigHelp.ActiveParameter); // 3rd argument (0-indexed = 2)
    }

    [Fact]
    public async Task CppLanguageService_SupportsIncludeHeaders_StdScopeWithoutDuplication_ContainerAndStructMembers_AndSignatureHelp()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cpp = new CppLanguageService();

        // 1. '#include <vec' suggests 'vector' with closing '>' and exact replacement offset after '<'
        const string includeCode = "#include <vec";
        var incItems = await cpp.GetCompletionsAsync("main.cpp", includeCode, includeCode.Length, LanguageId.Cpp, ct);
        Assert.NotEmpty(incItems);
        Assert.Equal("vector", incItems[0].Label);
        Assert.Equal("vector>", incItems[0].InsertText);
        Assert.Equal("#include <".Length, incItems[0].ReplaceStartOffset);

        // 2. 'std::vec' suggests 'vector' (NOT 'std::vector') so committing produces 'std::vector', never 'std::std::vector'!
        const string stdCode = "#include <vector>\nint main() {\n  std::vec";
        var stdItems = await cpp.GetCompletionsAsync("main.cpp", stdCode, stdCode.Length, LanguageId.Cpp, ct);
        Assert.NotEmpty(stdItems);
        Assert.Equal("vector", stdItems[0].Label);
        Assert.Equal("vector", stdItems[0].InsertText);
        Assert.Equal(stdCode.IndexOf("std::", StringComparison.Ordinal) + 5, stdItems[0].ReplaceStartOffset);

        // 3. STL Container & User Struct member completion via '.' and smart pointer '->'
        const string memberCode = """
            #include <vector>
            #include <memory>

            struct Renderer {
                int frameCount;
                void drawFrame(float dt);
            };

            int main() {
                std::vector<int> items;
                items.em
                auto ptr = std::make_unique<Renderer>();
                ptr->
            }
            """;

        var vecCaret = memberCode.IndexOf("items.em", StringComparison.Ordinal) + "items.em".Length;
        var vecMembers = await cpp.GetCompletionsAsync("main.cpp", memberCode, vecCaret, LanguageId.Cpp, ct);
        Assert.Contains(vecMembers, m => m.Label == "emplace_back");
        Assert.Contains(vecMembers, m => m.Label == "empty");

        var ptrCaret = memberCode.IndexOf("ptr->", StringComparison.Ordinal) + "ptr->".Length;
        var ptrMembers = await cpp.GetCompletionsAsync("main.cpp", memberCode, ptrCaret, LanguageId.Cpp, ct);
        Assert.Contains(ptrMembers, m => m.Label == "drawFrame" && m.Kind == CompletionKind.Method);
        Assert.Contains(ptrMembers, m => m.Label == "frameCount" && m.Kind == CompletionKind.Field);

        // 4. C/C++ Signature Help
        const string printfCode = "int main() { snprintf(buf, 128, ";
        var sigHelp = await cpp.GetSignatureHelpAsync("main.c", printfCode, printfCode.Length, LanguageId.C, ct);
        Assert.NotNull(sigHelp);
        Assert.Equal(2, sigHelp!.ActiveParameter);
        Assert.Contains("format", sigHelp.Signatures[0].Parameters[2].Label);
    }

    [Fact]
    public async Task WebLanguageService_SupportsDotMembers_HtmlJsxTags_CssValues_AndSignatureHelp()
    {
        var ct = TestContext.Current.CancellationToken;
        var web = new WebLanguageService();

        // 1. 'console.er' -> 'error' (member name only, no 'console.console.error' duplication!)
        const string jsDot = "console.er";
        var dotItems = await web.GetCompletionsAsync("app.ts", jsDot, jsDot.Length, LanguageId.TypeScript, ct);
        Assert.NotEmpty(dotItems);
        Assert.Equal("error", dotItems[0].Label);
        Assert.Equal("error", dotItems[0].InsertText);
        Assert.Equal("console.".Length, dotItems[0].ReplaceStartOffset);

        // 2. JSX '<Glas' -> local React component '<GlassCard $0/>'
        const string tsxCode = "function GlassCard() { return null; }\nexport function App() { return <Glas";
        var tagItems = await web.GetCompletionsAsync("App.tsx", tsxCode, tsxCode.Length, LanguageId.TypeScriptReact, ct);
        Assert.NotEmpty(tagItems);
        Assert.Equal("GlassCard", tagItems[0].Label);
        Assert.Equal("GlassCard $0/>", tagItems[0].InsertText);

        // 3. CSS 'display: fl' -> 'flex;'
        const string cssCode = ".panel {\n  display: fl";
        var cssValItems = await web.GetCompletionsAsync("style.css", cssCode, cssCode.Length, LanguageId.Css, ct);
        Assert.NotEmpty(cssValItems);
        Assert.Equal("flex", cssValItems[0].Label);
        Assert.Equal("flex;", cssValItems[0].InsertText);

        // 4. JS Signature Help
        const string hookCall = "useEffect(() => {}, ";
        var sig = await web.GetSignatureHelpAsync("App.tsx", hookCall, hookCall.Length, LanguageId.TypeScriptReact, ct);
        Assert.NotNull(sig);
        Assert.Equal(1, sig!.ActiveParameter);
    }
}

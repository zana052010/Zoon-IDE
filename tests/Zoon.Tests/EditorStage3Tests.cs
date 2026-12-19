using AvaloniaEdit.Document;
using Xunit;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Core.Workspace;
using Zoon.Editor.Diff;
using Zoon.Editor.Editing;
using Zoon.Editor.Search;
using Zoon.Sdk.Models;

namespace Zoon.Tests;

public sealed class EditorStage3Tests
{
    [Fact]
    public void CodeFoldingStrategy_FoldsBracesRegionsAndIgnoresStringsAndComments()
    {
        const string csharpCode = """
            namespace Demo
            {
                #region Helpers
                public class Sample
                {
                    // { fake brace in line comment
                    /* { fake brace in block comment
                       spanning two lines */
                    public string Text = "{ fake brace in string }";
                    public void Run()
                    {
                        var x = 1;
                    }
                }
                #endregion
            }
            """;

        var doc = new TextDocument(csharpCode);
        var strategy = new CodeFoldingStrategy();
        var foldings = strategy.CreateNewFoldings(doc, LanguageId.CSharp, out var err).ToList();

        Assert.Equal(-1, err);
        Assert.Contains(foldings, f => f.Name == "Helpers");
        Assert.Contains(foldings, f => f.Name == "/* ... */");
        // Namespace + Sample + Run braces = 3 brace blocks (fake braces in comments/strings ignored)
        Assert.Equal(3, foldings.Count(f => f.Name == "{ ... }"));
    }

    [Fact]
    public void CodeFoldingStrategy_FoldsMultiLineHtmlTagsAndSkipsVoidTags()
    {
        const string html = """
            <div class="card">
              <img src="hero.png">
              <br>
              <section>
                <p>Hello</p>
              </section>
            </div>
            """;

        var doc = new TextDocument(html);
        var strategy = new CodeFoldingStrategy();
        var foldings = strategy.CreateNewFoldings(doc, LanguageId.Html, out _).ToList();

        Assert.Contains(foldings, f => f.Name == "<div>...</div>");
        Assert.Contains(foldings, f => f.Name == "<section>...</section>");
        Assert.DoesNotContain(foldings, f => f.Name.Contains("img", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(foldings, f => f.Name.Contains("br", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("<div className=\"glass\">", LanguageId.TypeScriptReact, true, "</div>")]
    [InlineData("<section>", LanguageId.Html, true, "</section>")]
    [InlineData("<input type=\"text\">", LanguageId.Html, false, "")]
    [InlineData("<GlassPanel />", LanguageId.TypeScriptReact, false, "")]
    [InlineData("const fn = (x) =>", LanguageId.TypeScriptReact, false, "")]
    [InlineData("std::vector<int>", LanguageId.Cpp, false, "")]
    public void AutoPairHandler_ComputesClosingTagsCorrectly(
        string beforeCaret,
        LanguageId language,
        bool expectedResult,
        string expectedTag)
    {
        var ok = AutoPairHandler.TryComputeAutoClosingTag(beforeCaret, language, out var tag);
        Assert.Equal(expectedResult, ok);
        Assert.Equal(expectedTag, tag);
    }

    [Fact]
    public void DocumentSearchEngine_SupportsCaseWholeWordRegexAndReplaceAll()
    {
        const string source = "const app = App();\nconst apple = app + APP;";

        var insensitive = DocumentSearchEngine.FindAll(source, "app", new SearchOptions());
        Assert.Equal(5, insensitive.Matches.Count);

        var wholeWord = DocumentSearchEngine.FindAll(source, "app", new SearchOptions(WholeWord: true));
        Assert.Equal(4, wholeWord.Matches.Count);

        var caseSensitive = DocumentSearchEngine.FindAll(source, "app", new SearchOptions(MatchCase: true, WholeWord: true));
        Assert.Equal(2, caseSensitive.Matches.Count);

        var regex = DocumentSearchEngine.FindAll(source, @"app\w*", new SearchOptions(UseRegex: true));
        Assert.Equal(5, regex.Matches.Count);

        var invalidRegex = DocumentSearchEngine.FindAll(source, "[unclosed", new SearchOptions(UseRegex: true));
        Assert.NotNull(invalidRegex.ErrorMessage);
        Assert.Empty(invalidRegex.Matches);

        var (replaced, count, err) = DocumentSearchEngine.ReplaceAll(
            source, "app", "zoon", new SearchOptions(MatchCase: true, WholeWord: true));
        Assert.Null(err);
        Assert.Equal(2, count);
        Assert.Contains("const zoon = App();", replaced);
        Assert.Contains("const apple = zoon + APP;", replaced);
    }

    [Fact]
    public void LineDiffEngine_ComputesAddedRemovedAndUnchangedLines()
    {
        const string original = "line1\nline2\nline3\nline4";
        const string modified = "line1\nline2-edited\nline3\nline4\nline5";

        var diff = LineDiffEngine.Compute(original, modified);

        Assert.True(diff.HasChanges);
        Assert.Equal(2, diff.AddedCount);
        Assert.Equal(1, diff.RemovedCount);
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Removed && l.Text == "line2");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.Text == "line2-edited");
        Assert.Contains(diff.Lines, l => l.Kind == DiffLineKind.Added && l.Text == "line5");
    }

    [Fact]
    public async Task WorkspaceService_CreateRenameDeleteAndSaveAll_WorkOnRealDisk()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"zoon_crud_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var bus = new EventBus();
            var ws = new WorkspaceService(new ProjectDetector(), bus);
            ws.OpenDirectory(tempDir);

            var folder = ws.CreateFolder(null, "src");
            Assert.True(Directory.Exists(folder.FullPath));

            var file = ws.CreateFile("src", "hello.cpp", "int main() { return 0; }");
            Assert.True(File.Exists(file.FullPath));
            Assert.Equal(LanguageId.Cpp, file.Language?.Id);

            var renamed = ws.RenameNode(file, "engine.cpp");
            Assert.False(File.Exists(file.FullPath));
            Assert.True(File.Exists(renamed.FullPath));

            var docs = new DocumentService(bus);
            var opened = await docs.OpenAsync(renamed, ct);
            Assert.Equal("int main() { return 0; }", opened.OriginalContent);

            docs.UpdateContent(opened, "int main() { return 7; }");
            var savedCount = await docs.SaveAllAsync(ct);
            Assert.Equal(1, savedCount);
            Assert.Equal("int main() { return 7; }", opened.OriginalContent);
            Assert.Equal("int main() { return 7; }", await File.ReadAllTextAsync(renamed.FullPath, ct));

            ws.DeleteNode(renamed);
            Assert.False(File.Exists(renamed.FullPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}

using System.Text.RegularExpressions;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using Zoon.Sdk.Models;

namespace Zoon.Editor.Editing;

/// <summary>
/// Мульти-языковая стратегия сворачивания кода (Code Folding) для C#, C, C++, JS/TS/JSX/TSX, HTML, CSS/SCSS, JSON, XML/AXAML:
/// - сворачивание блоков { ... } с корректным пропуском строк и комментариев;
/// - сворачивание многострочных комментариев /* ... */ и директив #region ... #endregion;
/// - сворачивание многострочных XML / HTML / AXAML / JSX тегов.
/// </summary>
public sealed partial class CodeFoldingStrategy
{
    private static readonly HashSet<string> VoidHtmlTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr"
    };

    [GeneratedRegex(@"<(/?)([A-Za-z][A-Za-z0-9_:\.\-]*)([^<>]*?)>", RegexOptions.Compiled)]
    private static partial Regex TagRegex();

    public void UpdateFoldings(FoldingManager manager, TextDocument document, LanguageId language)
    {
        var newFoldings = CreateNewFoldings(document, language, out var firstErrorOffset);
        manager.UpdateFoldings(newFoldings, firstErrorOffset);
    }

    public IEnumerable<NewFolding> CreateNewFoldings(TextDocument document, LanguageId language, out int firstErrorOffset)
    {
        firstErrorOffset = -1;
        if (document.TextLength == 0)
        {
            return [];
        }

        var text = document.Text;
        var foldings = new List<NewFolding>();

        if (language is LanguageId.Html or LanguageId.Xml or LanguageId.Axaml)
        {
            CollectTagFoldings(document, text, foldings);
        }
        else
        {
            CollectBraceAndCommentFoldings(document, text, foldings);
            if (language is LanguageId.TypeScriptReact or LanguageId.JavaScriptReact)
            {
                CollectTagFoldings(document, text, foldings);
            }
        }

        foldings.Sort((a, b) => a.StartOffset.CompareTo(b.StartOffset));
        return DeduplicateByStartLine(document, foldings);
    }

    private static void CollectBraceAndCommentFoldings(TextDocument document, string text, List<NewFolding> foldings)
    {
        var braceStack = new Stack<int>();
        var regionStack = new Stack<(int Offset, string Name)>();
        var len = text.Length;

        var inSingleQuote = false;
        var inDoubleQuote = false;
        var inTemplateString = false;
        var inLineComment = false;
        var blockCommentStart = -1;

        for (var i = 0; i < len; i++)
        {
            var c = text[i];
            var next = i + 1 < len ? text[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n')
                {
                    inLineComment = false;
                }
                continue;
            }

            if (blockCommentStart >= 0)
            {
                if (c == '*' && next == '/')
                {
                    var endOffset = i + 2;
                    if (IsMultiLine(document, blockCommentStart, endOffset))
                    {
                        foldings.Add(new NewFolding(blockCommentStart, endOffset) { Name = "/* ... */" });
                    }
                    blockCommentStart = -1;
                    i++;
                }
                continue;
            }

            if (inDoubleQuote)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inDoubleQuote = false;
                continue;
            }

            if (inSingleQuote)
            {
                if (c == '\\') { i++; continue; }
                if (c == '\'') inSingleQuote = false;
                continue;
            }

            if (inTemplateString)
            {
                if (c == '\\') { i++; continue; }
                if (c == '`') inTemplateString = false;
                continue;
            }

            // Detect #region / #endregion (C#)
            if (c == '#' && (i == 0 || text[i - 1] is '\n' or ' ' or '\t'))
            {
                var lineEnd = text.IndexOf('\n', i);
                var rawLine = (lineEnd >= 0 ? text[i..lineEnd] : text[i..]).Trim();
                if (rawLine.StartsWith("#region", StringComparison.OrdinalIgnoreCase))
                {
                    var label = rawLine.Length > 7 ? rawLine[7..].Trim() : "#region";
                    regionStack.Push((i, string.IsNullOrEmpty(label) ? "#region ..." : label));
                }
                else if (rawLine.StartsWith("#endregion", StringComparison.OrdinalIgnoreCase) && regionStack.Count > 0)
                {
                    var (start, name) = regionStack.Pop();
                    var end = lineEnd >= 0 ? lineEnd : len;
                    if (IsMultiLine(document, start, end))
                    {
                        foldings.Add(new NewFolding(start, end) { Name = name });
                    }
                }
            }

            if (c == '/' && next == '/')
            {
                inLineComment = true;
                i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                blockCommentStart = i;
                i++;
                continue;
            }

            if (c == '"') { inDoubleQuote = true; continue; }
            if (c == '\'') { inSingleQuote = true; continue; }
            if (c == '`') { inTemplateString = true; continue; }

            if (c == '{')
            {
                braceStack.Push(i);
            }
            else if (c == '}' && braceStack.Count > 0)
            {
                var startOffset = braceStack.Pop();
                var endOffset = i + 1;
                if (IsMultiLine(document, startOffset, endOffset))
                {
                    foldings.Add(new NewFolding(startOffset, endOffset) { Name = "{ ... }" });
                }
            }
        }
    }

    private static void CollectTagFoldings(TextDocument document, string text, List<NewFolding> foldings)
    {
        var stack = new Stack<(string TagName, int StartOffset)>();

        foreach (Match match in TagRegex().Matches(text))
        {
            var isClosing = match.Groups[1].Value == "/";
            var tagName = match.Groups[2].Value;
            var attrs = match.Groups[3].Value;

            // Ignore self-closing tags and HTML void tags
            if (!isClosing && (attrs.TrimEnd().EndsWith('/') || VoidHtmlTags.Contains(tagName)))
            {
                continue;
            }

            if (!isClosing)
            {
                stack.Push((tagName, match.Index));
            }
            else
            {
                while (stack.Count > 0)
                {
                    var (openTag, startOffset) = stack.Pop();
                    if (openTag.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                    {
                        var endOffset = match.Index + match.Length;
                        if (IsMultiLine(document, startOffset, endOffset))
                        {
                            foldings.Add(new NewFolding(startOffset, endOffset) { Name = $"<{openTag}>...</{openTag}>" });
                        }
                        break;
                    }
                }
            }
        }
    }

    private static bool IsMultiLine(TextDocument document, int startOffset, int endOffset)
    {
        if (startOffset < 0 || endOffset > document.TextLength || startOffset >= endOffset)
        {
            return false;
        }

        return document.GetLineByOffset(startOffset).LineNumber < document.GetLineByOffset(endOffset).LineNumber;
    }

    private static List<NewFolding> DeduplicateByStartLine(TextDocument document, List<NewFolding> sorted)
    {
        var seenStartLines = new HashSet<int>();
        var result = new List<NewFolding>(sorted.Count);

        foreach (var folding in sorted)
        {
            var startLine = document.GetLineByOffset(folding.StartOffset).LineNumber;
            if (seenStartLines.Add(startLine))
            {
                result.Add(folding);
            }
        }

        return result;
    }
}

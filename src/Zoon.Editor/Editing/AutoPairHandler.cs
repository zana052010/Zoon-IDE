using System.Text.RegularExpressions;
using Avalonia.Input;
using AvaloniaEdit;
using Zoon.Sdk.Models;

namespace Zoon.Editor.Editing;

/// <summary>
/// Интеллектуальная автоподстановка скобок, кавычек, HTML/JSX/XML тегов и отступов при нажатии Enter.
/// </summary>
public static partial class AutoPairHandler
{
    private static readonly Dictionary<char, char> Pairs = new()
    {
        ['('] = ')',
        ['{'] = '}',
        ['['] = ']',
        ['"'] = '"',
        ['\''] = '\'',
        ['`'] = '`'
    };

    private static readonly HashSet<string> VoidHtmlTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr"
    };

    [GeneratedRegex(@"<([A-Za-z][A-Za-z0-9_:\.\-]*)(?:\s+[^<>]*)?>$", RegexOptions.Compiled)]
    private static partial Regex OpenTagTailRegex();

    public static bool TryComputeAutoClosingTag(string textBeforeCaret, LanguageId language, out string closingTag)
    {
        closingTag = string.Empty;
        if (language is not (LanguageId.Html or LanguageId.Xml or LanguageId.Axaml
            or LanguageId.TypeScriptReact or LanguageId.JavaScriptReact))
        {
            return false;
        }

        if (string.IsNullOrEmpty(textBeforeCaret) || !textBeforeCaret.EndsWith('>') || textBeforeCaret.EndsWith("/>", StringComparison.Ordinal))
        {
            return false;
        }

        // Skip arrow functions "=>"
        if (textBeforeCaret.EndsWith("=>", StringComparison.Ordinal))
        {
            return false;
        }

        var match = OpenTagTailRegex().Match(textBeforeCaret);
        if (!match.Success)
        {
            return false;
        }

        var tagName = match.Groups[1].Value;
        if (VoidHtmlTags.Contains(tagName))
        {
            return false;
        }

        closingTag = $"</{tagName}>";
        return true;
    }

    public static bool TryGetClosingPair(char entered, char? nextChar, out char closing)
    {
        closing = '\0';
        if (!Pairs.TryGetValue(entered, out var pair))
        {
            return false;
        }

        // Avoid doubling quotes right before an alphanumeric identifier
        if (entered is '"' or '\'' or '`' && nextChar.HasValue && char.IsLetterOrDigit(nextChar.Value))
        {
            return false;
        }

        closing = pair;
        return true;
    }

    public static void HandleTextEntered(TextEditor editor, string enteredText, LanguageId language)
    {
        if (string.IsNullOrEmpty(enteredText) || enteredText.Length != 1)
        {
            return;
        }

        var ch = enteredText[0];
        var doc = editor.Document;
        var offset = editor.CaretOffset;

        if (ch == '>')
        {
            var lookback = Math.Min(offset, 160);
            var slice = doc.GetText(offset - lookback, lookback);
            if (TryComputeAutoClosingTag(slice, language, out var closingTag))
            {
                doc.Insert(offset, closingTag);
                editor.CaretOffset = offset;
            }
            return;
        }

        // Skip over already-inserted closing quote/bracket
        if (ch is ')' or '}' or ']' or '"' or '\'' or '`')
        {
            if (offset < doc.TextLength && doc.GetCharAt(offset) == ch && offset >= 2)
            {
                var prevChar = doc.GetCharAt(offset - 2);
                if (ch is ')' or '}' or ']' || prevChar == ch || ch is '"' or '\'' or '`')
                {
                    if (ch is ')' or '}' or ']' && doc.GetCharAt(offset) == ch)
                    {
                        doc.Remove(offset, 1);
                        return;
                    }
                }
            }
        }

        char? nextChar = offset < doc.TextLength ? doc.GetCharAt(offset) : null;
        if (TryGetClosingPair(ch, nextChar, out var closing))
        {
            doc.Insert(offset, closing.ToString());
            editor.CaretOffset = offset;
        }
    }

    public static bool HandleKeyDown(TextEditor editor, KeyEventArgs e)
    {
        var doc = editor.Document;
        var offset = editor.CaretOffset;

        // Backspace between an empty auto-pair: () {} [] "" '' ``
        if (e.Key == Key.Back && editor.SelectionLength == 0 && offset > 0 && offset < doc.TextLength)
        {
            var prev = doc.GetCharAt(offset - 1);
            var next = doc.GetCharAt(offset);
            if (Pairs.TryGetValue(prev, out var expectedClose) && expectedClose == next)
            {
                doc.Remove(offset - 1, 2);
                e.Handled = true;
                return true;
            }
        }

        // Smart Enter inside { | } -> expands to 3 properly indented lines
        if (e.Key == Key.Enter && editor.SelectionLength == 0 && offset > 0 && offset < doc.TextLength)
        {
            var prev = doc.GetCharAt(offset - 1);
            var next = doc.GetCharAt(offset);
            if (prev == '{' && next == '}')
            {
                var line = doc.GetLineByOffset(offset);
                var lineText = doc.GetText(line.Offset, line.Length);
                var baseIndent = GetLeadingWhitespace(lineText);
                var indentUnit = editor.Options.ConvertTabsToSpaces
                    ? new string(' ', editor.Options.IndentationSize)
                    : "\t";

                var innerIndent = baseIndent + indentUnit;
                var insertion = $"\n{innerIndent}\n{baseIndent}";
                doc.Insert(offset, insertion);
                editor.CaretOffset = offset + 1 + innerIndent.Length;
                e.Handled = true;
                return true;
            }
        }

        return false;
    }

    private static string GetLeadingWhitespace(string line)
    {
        var count = 0;
        while (count < line.Length && (line[count] == ' ' || line[count] == '\t'))
        {
            count++;
        }

        return line[..count];
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace Zoon.WebStudio.Emmet;

/// <summary>
/// Полноценный движок Emmet для HTML, JSX и TSX:
/// поддерживает ! / html:5, теги, #id, .class, [attr=val], {Text $}, повторители *N,
/// вложенность > и соседей +, а также автоматический className для TSX/JSX.
/// </summary>
public static partial class EmmetExpander
{
    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };

    [GeneratedRegex(@"^[a-zA-Z!][a-zA-Z0-9:\-]*([.#\[\]{}>+*^$=""'\w\s/\-]*)$", RegexOptions.Compiled)]
    private static partial Regex ValidAbbreviationRegex();

    public static string? TryExpand(string abbreviation, bool useJsxClassName = false)
    {
        if (string.IsNullOrWhiteSpace(abbreviation))
        {
            return null;
        }

        var expr = abbreviation.Trim();
        if (expr is "!" or "html:5")
        {
            return """
                <!DOCTYPE html>
                <html lang="en">
                <head>
                  <meta charset="UTF-8" />
                  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                  <title>Zoon Web App</title>
                </head>
                <body>
                  
                </body>
                </html>
                """;
        }

        // Require at least one Emmet operator or known HTML tag so normal Tab indentation isn't hijacked
        var hasOperator = expr.IndexOfAny(['.', '#', '>', '+', '*', '[', '{']) >= 0;
        if (!hasOperator || !ValidAbbreviationRegex().IsMatch(expr))
        {
            return null;
        }

        try
        {
            var siblings = SplitTopLevel(expr, '+');
            var sb = new StringBuilder();
            for (var i = 0; i < siblings.Count; i++)
            {
                var rendered = ExpandChain(siblings[i], useJsxClassName, indentLevel: 0, itemNumber: 1);
                if (string.IsNullOrEmpty(rendered)) return null;
                sb.Append(rendered);
                if (i < siblings.Count - 1) sb.AppendLine();
            }

            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static string ExpandChain(string chain, bool useJsx, int indentLevel, int itemNumber)
    {
        var parts = SplitTopLevel(chain, '>');
        return RenderNested(parts, 0, useJsx, indentLevel, itemNumber);
    }

    private static string RenderNested(List<string> parts, int index, bool useJsx, int indentLevel, int itemNumber)
    {
        var token = ParseNode(parts[index]);
        if (token is null) return string.Empty;

        var indent = new string(' ', indentLevel * 2);
        var sb = new StringBuilder();

        for (var n = 1; n <= token.RepeatCount; n++)
        {
            var effectiveNum = token.RepeatCount > 1 ? n : itemNumber;
            var openTag = BuildOpenTag(token, useJsx, effectiveNum);

            if (VoidTags.Contains(token.Tag))
            {
                sb.Append(indent).Append(openTag);
            }
            else if (index + 1 < parts.Count)
            {
                sb.Append(indent).Append(openTag).AppendLine();
                if (!string.IsNullOrEmpty(token.Text))
                {
                    sb.Append(indent).Append("  ").Append(ReplaceNumbering(token.Text, effectiveNum)).AppendLine();
                }

                // Child segment may itself contain '+' siblings
                var childSiblings = SplitTopLevel(parts[index + 1], '+');
                if (childSiblings.Count > 1)
                {
                    for (var s = 0; s < childSiblings.Count; s++)
                    {
                        var subChain = index + 2 < parts.Count && s == childSiblings.Count - 1
                            ? new List<string> { childSiblings[s] }.Concat(parts.Skip(index + 2)).ToList()
                            : [childSiblings[s]];
                        sb.Append(RenderNested(subChain, 0, useJsx, indentLevel + 1, effectiveNum));
                        if (s < childSiblings.Count - 1) sb.AppendLine();
                    }
                    sb.AppendLine();
                }
                else
                {
                    sb.AppendLine(RenderNested(parts, index + 1, useJsx, indentLevel + 1, effectiveNum));
                }

                sb.Append(indent).Append("</").Append(token.Tag).Append('>');
            }
            else
            {
                var innerText = string.IsNullOrEmpty(token.Text) ? string.Empty : ReplaceNumbering(token.Text, effectiveNum);
                sb.Append(indent).Append(openTag).Append(innerText).Append("</").Append(token.Tag).Append('>');
            }

            if (n < token.RepeatCount)
            {
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static string BuildOpenTag(EmmetNode node, bool useJsx, int itemNum)
    {
        var sb = new StringBuilder();
        sb.Append('<').Append(node.Tag);

        if (!string.IsNullOrEmpty(node.Id))
        {
            sb.Append(" id=\"").Append(ReplaceNumbering(node.Id, itemNum)).Append('"');
        }

        if (node.Classes.Count > 0)
        {
            var classAttr = useJsx ? "className" : "class";
            var joined = string.Join(' ', node.Classes.Select(c => ReplaceNumbering(c, itemNum)));
            sb.Append(' ').Append(classAttr).Append("=\"").Append(joined).Append('"');
        }

        foreach (var (k, v) in node.Attributes)
        {
            sb.Append(' ').Append(k).Append("=\"").Append(ReplaceNumbering(v, itemNum)).Append('"');
        }

        sb.Append(VoidTags.Contains(node.Tag) ? " />" : ">");
        return sb.ToString();
    }

    private static EmmetNode? ParseNode(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return null;

        // Extract {text} first so both li.item*3{Row $} and li.item{Row $}*3 work seamlessly
        string? text = null;
        var braceStart = segment.IndexOf('{');
        if (braceStart >= 0)
        {
            var braceEnd = segment.IndexOf('}', braceStart);
            if (braceEnd > braceStart)
            {
                text = segment[(braceStart + 1)..braceEnd];
                segment = segment[..braceStart] + segment[(braceEnd + 1)..];
            }
        }

        var repeat = 1;
        var starIdx = FindOutsideBrackets(segment, '*');
        if (starIdx > 0 && int.TryParse(segment[(starIdx + 1)..], out var parsedCount))
        {
            repeat = Math.Clamp(parsedCount, 1, 50);
            segment = segment[..starIdx];
        }

        var attrs = new List<(string Key, string Value)>();
        var bracketStart = segment.IndexOf('[');
        if (bracketStart >= 0)
        {
            var bracketEnd = segment.IndexOf(']', bracketStart);
            if (bracketEnd > bracketStart)
            {
                var attrText = segment[(bracketStart + 1)..bracketEnd];
                foreach (var pair in attrText.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0)
                    {
                        var val = pair[(eq + 1)..].Trim('"', '\'');
                        attrs.Add((pair[..eq], val));
                    }
                    else
                    {
                        attrs.Add((pair, string.Empty));
                    }
                }
                segment = segment[..bracketStart] + segment[(bracketEnd + 1)..];
            }
        }

        var tag = string.Empty;
        string? id = null;
        var classes = new List<string>();

        var i = 0;
        while (i < segment.Length && segment[i] is not ('.' or '#'))
        {
            i++;
        }

        tag = i > 0 ? segment[..i] : "div";

        while (i < segment.Length)
        {
            var sigil = segment[i++];
            var start = i;
            while (i < segment.Length && segment[i] is not ('.' or '#')) i++;
            var val = segment[start..i];
            if (string.IsNullOrEmpty(val)) continue;
            if (sigil == '#') id = val;
            else if (sigil == '.') classes.Add(val);
        }

        return new EmmetNode(tag, id, classes, attrs, text, repeat);
    }

    private static List<string> SplitTopLevel(string expr, char sep)
    {
        var list = new List<string>();
        var depthBracket = 0;
        var depthBrace = 0;
        var start = 0;

        for (var i = 0; i < expr.Length; i++)
        {
            var c = expr[i];
            if (c == '[') depthBracket++;
            else if (c == ']') depthBracket = Math.Max(0, depthBracket - 1);
            else if (c == '{') depthBrace++;
            else if (c == '}') depthBrace = Math.Max(0, depthBrace - 1);
            else if (c == sep && depthBracket == 0 && depthBrace == 0)
            {
                list.Add(expr[start..i]);
                start = i + 1;
            }
        }

        list.Add(expr[start..]);
        return list;
    }

    private static int FindOutsideBrackets(string text, char target)
    {
        var depthBracket = 0;
        var depthBrace = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '[') depthBracket++;
            else if (c == ']') depthBracket = Math.Max(0, depthBracket - 1);
            else if (c == '{') depthBrace++;
            else if (c == '}') depthBrace = Math.Max(0, depthBrace - 1);
            else if (c == target && depthBracket == 0 && depthBrace == 0) return i;
        }
        return -1;
    }

    private static string ReplaceNumbering(string value, int num) =>
        value.Replace("$", num.ToString(), StringComparison.Ordinal);

    private sealed record EmmetNode(
        string Tag,
        string? Id,
        List<string> Classes,
        List<(string Key, string Value)> Attributes,
        string? Text,
        int RepeatCount);
}

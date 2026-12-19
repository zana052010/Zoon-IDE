using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace Zoon.Editor.Search;

public sealed record SearchOptions(
    bool MatchCase = false,
    bool WholeWord = false,
    bool UseRegex = false);

public sealed record SearchMatch(
    int StartOffset,
    int Length,
    int LineNumber,
    int Column);

public sealed record SearchResultSet(
    IReadOnlyList<SearchMatch> Matches,
    string? ErrorMessage = null);

/// <summary>
/// Полноценный движок поиска и замены по файлу (поддержка Match Case, Whole Word, Regex).
/// </summary>
public static class DocumentSearchEngine
{
    public static SearchResultSet FindAll(string text, string query, SearchOptions options)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query))
        {
            return new SearchResultSet([]);
        }

        var pattern = options.UseRegex ? query : Regex.Escape(query);
        if (options.WholeWord)
        {
            pattern = $@"\b(?:{pattern})\b";
        }

        var regexOptions = RegexOptions.Multiline;
        if (!options.MatchCase)
        {
            regexOptions |= RegexOptions.IgnoreCase;
        }

        Regex regex;
        try
        {
            regex = new Regex(pattern, regexOptions, TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException ex)
        {
            return new SearchResultSet([], $"Некорректный Regex: {ex.Message}");
        }

        var lineStarts = ComputeLineStarts(text);
        var matches = new List<SearchMatch>();

        try
        {
            foreach (Match m in regex.Matches(text))
            {
                if (m.Length == 0)
                {
                    continue;
                }

                var (line, col) = OffsetToLineColumn(lineStarts, m.Index);
                matches.Add(new SearchMatch(m.Index, m.Length, line, col));

                if (matches.Count >= 5000)
                {
                    break;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new SearchResultSet(matches, "Превышено время поиска по Regex");
        }

        return new SearchResultSet(matches);
    }

    public static string ReplaceSingle(string text, SearchMatch match, string replacement, SearchOptions options)
    {
        if (match.StartOffset < 0 || match.StartOffset + match.Length > text.Length)
        {
            return text;
        }

        var actualReplacement = replacement;
        if (options.UseRegex)
        {
            // Keep literal replacement if single match slice is directly replaced
            actualReplacement = replacement;
        }

        return string.Concat(
            text.AsSpan(0, match.StartOffset),
            actualReplacement,
            text.AsSpan(match.StartOffset + match.Length));
    }

    public static (string NewText, int ReplacedCount, string? Error) ReplaceAll(
        string text,
        string query,
        string replacement,
        SearchOptions options)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query))
        {
            return (text, 0, null);
        }

        var pattern = options.UseRegex ? query : Regex.Escape(query);
        if (options.WholeWord)
        {
            pattern = $@"\b(?:{pattern})\b";
        }

        var regexOptions = RegexOptions.Multiline;
        if (!options.MatchCase)
        {
            regexOptions |= RegexOptions.IgnoreCase;
        }

        try
        {
            var regex = new Regex(pattern, regexOptions, TimeSpan.FromMilliseconds(400));
            var count = 0;
            var replaced = regex.Replace(text, m =>
            {
                if (m.Length == 0)
                {
                    return m.Value;
                }
                count++;
                return options.UseRegex ? m.Result(replacement) : replacement;
            });

            return (replaced, count, null);
        }
        catch (ArgumentException ex)
        {
            return (text, 0, $"Некорректный Regex: {ex.Message}");
        }
        catch (RegexMatchTimeoutException)
        {
            return (text, 0, "Превышено время замены по Regex");
        }
    }

    private static List<int> ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }
        return starts;
    }

    private static (int Line, int Column) OffsetToLineColumn(List<int> lineStarts, int offset)
    {
        var idx = lineStarts.BinarySearch(offset);
        if (idx < 0)
        {
            idx = ~idx - 1;
        }
        idx = Math.Max(0, idx);
        return (idx + 1, offset - lineStarts[idx] + 1);
    }
}

/// <summary>
/// Монохромная стеклянная подсветка всех найденных совпадений и активного совпадения в AvaloniaEdit.
/// </summary>
public sealed class SearchMatchHighlightRenderer : IBackgroundRenderer
{
    private static readonly IBrush MatchFill = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
    private static readonly IPen MatchBorder = new Pen(new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)), 1);

    private static readonly IBrush ActiveMatchFill = new SolidColorBrush(Color.FromArgb(62, 255, 255, 255));
    private static readonly IPen ActiveMatchBorder = new Pen(new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)), 1);

    private readonly TextView _textView;
    private IReadOnlyList<SearchMatch> _matches = [];
    private int _activeIndex = -1;

    public KnownLayer Layer => KnownLayer.Selection;

    public SearchMatchHighlightRenderer(TextView textView)
    {
        _textView = textView;
    }

    public void UpdateMatches(IReadOnlyList<SearchMatch> matches, int activeIndex)
    {
        _matches = matches;
        _activeIndex = activeIndex;
        _textView.InvalidateLayer(Layer);
    }

    public void Clear()
    {
        if (_matches.Count == 0 && _activeIndex == -1)
        {
            return;
        }

        _matches = [];
        _activeIndex = -1;
        _textView.InvalidateLayer(Layer);
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_matches.Count == 0 || textView.Document is null || !textView.VisualLinesValid)
        {
            return;
        }

        var visibleLines = textView.VisualLines;
        if (visibleLines.Count == 0)
        {
            return;
        }

        var viewStart = visibleLines[0].FirstDocumentLine.Offset;
        var viewEnd = visibleLines[^1].LastDocumentLine.EndOffset;

        for (var i = 0; i < _matches.Count; i++)
        {
            var match = _matches[i];
            if (match.StartOffset + match.Length < viewStart) continue;
            if (match.StartOffset > viewEnd) break;

            var isActive = i == _activeIndex;
            var segment = new TextSegment { StartOffset = match.StartOffset, Length = match.Length };
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
            {
                var box = new Rect(rect.X, rect.Y + 1, Math.Max(rect.Width, 4), Math.Max(rect.Height - 2, 12));
                drawingContext.DrawRectangle(
                    isActive ? ActiveMatchFill : MatchFill,
                    isActive ? ActiveMatchBorder : MatchBorder,
                    new RoundedRect(box, 3));
            }
        }
    }
}

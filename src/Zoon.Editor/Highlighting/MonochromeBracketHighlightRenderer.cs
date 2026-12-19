using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace Zoon.Editor.Highlighting;

/// <summary>
/// Деликатная серебристо-белая подсветка парных скобок () / {} / [] вокруг курсора в стиле Dark Monochrome Liquid Glass.
/// </summary>
public sealed class MonochromeBracketHighlightRenderer : IBackgroundRenderer
{
    private static readonly IBrush BracketFill = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255));
    private static readonly IPen BracketBorder = new Pen(new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)), 1);

    private readonly TextView _textView;
    private int _openOffset = -1;
    private int _closeOffset = -1;

    public KnownLayer Layer => KnownLayer.Selection;

    public MonochromeBracketHighlightRenderer(TextView textView)
    {
        _textView = textView;
    }

    public void UpdateCaretOffset(TextDocument? document, int caretOffset)
    {
        var prevOpen = _openOffset;
        var prevClose = _closeOffset;
        _openOffset = -1;
        _closeOffset = -1;

        if (document is not null && document.TextLength > 0)
        {
            TryFindBracketPair(document, caretOffset, out _openOffset, out _closeOffset);
        }

        if (prevOpen != _openOffset || prevClose != _closeOffset)
        {
            _textView.InvalidateLayer(Layer);
        }
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (_openOffset < 0 || _closeOffset < 0 || textView.Document is null)
        {
            return;
        }

        DrawSingleCharHighlight(textView, drawingContext, _openOffset);
        DrawSingleCharHighlight(textView, drawingContext, _closeOffset);
    }

    private static void DrawSingleCharHighlight(TextView textView, DrawingContext context, int offset)
    {
        if (offset < 0 || offset >= textView.Document.TextLength)
        {
            return;
        }

        var segment = new TextSegment { StartOffset = offset, Length = 1 };
        foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
        {
            var inflated = new Rect(rect.X - 0.5, rect.Y + 1, Math.Max(rect.Width + 1, 6), Math.Max(rect.Height - 2, 12));
            context.DrawRectangle(BracketFill, BracketBorder, new RoundedRect(inflated, 3));
        }
    }

    private static void TryFindBracketPair(TextDocument doc, int caret, out int openOffset, out int closeOffset)
    {
        openOffset = -1;
        closeOffset = -1;

        var candidates = new[] { caret, caret - 1 };
        foreach (var pos in candidates)
        {
            if (pos < 0 || pos >= doc.TextLength)
            {
                continue;
            }

            var ch = doc.GetCharAt(pos);
            if (ch is '(' or '{' or '[')
            {
                var target = ch switch { '(' => ')', '{' => '}', _ => ']' };
                var match = ScanForward(doc, pos, ch, target, maxDistance: 4000);
                if (match >= 0)
                {
                    openOffset = pos;
                    closeOffset = match;
                    return;
                }
            }
            else if (ch is ')' or '}' or ']')
            {
                var target = ch switch { ')' => '(', '}' => '{', _ => '[' };
                var match = ScanBackward(doc, pos, ch, target, maxDistance: 4000);
                if (match >= 0)
                {
                    openOffset = match;
                    closeOffset = pos;
                    return;
                }
            }
        }
    }

    private static int ScanForward(TextDocument doc, int start, char open, char close, int maxDistance)
    {
        var depth = 0;
        var limit = Math.Min(doc.TextLength, start + maxDistance);
        for (var i = start; i < limit; i++)
        {
            var c = doc.GetCharAt(i);
            if (c == open) depth++;
            else if (c == close)
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static int ScanBackward(TextDocument doc, int start, char close, char open, int maxDistance)
    {
        var depth = 0;
        var limit = Math.Max(0, start - maxDistance);
        for (var i = start; i >= limit; i--)
        {
            var c = doc.GetCharAt(i);
            if (c == close) depth++;
            else if (c == open)
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }
}

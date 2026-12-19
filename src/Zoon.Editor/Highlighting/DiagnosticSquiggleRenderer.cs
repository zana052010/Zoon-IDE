using Avalonia;
using Avalonia.Media;
using AvaloniaEdit.Rendering;
using Zoon.Sdk.Models;

namespace Zoon.Editor.Highlighting;

/// <summary>
/// Монохромные волнистые подчёркивания (Diagnostic Squiggles) для ошибок и предупреждений
/// в стиле Dark Monochrome Liquid Glass.
/// </summary>
public sealed class DiagnosticSquiggleRenderer(TextView textView) : IBackgroundRenderer
{
    private static readonly IPen ErrorPen = new Pen(new SolidColorBrush(Color.FromArgb(225, 245, 245, 245)), 1.25);
    private static readonly IPen WarningPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 195, 195, 195)), 1.0, DashStyle.Dash);

    private IReadOnlyList<DiagnosticItem> _diagnostics = [];

    public KnownLayer Layer => KnownLayer.Selection;

    public void UpdateDiagnostics(IReadOnlyList<DiagnosticItem> diagnostics)
    {
        _diagnostics = diagnostics;
        textView.InvalidateLayer(Layer);
    }

    public void Clear()
    {
        if (_diagnostics.Count == 0) return;
        _diagnostics = [];
        textView.InvalidateLayer(Layer);
    }

    public void Draw(TextView view, DrawingContext drawingContext)
    {
        if (_diagnostics.Count == 0 || view.Document is null || !view.VisualLinesValid)
        {
            return;
        }

        var doc = view.Document;
        foreach (var diag in _diagnostics)
        {
            if (diag.Line < 1 || diag.Line > doc.LineCount) continue;

            var docLine = doc.GetLineByNumber(diag.Line);
            if (docLine.Length == 0) continue;

            var startCol = Math.Clamp(diag.Column - 1, 0, Math.Max(0, docLine.Length - 1));
            var startOffset = docLine.Offset + startCol;

            // Span at least the token under column (or up to 12 chars)
            var endOffset = startOffset;
            while (endOffset < docLine.EndOffset && (char.IsLetterOrDigit(doc.GetCharAt(endOffset)) || doc.GetCharAt(endOffset) == '_'))
            {
                endOffset++;
            }
            if (endOffset == startOffset)
            {
                endOffset = Math.Min(docLine.EndOffset, startOffset + 4);
            }

            var segment = new DiagnosticSegment(startOffset, Math.Max(1, endOffset - startOffset));
            var pen = diag.Severity == DiagnosticSeverity.Error ? ErrorPen : WarningPen;

            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, segment))
            {
                DrawWave(drawingContext, pen, rect.Left, rect.Right, rect.Bottom - 1.5);
            }
        }
    }

    private static void DrawWave(DrawingContext ctx, IPen pen, double x1, double x2, double y)
    {
        const double step = 3.0;
        const double amp = 1.6;

        var geom = new StreamGeometry();
        using (var g = geom.Open())
        {
            g.BeginFigure(new Point(x1, y), isFilled: false);
            var up = true;
            for (var x = x1 + step; x <= x2 + step; x += step)
            {
                var clampedX = Math.Min(x, x2);
                g.LineTo(new Point(clampedX, up ? y - amp : y + amp));
                up = !up;
                if (clampedX >= x2) break;
            }
            g.EndFigure(false);
        }

        ctx.DrawGeometry(null, pen, geom);
    }

    private sealed class DiagnosticSegment(int offset, int length) : AvaloniaEdit.Document.ISegment
    {
        public int Offset { get; } = offset;
        public int Length { get; } = length;
        public int EndOffset => Offset + Length;
    }
}

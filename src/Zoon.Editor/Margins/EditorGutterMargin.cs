using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace Zoon.Editor.Margins;

public enum EditorGutterDiffKind
{
    None = 0,
    Added = 1,
    Modified = 2,
    Deleted = 3
}

/// <summary>
/// Интерактивное поле редактора (Gutter Margin) в стиле Dark Monochrome Liquid Glass:
/// кликабельные точки останова (Breakpoints), активная строка отладчика (DAP) и Git Gutter Diff индикаторы.
/// </summary>
public sealed class EditorGutterMargin : AbstractMargin
{
    private static readonly IBrush BreakpointBrush = new SolidColorBrush(Color.FromArgb(245, 240, 240, 240));
    private static readonly IBrush BreakpointHaloBrush = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255));
    private static readonly IBrush DebugLineArrowBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
    private static readonly IBrush DiffAddedBrush = new SolidColorBrush(Color.FromArgb(215, 235, 235, 235));
    private static readonly IBrush DiffModifiedBrush = new SolidColorBrush(Color.FromArgb(145, 175, 175, 175));
    private static readonly IBrush DiffDeletedBrush = new SolidColorBrush(Color.FromArgb(115, 120, 120, 120));

    private HashSet<int> _breakpoints = [];
    private Dictionary<int, EditorGutterDiffKind> _diffLines = [];
    private int? _activeDebugLine;

    public event Action<int>? BreakpointToggled;

    public EditorGutterMargin()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public void SetBreakpoints(IEnumerable<int> lines)
    {
        _breakpoints = [.. lines];
        InvalidateVisual();
    }

    public void SetGutterDiff(IReadOnlyDictionary<int, EditorGutterDiffKind> diffLines)
    {
        _diffLines = new Dictionary<int, EditorGutterDiffKind>(diffLines);
        InvalidateVisual();
    }

    public void SetActiveDebugLine(int? line)
    {
        _activeDebugLine = line;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(18, 0);

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
        {
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
            oldTextView.ScrollOffsetChanged -= OnScrollOffsetChanged;
        }

        base.OnTextViewChanged(oldTextView, newTextView);

        if (newTextView is not null)
        {
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
            newTextView.ScrollOffsetChanged += OnScrollOffsetChanged;
        }
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();
    private void OnScrollOffsetChanged(object? sender, EventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        var tv = TextView;
        if (tv is null || !tv.VisualLinesValid)
        {
            return;
        }

        foreach (var visualLine in tv.VisualLines)
        {
            var lineNumber = visualLine.FirstDocumentLine.LineNumber;
            var y = visualLine.VisualTop - tv.VerticalOffset;
            var h = visualLine.Height;

            // 1. Git Gutter Diff bar on the right edge of the margin
            if (_diffLines.TryGetValue(lineNumber, out var kind) && kind != EditorGutterDiffKind.None)
            {
                if (kind == EditorGutterDiffKind.Deleted)
                {
                    context.FillRectangle(DiffDeletedBrush, new Rect(13.5, y + h - 3, 4.0, 2.5));
                }
                else
                {
                    var brush = kind == EditorGutterDiffKind.Added ? DiffAddedBrush : DiffModifiedBrush;
                    context.FillRectangle(brush, new Rect(14.5, y + 1.5, 2.5, Math.Max(4, h - 3)));
                }
            }

            // 2. Breakpoint monochrome dot
            if (_breakpoints.Contains(lineNumber))
            {
                var center = new Point(7.5, y + h / 2.0);
                context.DrawEllipse(BreakpointHaloBrush, null, center, 6.2, 6.2);
                context.DrawEllipse(BreakpointBrush, null, center, 3.6, 3.6);
            }

            // 3. Active Debugger Execution Pointer
            if (_activeDebugLine == lineNumber)
            {
                var midY = y + h / 2.0;
                var arrow = new StreamGeometry();
                using (var g = arrow.Open())
                {
                    g.BeginFigure(new Point(3.5, midY - 4.0), isFilled: true);
                    g.LineTo(new Point(11.5, midY));
                    g.LineTo(new Point(3.5, midY + 4.0));
                    g.EndFigure(true);
                }
                context.DrawGeometry(DebugLineArrowBrush, null, arrow);
            }
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var tv = TextView;
        if (tv is null || !tv.VisualLinesValid) return;

        var pt = e.GetPosition(this);
        var visualY = pt.Y + tv.VerticalOffset;
        var visualLine = tv.GetVisualLineFromVisualTop(visualY);
        if (visualLine is not null)
        {
            var lineNumber = visualLine.FirstDocumentLine.LineNumber;
            BreakpointToggled?.Invoke(lineNumber);
            e.Handled = true;
        }
    }
}

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace Zoon.UI.Controls;

/// <summary>
/// Интерактивная парящая полупрозрачная монохромная миникарта кода:
/// отображает текущую область просмотра и позволяет прокручивать редактор кликом или перетаскиванием.
/// </summary>
public sealed class CodeMinimapControl : Control
{
    public static readonly StyledProperty<string?> SourceTextProperty =
        AvaloniaProperty.Register<CodeMinimapControl, string?>(nameof(SourceText));

    public static readonly StyledProperty<double> ViewportStartRatioProperty =
        AvaloniaProperty.Register<CodeMinimapControl, double>(nameof(ViewportStartRatio), 0.0);

    public static readonly StyledProperty<double> ViewportHeightRatioProperty =
        AvaloniaProperty.Register<CodeMinimapControl, double>(nameof(ViewportHeightRatio), 0.38);

    public string? SourceText
    {
        get => GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public double ViewportStartRatio
    {
        get => GetValue(ViewportStartRatioProperty);
        set => SetValue(ViewportStartRatioProperty, Math.Clamp(value, 0.0, 1.0));
    }

    public double ViewportHeightRatio
    {
        get => GetValue(ViewportHeightRatioProperty);
        set => SetValue(ViewportHeightRatioProperty, Math.Clamp(value, 0.12, 1.0));
    }

    public event Action<double>? ScrollRequested;

    // 100% Pure Neutral Monochrome palette (R == G == B)
    private static readonly IBrush CardFill = new SolidColorBrush(Color.FromArgb(132, 14, 14, 14));
    private static readonly IPen CardBorder = new Pen(new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)), 1);
    private static readonly IBrush ViewportOverlay = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
    private static readonly IBrush ViewportOverlayHover = new SolidColorBrush(Color.FromArgb(38, 255, 255, 255));
    private static readonly IPen ViewportBorder = new Pen(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)), 1);

    private static readonly IBrush KeywordBrush = new SolidColorBrush(Color.FromArgb(165, 160, 160, 160));
    private static readonly IBrush StringBrush = new SolidColorBrush(Color.FromArgb(150, 188, 188, 188));
    private static readonly IBrush TypeBrush = new SolidColorBrush(Color.FromArgb(185, 226, 226, 226));
    private static readonly IBrush DefaultLineBrush = new SolidColorBrush(Color.FromArgb(125, 136, 136, 136));

    private bool _isDragging;
    private bool _isHovered;

    static CodeMinimapControl()
    {
        AffectsRender<CodeMinimapControl>(
            SourceTextProperty,
            ViewportStartRatioProperty,
            ViewportHeightRatioProperty);
    }

    public CodeMinimapControl()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _isHovered = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isHovered = false;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _isDragging = true;
            e.Pointer.Capture(this);
            EmitScrollForY(e.GetPosition(this).Y);
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_isDragging)
        {
            EmitScrollForY(e.GetPosition(this).Y);
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_isDragging)
        {
            _isDragging = false;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void EmitScrollForY(double y)
    {
        if (Bounds.Height <= 8)
        {
            return;
        }

        var ratio = Math.Clamp((y - 4.0) / (Bounds.Height - 8.0), 0.0, 1.0);
        ViewportStartRatio = ratio;
        ScrollRequested?.Invoke(ratio);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 4 || h <= 4)
        {
            return;
        }

        // Rounded smoky monochrome glass minimap card
        var cardRect = new RoundedRect(new Rect(0, 0, w, h), 10);
        context.DrawRectangle(CardFill, CardBorder, cardRect);

        // Dynamic viewport indicator box
        var innerH = Math.Max(8, h - 6);
        var sliderH = Math.Clamp(innerH * ViewportHeightRatio, 18.0, innerH);
        var maxTop = Math.Max(0, innerH - sliderH);
        var sliderTop = 3.0 + maxTop * Math.Clamp(ViewportStartRatio, 0.0, 1.0);

        context.DrawRectangle(
            _isHovered || _isDragging ? ViewportOverlayHover : ViewportOverlay,
            _isHovered || _isDragging ? ViewportBorder : null,
            new RoundedRect(new Rect(3, sliderTop, w - 6, sliderH), 7));

        var text = SourceText;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var lines = text.Split('\n');
        var maxLines = Math.Min(lines.Length, (int)((h - 14) / 3.4));
        var y = 8.0;

        for (var i = 0; i < maxLines; i++)
        {
            var raw = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(raw))
            {
                y += 3.4;
                continue;
            }

            var indent = 0;
            while (indent < raw.Length && raw[indent] == ' ')
            {
                indent++;
            }

            var trimmed = raw.TrimStart();
            var brush = PickBrush(trimmed);
            var startX = 7.0 + Math.Min(indent * 1.15, w * 0.35);
            var segLen = Math.Clamp(trimmed.Length * 1.18, 6.0, w - startX - 7.0);

            context.FillRectangle(brush, new Rect(startX, y, segLen, 1.65));
            y += 3.4;
        }
    }

    private static IBrush PickBrush(string trimmedLine)
    {
        if (trimmedLine.StartsWith("import", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("export", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("using ", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("#include", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("const ", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("return", StringComparison.Ordinal))
        {
            return KeywordBrush;
        }

        if (trimmedLine.Contains('"') || trimmedLine.Contains('\''))
        {
            return StringBrush;
        }

        if (trimmedLine.StartsWith('<') || trimmedLine.Contains("class ") || trimmedLine.Contains("function "))
        {
            return TypeBrush;
        }

        return DefaultLineBrush;
    }
}

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using SkiaSharp;
using Zoon.UI.Physics;
using Zoon.UI.Shaders;

namespace Zoon.UI.Controls;

public enum LiquidButtonVariant
{
    Subtle = 0,
    RaisedPill = 1,
    Recessed = 2,
    Circle = 3
}

/// <summary>
/// Кнопка с настоящим GPU-шейдером «Жидкое стекло» при наведении и нажатии:
/// - прогиб линзы точно в точке клика (u_pointer);
/// - затухающая капиллярная волна с призматической RGB-дисперсией;
/// - упругая физика сжатия и отдачи (SpringValue);
/// - 0% нагрузки на CPU в состоянии покоя.
/// </summary>
public class LiquidGlassButton : Button
{
    public static readonly StyledProperty<double> GlassCornerRadiusProperty =
        AvaloniaProperty.Register<LiquidGlassButton, double>(nameof(GlassCornerRadius), 12.0);

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<LiquidGlassButton, bool>(nameof(IsActive), false);

    public static readonly StyledProperty<LiquidButtonVariant> VariantProperty =
        AvaloniaProperty.Register<LiquidGlassButton, LiquidButtonVariant>(nameof(Variant), LiquidButtonVariant.Subtle);

    public static readonly StyledProperty<double> LiquidIntensityProperty =
        AvaloniaProperty.Register<LiquidGlassButton, double>(nameof(LiquidIntensity), 1.0);

    public double GlassCornerRadius
    {
        get => GetValue(GlassCornerRadiusProperty);
        set => SetValue(GlassCornerRadiusProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public LiquidButtonVariant Variant
    {
        get => GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    public double LiquidIntensity
    {
        get => GetValue(LiquidIntensityProperty);
        set => SetValue(LiquidIntensityProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(LiquidGlassButton);

    private readonly SpringValue _hoverSpring = new(0.0, stiffness: 260.0, damping: 24.0);
    private readonly SpringValue _pressSpring = new(0.0, stiffness: 420.0, damping: 22.0);
    private readonly SpringValue _activeSpring = new(0.0, stiffness: 220.0, damping: 24.0);
    private readonly SpringValue _scaleSpring = new(1.0, stiffness: 460.0, damping: 20.0);

    private readonly ScaleTransform _scaleTransform = new(1.0, 1.0);
    private readonly DispatcherTimer _animTimer;
    private readonly Stopwatch _clock = new();

    private Point _pointerLocal;
    private bool _hasPointer;
    private double _ripplePhase;
    private bool _rippleRunning;
    private double _lastTickSeconds;

    static LiquidGlassButton()
    {
        AffectsRender<LiquidGlassButton>(
            GlassCornerRadiusProperty,
            IsActiveProperty,
            VariantProperty,
            LiquidIntensityProperty);

        IsActiveProperty.Changed.AddClassHandler<LiquidGlassButton>((btn, _) => btn.OnActiveChanged());
    }

    public LiquidGlassButton()
    {
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        RenderTransformOrigin = RelativePoint.Center;
        RenderTransform = _scaleTransform;
        Cursor = new Cursor(StandardCursorType.Hand);

        _animTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnAnimationTick);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _activeSpring.Snap(IsActive ? 1.0 : 0.0);
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _animTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActiveChanged()
    {
        _activeSpring.Target = IsActive ? 1.0 : 0.0;
        EnsureAnimating();
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _pointerLocal = e.GetPosition(this);
        _hasPointer = true;
        _hoverSpring.Target = 1.0;
        EnsureAnimating();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointerLocal = e.GetPosition(this);
        _hasPointer = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverSpring.Target = 0.0;
        _pressSpring.Target = 0.0;
        _scaleSpring.Target = 1.0;
        EnsureAnimating();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        TriggerLiquidPress(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        ReleaseLiquidPress();
    }

    /// <summary>
    /// Запускает физику нажатия «жидкого стекла» в указанной локальной точке
    /// (также используется в автотестах и при программной активации с клавиатуры).
    /// </summary>
    public void TriggerLiquidPress(Point localPoint)
    {
        _pointerLocal = localPoint;
        _hasPointer = true;
        _pressSpring.Target = 1.0;
        _pressSpring.Impulse(4.5);
        _scaleSpring.Target = 0.958;
        _scaleSpring.Impulse(-0.35);

        _ripplePhase = 0.002;
        _rippleRunning = true;
        EnsureAnimating();
    }

    public void ReleaseLiquidPress()
    {
        _pressSpring.Target = 0.0;
        _scaleSpring.Target = 1.0;
        _scaleSpring.Impulse(0.45);
        EnsureAnimating();
    }

    private void EnsureAnimating()
    {
        if (!_animTimer.IsEnabled)
        {
            _clock.Restart();
            _lastTickSeconds = 0;
            _animTimer.Start();
        }

        InvalidateVisual();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _lastTickSeconds, 0.004, 0.04);
        _lastTickSeconds = now;

        _hoverSpring.Step(dt);
        _pressSpring.Step(dt);
        _activeSpring.Step(dt);
        var scale = Math.Clamp(_scaleSpring.Step(dt), 0.92, 1.04);
        _scaleTransform.ScaleX = scale;
        _scaleTransform.ScaleY = scale;

        if (_rippleRunning)
        {
            // Wave expands gracefully across ~520ms
            _ripplePhase += dt * 1.9;
            if (_ripplePhase >= 1.0)
            {
                _ripplePhase = 0.0;
                _rippleRunning = false;
            }
        }

        InvalidateVisual();

        if (!_rippleRunning &&
            _hoverSpring.IsSettled &&
            _pressSpring.IsSettled &&
            _activeSpring.IsSettled &&
            _scaleSpring.IsSettled)
        {
            _animTimer.Stop();
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width > 1 && bounds.Height > 1)
        {
            var pointer = _hasPointer
                ? _pointerLocal
                : new Point(bounds.Width * 0.5, bounds.Height * 0.4);

            var radius = Variant == LiquidButtonVariant.Circle
                ? Math.Min(bounds.Width, bounds.Height) * 0.5
                : Math.Min(GlassCornerRadius, Math.Min(bounds.Width, bounds.Height) * 0.5);

            context.Custom(new LiquidButtonDrawOp(
                bounds,
                (float)radius,
                (float)pointer.X,
                (float)pointer.Y,
                (float)Math.Clamp(_hoverSpring.Value, 0.0, 1.2),
                (float)Math.Clamp(_pressSpring.Value, 0.0, 1.3),
                (float)Math.Clamp(_ripplePhase, 0.0, 1.0),
                (float)Math.Clamp(_activeSpring.Value, 0.0, 1.0),
                (float)Variant,
                (float)LiquidIntensity));
        }

        base.Render(context);
    }

    private sealed class LiquidButtonDrawOp(
        Rect buttonBounds,
        float cornerRadius,
        float pointerX,
        float pointerY,
        float hover,
        float press,
        float ripple,
        float active,
        float variant,
        float intensity) : ICustomDrawOperation
    {
        private readonly Rect _buttonBounds = buttonBounds;
        private readonly Rect _visualBounds = variant >= 2.5f ? buttonBounds.Inflate(16) : buttonBounds;
        private readonly float _cornerRadius = cornerRadius;
        private readonly float _pointerX = pointerX;
        private readonly float _pointerY = pointerY;
        private readonly float _hover = hover;
        private readonly float _press = press;
        private readonly float _ripple = ripple;
        private readonly float _active = active;
        private readonly float _variant = variant;
        private readonly float _intensity = intensity;

        public Rect Bounds => _visualBounds;

        public void Dispose() { }

        public bool Equals(ICustomDrawOperation? other) => false;

        public bool HitTest(Point p) => _buttonBounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var rect = new SKRect(0, 0, (float)_buttonBounds.Width, (float)_buttonBounds.Height);

            // Harmonize volumetric Circle buttons (e.g. 48x48 × next to Ask AI) with Backdrop Blur & soft shadow
            if (_variant >= 2.5f)
            {
                using var shadowPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, 115),
                    IsAntialias = true,
                    MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 10.0f)
                };
                canvas.DrawRoundRect(new SKRect(rect.Left + 1, rect.Top + 5, rect.Right - 1, rect.Bottom + 5), _cornerRadius, _cornerRadius, shadowPaint);

                using var clipPath = new SKPath();
                clipPath.AddRoundRect(rect, _cornerRadius, _cornerRadius);
                canvas.Save();
                canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: true);
                using var backdropBlur = SKImageFilter.CreateBlur(18.0f, 18.0f, SKShaderTileMode.Clamp);
                var layerRec = new SKCanvasSaveLayerRec { Bounds = rect, Backdrop = backdropBlur };
                canvas.SaveLayer(layerRec);
                canvas.Restore();
                canvas.Restore();
            }

            var uniforms = new SKRuntimeEffectUniforms(LiquidGlassShaders.LiquidButton)
            {
                ["u_resolution"] = new[] { (float)_buttonBounds.Width, (float)_buttonBounds.Height },
                ["u_cornerRadius"] = _cornerRadius,
                ["u_pointer"] = new[] { _pointerX, _pointerY },
                ["u_hover"] = _hover,
                ["u_press"] = _press,
                ["u_ripple"] = _ripple,
                ["u_active"] = _active,
                ["u_variant"] = _variant,
                ["u_intensity"] = _intensity
            };

            using var shader = LiquidGlassShaders.LiquidButton.ToShader(uniforms);
            using var paint = new SKPaint
            {
                Shader = shader,
                IsAntialias = true
            };

            canvas.DrawRect(rect, paint);
        }
    }
}

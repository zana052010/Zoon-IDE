using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;
using Zoon.UI.Shaders;

namespace Zoon.UI.Controls;

public enum LiquidPanelMode
{
    Island = 0,
    Recessed = 1,
    HeroCapsule = 2
}

/// <summary>
/// Плавающий стеклянный остров (Dark Monochrome Liquid Glass):
/// - реальное размытие подложки SKImageFilter.CreateBlur (sigma 20–28);
/// - диагональная тонировка стекла rgba(32,32,32,0.55) -> rgba(10,10,10,0.72);
/// - асимметричный 1px Specular Rim (ярче сверху/слева, мягче снизу/справа) + inner highlight + DropShadow.
/// </summary>
public sealed class LiquidGlassPanel : ContentControl
{
    public static readonly StyledProperty<double> GlassCornerRadiusProperty =
        AvaloniaProperty.Register<LiquidGlassPanel, double>(nameof(GlassCornerRadius), 22.0);

    public static readonly StyledProperty<double> GlassOpacityProperty =
        AvaloniaProperty.Register<LiquidGlassPanel, double>(nameof(GlassOpacity), 0.64);

    public static readonly StyledProperty<double> RimStrengthProperty =
        AvaloniaProperty.Register<LiquidGlassPanel, double>(nameof(RimStrength), 1.0);

    public static readonly StyledProperty<bool> IsRecessedProperty =
        AvaloniaProperty.Register<LiquidGlassPanel, bool>(nameof(IsRecessed), false);

    public static readonly StyledProperty<LiquidPanelMode> PanelModeProperty =
        AvaloniaProperty.Register<LiquidGlassPanel, LiquidPanelMode>(nameof(PanelMode), LiquidPanelMode.Island);

    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<LiquidGlassPanel, double>(nameof(BlurRadius), 24.0);

    public double GlassCornerRadius
    {
        get => GetValue(GlassCornerRadiusProperty);
        set => SetValue(GlassCornerRadiusProperty, value);
    }

    public double GlassOpacity
    {
        get => GetValue(GlassOpacityProperty);
        set => SetValue(GlassOpacityProperty, value);
    }

    public double RimStrength
    {
        get => GetValue(RimStrengthProperty);
        set => SetValue(RimStrengthProperty, value);
    }

    public bool IsRecessed
    {
        get => GetValue(IsRecessedProperty);
        set => SetValue(IsRecessedProperty, value);
    }

    public LiquidPanelMode PanelMode
    {
        get => GetValue(PanelModeProperty);
        set => SetValue(PanelModeProperty, value);
    }

    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    static LiquidGlassPanel()
    {
        AffectsRender<LiquidGlassPanel>(
            GlassCornerRadiusProperty,
            GlassOpacityProperty,
            RimStrengthProperty,
            IsRecessedProperty,
            PanelModeProperty,
            BlurRadiusProperty);
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width > 1 && bounds.Height > 1)
        {
            var effectiveMode = PanelMode != LiquidPanelMode.Island
                ? (float)PanelMode
                : (IsRecessed ? 1.0f : 0.0f);

            var clampedRadius = Math.Min(GlassCornerRadius, Math.Min(bounds.Width, bounds.Height) * 0.5);

            context.Custom(new LiquidPanelDrawOp(
                bounds,
                (float)clampedRadius,
                (float)GlassOpacity,
                (float)RimStrength,
                effectiveMode,
                (float)BlurRadius));
        }

        base.Render(context);
    }

    private sealed class LiquidPanelDrawOp(
        Rect panelBounds,
        float cornerRadius,
        float opacity,
        float rimStrength,
        float mode,
        float blurRadius) : ICustomDrawOperation
    {
        private readonly Rect _panelBounds = panelBounds;
        private readonly Rect _visualBounds = panelBounds.Inflate(28);
        private readonly float _cornerRadius = cornerRadius;
        private readonly float _opacity = opacity;
        private readonly float _rimStrength = rimStrength;
        private readonly float _mode = mode;
        private readonly float _blurRadius = blurRadius;

        // Inflated bounds ensure soft DropShadow is never clipped by dirty-rect tile boundaries
        public Rect Bounds => _visualBounds;

        public void Dispose() { }

        public bool Equals(ICustomDrawOperation? other) =>
            other is LiquidPanelDrawOp op &&
            op._panelBounds == _panelBounds &&
            Math.Abs(op._cornerRadius - _cornerRadius) < 0.01f &&
            Math.Abs(op._opacity - _opacity) < 0.01f &&
            Math.Abs(op._rimStrength - _rimStrength) < 0.01f &&
            Math.Abs(op._mode - _mode) < 0.01f &&
            Math.Abs(op._blurRadius - _blurRadius) < 0.01f;

        public bool HitTest(Point p) => _panelBounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var rect = new SKRect(0, 0, (float)_panelBounds.Width, (float)_panelBounds.Height);
            var isRecessed = _mode > 0.5f && _mode < 1.5f;

            if (!isRecessed)
            {
                // Ambient floating island DropShadow
                var shadowSigma = _mode >= 1.5f ? 10.0f : 14.0f;
                var shadowOffsetY = _mode >= 1.5f ? 5.0f : 8.0f;
                using var shadowPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, _mode >= 1.5f ? (byte)115 : (byte)150),
                    IsAntialias = true,
                    MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, shadowSigma)
                };
                var shadowRect = new SKRect(rect.Left + 1, rect.Top + shadowOffsetY, rect.Right - 1, rect.Bottom + shadowOffsetY);
                canvas.DrawRoundRect(shadowRect, _cornerRadius, _cornerRadius, shadowPaint);

                // True Skia Backdrop Blur (sigma 20–28) clipped to the rounded glass shape
                if (_blurRadius > 0.5f)
                {
                    using var clipPath = new SKPath();
                    clipPath.AddRoundRect(rect, _cornerRadius, _cornerRadius);
                    canvas.Save();
                    canvas.ClipPath(clipPath, SKClipOperation.Intersect, antialias: true);
                    using var backdropBlur = SKImageFilter.CreateBlur(_blurRadius, _blurRadius, SKShaderTileMode.Clamp);
                    var layerRec = new SKCanvasSaveLayerRec
                    {
                        Bounds = rect,
                        Backdrop = backdropBlur
                    };
                    canvas.SaveLayer(layerRec);
                    canvas.Restore();
                    canvas.Restore();
                }
            }

            var uniforms = new SKRuntimeEffectUniforms(LiquidGlassShaders.LiquidPanel)
            {
                ["u_resolution"] = new[] { (float)_panelBounds.Width, (float)_panelBounds.Height },
                ["u_cornerRadius"] = _cornerRadius,
                ["u_opacity"] = _opacity,
                ["u_rimStrength"] = _rimStrength,
                ["u_recessed"] = _mode
            };

            using var shader = LiquidGlassShaders.LiquidPanel.ToShader(uniforms);
            using var paint = new SKPaint
            {
                Shader = shader,
                IsAntialias = true
            };

            canvas.DrawRect(rect, paint);
        }
    }
}

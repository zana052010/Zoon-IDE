using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;
using Zoon.UI.Shaders;

namespace Zoon.UI.Controls;

/// <summary>
/// Полноэкранный процедурный фон ребристого архитектурного стекла,
/// поверх которого парят стеклянные острова интерфейса Zoon IDE.
/// </summary>
public sealed class RibbedGlassBackdrop : Control
{
    public static readonly StyledProperty<double> IntensityProperty =
        AvaloniaProperty.Register<RibbedGlassBackdrop, double>(nameof(Intensity), 0.9);

    public double Intensity
    {
        get => GetValue(IntensityProperty);
        set => SetValue(IntensityProperty, value);
    }

    static RibbedGlassBackdrop()
    {
        AffectsRender<RibbedGlassBackdrop>(IntensityProperty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        context.Custom(new RibbedBackdropDrawOp(bounds, (float)Intensity));
    }

    private sealed class RibbedBackdropDrawOp(Rect bounds, float intensity) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;

        public void Dispose() { }

        public bool Equals(ICustomDrawOperation? other) =>
            other is RibbedBackdropDrawOp op &&
            op.Bounds == Bounds &&
            Math.Abs(op._intensity - _intensity) < 0.001f;

        private readonly float _intensity = intensity;

        public bool HitTest(Point p) => false;

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            var uniforms = new SKRuntimeEffectUniforms(LiquidGlassShaders.RibbedBackdrop)
            {
                ["u_resolution"] = new[] { (float)Bounds.Width, (float)Bounds.Height },
                ["u_intensity"] = _intensity
            };

            using var shader = LiquidGlassShaders.RibbedBackdrop.ToShader(uniforms);
            using var paint = new SKPaint
            {
                Shader = shader,
                IsAntialias = false
            };

            canvas.DrawRect(new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height), paint);
        }
    }
}

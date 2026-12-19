using SkiaSharp;
using Xunit;
using Zoon.UI.Physics;
using Zoon.UI.Shaders;

namespace Zoon.Tests;

public sealed class LiquidGlassShaderTests
{
    [Fact]
    public void AllLiquidGlassSkslShaders_CompileWithoutErrors()
    {
        Assert.NotNull(LiquidGlassShaders.RibbedBackdrop);
        Assert.NotNull(LiquidGlassShaders.LiquidPanel);
        Assert.NotNull(LiquidGlassShaders.LiquidButton);
    }

    [Fact]
    public void LiquidButtonShader_ProducesVisibleRippleChangeAndStaysStrictMonochrome()
    {
        var idlePixels = RenderLiquidButtonFrame(press: 0.0f, ripple: 0.0f);
        var pressedPixels = RenderLiquidButtonFrame(press: 1.0f, ripple: 0.35f);

        Assert.Equal(idlePixels.Length, pressedPixels.Length);

        var changedBytes = 0;
        for (var i = 0; i < pressedPixels.Length; i += 4)
        {
            if (Math.Abs(idlePixels[i] - pressedPixels[i]) > 5)
            {
                changedBytes++;
            }

            // Every pixel of pressed liquid glass button must stay strictly monochrome (R == G == B within 2/255 rounding)
            var r = pressedPixels[i];
            var g = pressedPixels[i + 1];
            var b = pressedPixels[i + 2];
            Assert.True(Math.Abs(r - b) <= 2, $"Pressed LiquidButton pixel had non-monochrome R/B ({r}, {g}, {b}).");
            Assert.True(Math.Abs(r - g) <= 2, $"Pressed LiquidButton pixel had non-monochrome R/G ({r}, {g}, {b}).");
        }

        Assert.True(changedBytes > 400, $"Expected visible liquid glass press change, got only {changedBytes} differing pixels.");
    }

    [Fact]
    public void LiquidPanelShader_RendersStrictNeutralMonochromeWithoutBlueTint()
    {
        const int w = 120;
        const int h = 80;
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(SKColors.Transparent);

        var uniforms = new SKRuntimeEffectUniforms(LiquidGlassShaders.LiquidPanel)
        {
            ["u_resolution"] = new[] { (float)w, (float)h },
            ["u_cornerRadius"] = 22.0f,
            ["u_opacity"] = 0.62f,
            ["u_rimStrength"] = 1.12f,
            ["u_recessed"] = 0.0f
        };

        using var shader = LiquidGlassShaders.LiquidPanel.ToShader(uniforms);
        using var paint = new SKPaint { Shader = shader, IsAntialias = true };
        surface.Canvas.DrawRect(new SKRect(0, 0, w, h), paint);
        surface.Canvas.Flush();

        using var snapshot = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(snapshot);

        var center = bitmap.GetPixel(w / 2, h / 2);
        Assert.True(center.Alpha > 80, "Panel interior must remain visible.");
        Assert.True(Math.Abs(center.Red - center.Blue) <= 2, $"Panel glass must be strictly monochrome (R={center.Red}, G={center.Green}, B={center.Blue}).");
        Assert.True(Math.Abs(center.Red - center.Green) <= 2, $"Panel glass must be strictly monochrome (R={center.Red}, G={center.Green}, B={center.Blue}).");
    }

    [Fact]
    public void SpringValue_OvershootsAndSettlesSmoothly()
    {
        var spring = new SpringValue(1.0, stiffness: 460.0, damping: 18.0);
        spring.Target = 0.96;
        spring.Impulse(-0.35);

        var minVal = 1.0;
        for (var i = 0; i < 60; i++)
        {
            var v = spring.Step(1.0 / 60.0);
            minVal = Math.Min(minVal, v);
        }

        Assert.True(minVal < 0.96, "Expected tactile spring overshoot below target during press.");

        spring.Target = 1.0;
        spring.Impulse(0.45);
        for (var i = 0; i < 180; i++)
        {
            spring.Step(1.0 / 60.0);
        }

        Assert.True(spring.IsSettled);
        Assert.InRange(spring.Value, 0.998, 1.002);
    }

    private static byte[] RenderLiquidButtonFrame(float press, float ripple)
    {
        const int w = 160;
        const int h = 44;

        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var uniforms = new SKRuntimeEffectUniforms(LiquidGlassShaders.LiquidButton)
        {
            ["u_resolution"] = new[] { (float)w, (float)h },
            ["u_cornerRadius"] = 22.0f,
            ["u_pointer"] = new[] { 62.0f, 22.0f },
            ["u_hover"] = press > 0 ? 1.0f : 0.2f,
            ["u_press"] = press,
            ["u_ripple"] = ripple,
            ["u_active"] = 0.0f,
            ["u_variant"] = 1.0f,
            ["u_intensity"] = 1.0f
        };

        using var shader = LiquidGlassShaders.LiquidButton.ToShader(uniforms);
        using var paint = new SKPaint { Shader = shader, IsAntialias = true };
        canvas.DrawRect(new SKRect(0, 0, w, h), paint);
        canvas.Flush();

        using var snapshot = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(snapshot);
        return bitmap.Bytes;
    }
}

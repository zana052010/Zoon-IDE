using SkiaSharp;

namespace Zoon.UI.Shaders;

/// <summary>
/// GPU-шейдеры SkiaSharp SKSL (SKRuntimeEffect / SkRP) в стиле Dark Monochrome Liquid Glass.
/// Строгий нейтральный монохром (без синего/slate-подтона), диагональная тонировка стекла,
/// асимметричный Specular Rim (ярче сверху/слева, мягче снизу/справа) и физика жидкой волны при клике.
/// </summary>
public static class LiquidGlassShaders
{
    public const string RibbedBackdropSksl = """
        uniform float2 u_resolution;
        uniform float u_intensity;

        float hash21(float2 p) {
            p = fract(p * float2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return fract(p.x * p.y);
        }

        half4 main(float2 fragCoord) {
            float2 uv = fragCoord / max(u_resolution, float2(1.0));

            // Strict pure neutral obsidian base (R == G == B)
            float3 col = float3(0.025, 0.025, 0.025);

            // Organic asymmetric studio light pools
            float l1 = exp(-pow((uv.x - 0.10) * 4.5, 2.0)) * 0.28;
            float l2 = exp(-pow((uv.x - 0.42) * 5.8, 2.0)) * 0.12;
            float l3 = exp(-pow((uv.x - 0.88) * 4.2, 2.0)) * 0.24;
            float vGlow = 0.55 + 0.45 * sin(uv.y * 3.14159265 + uv.x * 1.1);
            float studioLight = (l1 + l2 + l3) * vGlow;

            float ribWave = 0.5 + 0.5 * cos(uv.x * 150.0 * 3.14159265);
            float ribSpec = pow(ribWave, 3.0);
            float hWeave = 0.88 + 0.12 * sin(fragCoord.y * 1.25);

            float val = (0.035 + studioLight * (0.50 + 0.80 * ribSpec)) * hWeave;
            col += float3(val) * clamp(u_intensity, 0.4, 1.4);

            float2 centered = (uv - 0.5) * 2.0;
            float vignette = 1.0 - dot(centered * float2(0.55, 0.65), centered * float2(0.55, 0.65)) * 0.48;
            col *= clamp(vignette, 0.38, 1.02);

            float grain = (hash21(fragCoord) - 0.5) * 0.014;
            col = clamp(col + grain, 0.0, 1.0);

            return half4(half3(col), 1.0);
        }
        """;

    public const string LiquidPanelSksl = """
        uniform float2 u_resolution;
        uniform float u_cornerRadius;
        uniform float u_opacity;
        uniform float u_rimStrength;
        uniform float u_recessed;

        float sstep(float e0, float e1, float x) {
            float t = clamp((x - e0) / (e1 - e0), 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }

        float sdRoundedBox(float2 p, float2 b, float r) {
            float2 q = abs(p) - b + float2(r);
            return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
        }

        float hash21(float2 p) {
            p = fract(p * float2(234.34, 435.345));
            p += dot(p, p + 34.23);
            return fract(p.x * p.y);
        }

        half4 main(float2 fragCoord) {
            float2 halfSize = u_resolution * 0.5;
            float radius = min(u_cornerRadius, min(halfSize.x, halfSize.y) - 0.5);
            float2 p = fragCoord - halfSize;

            float d = sdRoundedBox(p, halfSize - float2(0.65), radius);
            float mask = 1.0 - sstep(-0.7, 0.7, d);
            if (mask <= 0.001) {
                return half4(0.0);
            }

            float2 uv = fragCoord / max(u_resolution, float2(1.0));
            float edgeDist = max(-d, 0.0);

            // Modes via u_recessed:
            // 0.0 = Floating Glass Island (diagonal rgba(32,32,32,0.55) -> rgba(10,10,10,0.72))
            // 1.0 = Recessed Dark Glass Well
            // 2.0 = Hero Elevated Volumetric Liquid Glass Capsule (Ask AI)
            float isHero = sstep(1.4, 1.9, u_recessed);
            float isRecessed = sstep(0.4, 0.9, u_recessed) * (1.0 - isHero);

            // Diagonal coordinate (0 = top-left, 1 = bottom-right)
            float diag = clamp(uv.x * 0.45 + uv.y * 0.55, 0.0, 1.0);

            // Strict neutral monochrome glass tones (R == G == B)
            float topLeftLum = mix(0.125, 0.060, isRecessed);
            float bottomRightLum = mix(0.039, 0.025, isRecessed);
            topLeftLum = mix(topLeftLum, 0.240, isHero);
            bottomRightLum = mix(bottomRightLum, 0.085, isHero);

            float lum = mix(topLeftLum, bottomRightLum, sstep(0.0, 1.0, diag));

            // Base alpha: diagonal 0.55 (top-left) -> 0.72 (bottom-right), scaled by u_opacity
            float baseAlpha = mix(0.55, 0.72, diag) * (u_opacity / 0.64);
            baseAlpha = mix(baseAlpha, 0.62, isRecessed);
            baseAlpha = mix(baseAlpha, mix(0.42, 0.68, uv.y), isHero);

            // Subtle convex top-left glass sheen
            float topDome = exp(-pow(uv.y * 3.8, 2.0)) * (0.045 + 0.095 * isHero) * (1.0 - isRecessed);
            float cornerSpecular = exp(-pow((uv.x * 0.8 + uv.y * 1.1) * 2.1, 2.0)) * (0.042 + 0.065 * isHero) * (1.0 - isRecessed);
            lum += topDome + cornerSpecular;

            // Inner Top Highlight (delicate 1-4px optical meniscus right inside top & left borders)
            float topEdgeBias = clamp(1.0 - uv.y * 2.2, 0.0, 1.0);
            float leftEdgeBias = clamp(1.0 - uv.x * 2.0, 0.0, 1.0);
            float innerHighlight = exp(-edgeDist * 0.48) * (0.055 + 0.090 * isHero) * (topEdgeBias * 0.78 + leftEdgeBias * 0.22);
            lum += innerHighlight * u_rimStrength * (1.0 - 0.65 * isRecessed);

            // Asymmetric 1px Specular Rim:
            // Bright on top & left (rgba(255,255,255,0.24)), soft on bottom & right (rgba(255,255,255,0.06))
            float borderBand = sstep(1.35, 0.15, abs(d + 0.5));
            float topWeight = sstep(0.55, 0.0, uv.y);
            float leftWeight = sstep(0.55, 0.0, uv.x);
            float brightSide = clamp(max(topWeight, leftWeight * 0.72), 0.0, 1.0);

            float rimAlphaMin = mix(0.06, 0.12, isHero);
            float rimAlphaMax = mix(0.24, 0.44, isHero);
            float rimAlpha = mix(rimAlphaMin, rimAlphaMax, brightSide) * u_rimStrength;
            rimAlpha = mix(rimAlpha, rimAlpha * 0.65, isRecessed);

            // Subtle crisp specular glint on the top-center crest for Hero capsules
            float heroCrest = isHero * sstep(0.35, 0.0, uv.y) * exp(-pow((uv.x - 0.38) * 3.0, 2.0)) * 0.18;
            rimAlpha = clamp(rimAlpha + heroCrest, 0.0, 0.65);

            // Fine monochrome photographic grain (anti-banding)
            float grain = (hash21(fragCoord) - 0.5) * 0.010;
            float3 col = float3(clamp(lum + grain, 0.0, 1.0));

            // Composite pure white specular rim over glass body
            float finalAlpha = clamp(baseAlpha + borderBand * rimAlpha, 0.0, 0.96);
            float rimMix = clamp((borderBand * rimAlpha) / max(finalAlpha, 0.001), 0.0, 0.92);
            col = mix(col, float3(1.0), rimMix);

            finalAlpha *= mask;
            return half4(half3(col * finalAlpha), half(finalAlpha));
        }
        """;

    public const string LiquidButtonSksl = """
        uniform float2 u_resolution;
        uniform float u_cornerRadius;
        uniform float2 u_pointer;
        uniform float u_hover;
        uniform float u_press;
        uniform float u_ripple;
        uniform float u_active;
        uniform float u_variant;
        uniform float u_intensity;

        float sstep(float e0, float e1, float x) {
            float t = clamp((x - e0) / (e1 - e0), 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }

        float sdRoundedBox(float2 p, float2 b, float r) {
            float2 q = abs(p) - b + float2(r);
            return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
        }

        half4 main(float2 fragCoord) {
            float2 halfSize = u_resolution * 0.5;
            float radius = min(u_cornerRadius, min(halfSize.x, halfSize.y) - 0.5);
            float2 p = fragCoord - halfSize;

            float d = sdRoundedBox(p, halfSize - float2(0.65), radius);
            float mask = 1.0 - sstep(-0.7, 0.7, d);
            if (mask <= 0.001) {
                return half4(0.0);
            }

            float2 uv = fragCoord / max(u_resolution, float2(1.0));
            float maxDim = max(u_resolution.x, u_resolution.y);
            float edgeDist = max(-d, 0.0);

            // Variants:
            // 0 = Subtle/Ghost (invisible at rest -> frosted silver glass on hover/active/press)
            // 1 = Raised Liquid Glass Pill / Card
            // 2 = Recessed Dark Glass Capsule (Search pill)
            // 3 = Circular Volumetric Liquid Glass Button (Ask AI close ×)
            float isRaised = sstep(0.5, 0.9, u_variant) * (1.0 - sstep(1.1, 1.5, u_variant));
            float isRecessed = sstep(1.5, 1.9, u_variant) * (1.0 - sstep(2.1, 2.5, u_variant));
            float isCircle = sstep(2.5, 2.9, u_variant);

            float interaction = clamp(u_active + u_hover * 0.75 + u_press * 1.15 + u_ripple * 0.9, 0.0, 1.2);
            float basePresence = isRaised * 0.55 + isRecessed * 0.65 + isCircle * 0.70;

            if (basePresence + interaction <= 0.004) {
                return half4(0.0);
            }

            // --- LIQUID GLASS PRESS PHYSICS (PURE MONOCHROME CRYSTAL) ---
            float2 delta = fragCoord - u_pointer;
            float dist = length(delta);
            float normDist = dist / max(maxDim * 0.62, 1.0);

            // 1. Viscous depression dimple directly under click point
            float dimple = u_press * exp(-normDist * normDist * 5.4);

            // 2. Expanding damped capillary liquid wave radiating from click point
            float rippleActive = sstep(0.001, 0.04, u_ripple) * (1.0 - sstep(0.70, 1.0, u_ripple));
            float waveFront = u_ripple * maxDim * 1.25;
            float waveDelta = dist - waveFront;
            float waveEnvelope = exp(-abs(waveDelta) * 0.055) * rippleActive;
            float waveHeight = sin(waveDelta * 0.25) * waveEnvelope;
            float waveSlope = cos(waveDelta * 0.25) * waveEnvelope;
            float echoWave = sin((dist - waveFront * 0.60) * 0.34) * exp(-abs(dist - waveFront * 0.60) * 0.085) * rippleActive * 0.42;
            float totalWave = (waveHeight + echoWave) * u_intensity;

            // 3. Pure Neutral Monochrome Glass Fill (zero blue/slate!)
            float diag = clamp(uv.x * 0.4 + uv.y * 0.6, 0.0, 1.0);
            float fillLum = mix(0.24, 0.10, diag);
            fillLum = mix(fillLum, mix(0.08, 0.04, diag), isRecessed);
            fillLum = mix(fillLum, mix(0.26, 0.09, diag), isCircle);

            // Top specular dome sheen
            float topDome = sstep(0.55, 0.0, uv.y) * (0.10 * u_active + 0.08 * u_hover + 0.14 * isCircle + 0.10 * isRaised);
            fillLum += topDome;

            // Pointer-tracking watery specular spotlight
            float pointerSpot = exp(-normDist * normDist * 3.4) * (0.14 * u_hover + 0.36 * u_press) * u_intensity;
            fillLum += pointerSpot;

            // Silver-platinum caustic gleam along liquid capillary wave crest
            float caustic = clamp(abs(waveSlope) * 0.68 + max(totalWave, 0.0) * 0.48 + dimple * 0.50, 0.0, 1.25);
            float3 col = float3(fillLum + caustic * 0.36 * u_intensity);

            // Pure neutral silver-platinum caustic shimmer on active press wave (100% R == G == B)
            float disp = waveSlope * 0.032 * u_intensity;
            col += float3(disp);

            // Subtle dark trough under press dimple for tactile 3D glass depth
            col -= float3(0.045) * dimple * (1.0 - exp(-normDist * 3.2));

            // 4. Asymmetric Specular Rim (bright top/left -> soft bottom/right)
            float meniscus = exp(-edgeDist * 0.50);
            float borderBand = sstep(1.35, 0.15, abs(d + 0.55));

            float topBias = sstep(0.65, 0.0, uv.y);
            float leftBias = sstep(0.65, 0.0, uv.x);
            float rimDirectional = mix(0.26, 1.0, clamp(max(topBias, leftBias * 0.72), 0.0, 1.0));

            float pointerRimBoost = exp(-normDist * normDist * 2.2) * (0.28 * u_hover + 0.60 * u_press);
            float rimWaveBoost = waveEnvelope * 0.62;

            float baseRim = (0.24 * u_active + 0.16 * u_hover + 0.24 * isRaised + 0.14 * isRecessed + 0.34 * isCircle);
            float rimAlpha = clamp((baseRim + pointerRimBoost + rimWaveBoost) * rimDirectional * u_intensity, 0.0, 0.78);

            // Inner meniscus glow near top rim
            col += float3(1.0) * meniscus * rimAlpha * 0.24;

            // Target alpha:
            // Active pill/row = ~0.12 frosted white matte glass + crisp 0.24 border
            // Recessed search pill = dark translucent well (~0.52) + subtle 0.14 rim
            // Hero circular button = volumetric glass (~0.48) + bright 0.34 rim
            float subtleFillAlpha = clamp(u_active * 0.15 + u_hover * 0.09 + u_press * 0.22 + waveEnvelope * 0.16, 0.0, 0.58);
            float fillAlpha = subtleFillAlpha;
            fillAlpha = mix(fillAlpha, clamp(0.24 + u_hover * 0.10 + u_press * 0.20, 0.0, 0.65), isRaised);
            fillAlpha = mix(fillAlpha, clamp(0.50 + u_hover * 0.08 + u_press * 0.14, 0.0, 0.78), isRecessed);
            fillAlpha = mix(fillAlpha, clamp(0.42 + u_hover * 0.12 + u_press * 0.22, 0.0, 0.78), isCircle);

            float finalAlpha = clamp(fillAlpha + borderBand * rimAlpha, 0.0, 0.94);
            float rimMix = clamp((borderBand * rimAlpha) / max(finalAlpha, 0.001), 0.0, 0.95);
            col = mix(clamp(col, 0.0, 1.0), float3(1.0), rimMix);

            finalAlpha *= mask;
            return half4(half3(col * finalAlpha), half(finalAlpha));
        }
        """;

    private static readonly Lazy<SKRuntimeEffect> RibbedBackdropLazy = new(() => Compile(RibbedBackdropSksl, nameof(RibbedBackdropSksl)));
    private static readonly Lazy<SKRuntimeEffect> LiquidPanelLazy = new(() => Compile(LiquidPanelSksl, nameof(LiquidPanelSksl)));
    private static readonly Lazy<SKRuntimeEffect> LiquidButtonLazy = new(() => Compile(LiquidButtonSksl, nameof(LiquidButtonSksl)));

    public static SKRuntimeEffect RibbedBackdrop => RibbedBackdropLazy.Value;
    public static SKRuntimeEffect LiquidPanel => LiquidPanelLazy.Value;
    public static SKRuntimeEffect LiquidButton => LiquidButtonLazy.Value;

    public static SKRuntimeEffect Compile(string sksl, string shaderName)
    {
        var effect = SKRuntimeEffect.CreateShader(sksl, out var errors);
        if (effect is null || !string.IsNullOrEmpty(errors))
        {
            throw new InvalidOperationException($"Failed to compile SKSL shader '{shaderName}': {errors}");
        }

        return effect;
    }
}

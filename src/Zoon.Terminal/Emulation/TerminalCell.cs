using Avalonia.Media;

namespace Zoon.Terminal.Emulation;

[Flags]
public enum TerminalCellFlags : byte
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    Underline = 1 << 3,
    Inverse = 1 << 4
}

public enum TerminalColorKind : byte
{
    Default = 0,
    Indexed16 = 1,
    Indexed256 = 2,
    Rgb = 3
}

public readonly record struct TerminalColor(TerminalColorKind Kind, byte R, byte G, byte B)
{
    public static readonly TerminalColor Default = new(TerminalColorKind.Default, 0, 0, 0);

    public static TerminalColor FromAnsi16(byte index) => new(TerminalColorKind.Indexed16, index, 0, 0);
    public static TerminalColor FromAnsi256(byte index) => new(TerminalColorKind.Indexed256, index, 0, 0);
    public static TerminalColor FromRgb(byte r, byte g, byte b) => new(TerminalColorKind.Rgb, r, g, b);
}

public struct TerminalCell
{
    public char Character;
    public TerminalColor Foreground;
    public TerminalColor Background;
    public TerminalCellFlags Flags;

    public static TerminalCell Empty => new()
    {
        Character = ' ',
        Foreground = TerminalColor.Default,
        Background = TerminalColor.Default,
        Flags = TerminalCellFlags.None
    };

    public static TerminalCell BlankWithBg(TerminalColor bg) => new()
    {
        Character = ' ',
        Foreground = TerminalColor.Default,
        Background = bg,
        Flags = TerminalCellFlags.None
    };
}

/// <summary>
/// Палитра терминала Zoon:
/// 1) По умолчанию — благородные приглушённые пастельные ANSI-цвета, гармонирующие с тёмным жидким стеклом.
/// 2) В режиме строгого монохрома (TerminalMonochromeMode = true) — 100% нейтральные градации белого и серого.
/// </summary>
public static class TerminalPalette
{
    public static readonly Color DefaultForeground = Color.FromRgb(218, 218, 218);
    public static readonly Color DefaultBrightForeground = Color.FromRgb(245, 245, 245);
    public static readonly Color DefaultInverseBackground = Color.FromRgb(220, 220, 220);
    public static readonly Color DefaultInverseForeground = Color.FromRgb(16, 16, 16);

    // Muted editorial pastel 16-color ANSI palette crafted for Dark Monochrome Liquid Glass
    private static readonly Color[] MutedPastel16 =
    [
        Color.FromRgb(42, 42, 42),     // 0 Black
        Color.FromRgb(201, 151, 151),  // 1 Red (soft rose-ash)
        Color.FromRgb(155, 184, 163),  // 2 Green (soft sage)
        Color.FromRgb(201, 189, 153),  // 3 Yellow (warm sand)
        Color.FromRgb(150, 173, 196),  // 4 Blue (misty steel-ice)
        Color.FromRgb(181, 160, 191),  // 5 Magenta (dusty mauve)
        Color.FromRgb(148, 184, 188),  // 6 Cyan (frosty slate-aqua)
        Color.FromRgb(214, 214, 214),  // 7 White

        Color.FromRgb(115, 115, 115),  // 8 Bright Black (dim comment grey)
        Color.FromRgb(221, 168, 168),  // 9 Bright Red
        Color.FromRgb(176, 204, 183),  // 10 Bright Green
        Color.FromRgb(220, 208, 172),  // 11 Bright Yellow
        Color.FromRgb(170, 192, 214),  // 12 Bright Blue
        Color.FromRgb(200, 180, 209),  // 13 Bright Magenta
        Color.FromRgb(168, 203, 208),  // 14 Bright Cyan
        Color.FromRgb(245, 245, 245)   // 15 Bright White
    ];

    // Strict monochrome 16-color mapping (R == G == B)
    private static readonly Color[] StrictMonochrome16 =
    [
        Color.FromRgb(40, 40, 40),     // 0
        Color.FromRgb(210, 210, 210),  // 1
        Color.FromRgb(228, 228, 228),  // 2
        Color.FromRgb(204, 204, 204),  // 3
        Color.FromRgb(192, 192, 192),  // 4
        Color.FromRgb(198, 198, 198),  // 5
        Color.FromRgb(214, 214, 214),  // 6
        Color.FromRgb(218, 218, 218),  // 7

        Color.FromRgb(118, 118, 118),  // 8
        Color.FromRgb(236, 236, 236),  // 9
        Color.FromRgb(242, 242, 242),  // 10
        Color.FromRgb(230, 230, 230),  // 11
        Color.FromRgb(220, 220, 220),  // 12
        Color.FromRgb(226, 226, 226),  // 13
        Color.FromRgb(236, 236, 236),  // 14
        Color.FromRgb(252, 252, 252)   // 15
    ];

    public static Color ResolveForeground(TerminalColor color, TerminalCellFlags flags, bool monochromeMode)
    {
        Color resolved;
        if (color.Kind == TerminalColorKind.Default)
        {
            resolved = flags.HasFlag(TerminalCellFlags.Bold) ? DefaultBrightForeground : DefaultForeground;
        }
        else
        {
            resolved = ResolveRawColor(color, monochromeMode, isBackground: false);
            if (flags.HasFlag(TerminalCellFlags.Bold) && color.Kind == TerminalColorKind.Indexed16 && color.R < 8)
            {
                var table = monochromeMode ? StrictMonochrome16 : MutedPastel16;
                resolved = table[color.R + 8];
            }
        }

        if (flags.HasFlag(TerminalCellFlags.Dim))
        {
            resolved = Color.FromArgb(165, resolved.R, resolved.G, resolved.B);
        }

        return resolved;
    }

    public static Color? ResolveBackground(TerminalColor color, bool monochromeMode)
    {
        if (color.Kind == TerminalColorKind.Default)
        {
            return null;
        }

        var raw = ResolveRawColor(color, monochromeMode, isBackground: true);
        // Translucent tint so the underlying liquid glass panel still breathes cleanly
        return Color.FromArgb(148, raw.R, raw.G, raw.B);
    }

    private static Color ResolveRawColor(TerminalColor color, bool monochromeMode, bool isBackground)
    {
        switch (color.Kind)
        {
            case TerminalColorKind.Indexed16:
            {
                var idx = Math.Clamp((int)color.R, 0, 15);
                return monochromeMode ? StrictMonochrome16[idx] : MutedPastel16[idx];
            }
            case TerminalColorKind.Indexed256:
            {
                var idx = (int)color.R;
                if (idx < 16)
                {
                    return monochromeMode ? StrictMonochrome16[idx] : MutedPastel16[idx];
                }

                if (idx < 232)
                {
                    var n = idx - 16;
                    var r = (byte)((n / 36) * 51);
                    var g = (byte)(((n / 6) % 6) * 51);
                    var b = (byte)((n % 6) * 51);
                    return SoftenOrGrayscale(r, g, b, monochromeMode, isBackground);
                }

                var gray = (byte)(8 + (idx - 232) * 10);
                return Color.FromRgb(gray, gray, gray);
            }
            case TerminalColorKind.Rgb:
                return SoftenOrGrayscale(color.R, color.G, color.B, monochromeMode, isBackground);
            default:
                return DefaultForeground;
        }
    }

    private static Color SoftenOrGrayscale(byte r, byte g, byte b, bool monochromeMode, bool isBackground)
    {
        var luma = (byte)Math.Clamp((int)(0.299 * r + 0.587 * g + 0.114 * b), 0, 255);
        if (monochromeMode)
        {
            if (!isBackground && luma < 110)
            {
                luma = (byte)Math.Min(230, luma + 75);
            }
            return Color.FromRgb(luma, luma, luma);
        }

        // Gently desaturate external TrueColor/256-color towards muted pastel harmony (~45% saturation)
        const double sat = 0.45;
        var mr = (byte)Math.Clamp((int)(luma + (r - luma) * sat), 0, 255);
        var mg = (byte)Math.Clamp((int)(luma + (g - luma) * sat), 0, 255);
        var mb = (byte)Math.Clamp((int)(luma + (b - luma) * sat), 0, 255);
        return Color.FromRgb(mr, mg, mb);
    }
}

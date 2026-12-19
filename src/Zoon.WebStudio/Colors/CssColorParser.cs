using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Zoon.WebStudio.Http;
using Zoon.WebStudio.LiveServer;

namespace Zoon.WebStudio.Colors;

public readonly record struct CssColorMatch(string RawToken, byte R, byte G, byte B, byte A)
{
    public string ToHex() => A == 255
        ? $"#{R:X2}{G:X2}{B:X2}"
        : $"#{A:X2}{R:X2}{G:X2}{B:X2}";

    public string ToRgba() =>
        $"rgba({R}, {G}, {B}, {(A / 255.0).ToString("0.00", CultureInfo.InvariantCulture)})";
}

/// <summary>
/// Парсер и конвертер CSS/HTML цветов (HEX, rgb(), rgba()) для встроенного Color Picker в Web Studio.
/// </summary>
public static partial class CssColorParser
{
    [GeneratedRegex(@"#([0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{3})\b", RegexOptions.Compiled)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"rgba?\(\s*(\d{1,3})\s*,\s*(\d{1,3})\s*,\s*(\d{1,3})(?:\s*,\s*([0-9.]+))?\s*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex RgbaColorRegex();

    public static CssColorMatch? FindFirstColorInLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        var hm = HexColorRegex().Match(line);
        if (hm.Success)
        {
            var hex = hm.Groups[1].Value;
            if (hex.Length == 3)
            {
                var r = Convert.ToByte(new string(hex[0], 2), 16);
                var g = Convert.ToByte(new string(hex[1], 2), 16);
                var b = Convert.ToByte(new string(hex[2], 2), 16);
                return new CssColorMatch(hm.Value, r, g, b, 255);
            }
            if (hex.Length == 6)
            {
                var r = Convert.ToByte(hex[0..2], 16);
                var g = Convert.ToByte(hex[2..4], 16);
                var b = Convert.ToByte(hex[4..6], 16);
                return new CssColorMatch(hm.Value, r, g, b, 255);
            }
            if (hex.Length == 8)
            {
                var a = Convert.ToByte(hex[0..2], 16);
                var r = Convert.ToByte(hex[2..4], 16);
                var g = Convert.ToByte(hex[4..6], 16);
                var b = Convert.ToByte(hex[6..8], 16);
                return new CssColorMatch(hm.Value, r, g, b, a);
            }
        }

        var rm = RgbaColorRegex().Match(line);
        if (rm.Success)
        {
            var r = (byte)Math.Clamp(int.Parse(rm.Groups[1].Value, CultureInfo.InvariantCulture), 0, 255);
            var g = (byte)Math.Clamp(int.Parse(rm.Groups[2].Value, CultureInfo.InvariantCulture), 0, 255);
            var b = (byte)Math.Clamp(int.Parse(rm.Groups[3].Value, CultureInfo.InvariantCulture), 0, 255);
            byte a = 255;
            if (rm.Groups[4].Success && double.TryParse(rm.Groups[4].Value, CultureInfo.InvariantCulture, out var alpha))
            {
                a = (byte)Math.Clamp((int)Math.Round(alpha * 255.0), 0, 255);
            }
            return new CssColorMatch(rm.Value, r, g, b, a);
        }

        return null;
    }

    public static (byte R, byte G, byte B) HslToRgb(double hueDeg, double sat01, double light01)
    {
        hueDeg = ((hueDeg % 360) + 360) % 360;
        sat01 = Math.Clamp(sat01, 0, 1);
        light01 = Math.Clamp(light01, 0, 1);

        var c = (1 - Math.Abs(2 * light01 - 1)) * sat01;
        var x = c * (1 - Math.Abs((hueDeg / 60.0) % 2 - 1));
        var m = light01 - c / 2.0;

        var (r1, g1, b1) = hueDeg switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return (
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255), 0, 255));
    }
}

public static class ZoonWebStudioExtensions
{
    public static IServiceCollection AddZoonWebStudio(this IServiceCollection services)
    {
        services.AddSingleton<ZoonLiveServer>();
        services.AddSingleton<HttpRestClientService>();
        return services;
    }
}

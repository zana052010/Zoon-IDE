using System.Text;
using Avalonia.Platform;
using TextMateSharp.Internal.Themes.Reader;
using TextMateSharp.Themes;

namespace Zoon.App.Editor;

/// <summary>
/// Загружает встроенную кастомную JSON-тему Dark Monochrome Ice для TextMateSharp.
/// </summary>
public static class ZoonTextMateThemeLoader
{
    private static readonly Uri ThemeUri = new("avares://Zoon.App/Assets/Themes/zoon-monochrome-ice.json");

    public static IRawTheme LoadMonochromeIceTheme()
    {
        using var stream = AssetLoader.Open(ThemeUri);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return ThemeReader.ReadThemeSync(reader);
    }
}

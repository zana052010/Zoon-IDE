using Avalonia.Media;
using Zoon.Sdk.Models;

namespace Zoon.App.Icons;

/// <summary>
/// 100% монохромные контурные векторные иконки (24x24, StrokeThickness 1.4–1.5, Fill Transparent)
/// для дерева файлов, вкладок и панелей Zoon IDE.
/// </summary>
public static class MonochromeIconGeometries
{
    // Thin-line folder
    public static readonly Geometry Folder = Geometry.Parse(
        "M3,6.5 A2,2 0 0,1 5,4.5 H9.5 L11.5,7 H19 A2,2 0 0,1 21,9 V17.5 A2,2 0 0,1 19,19.5 H5 A2,2 0 0,1 3,17.5 Z");

    // React / TSX / JSX atom orbits
    public static readonly Geometry ReactAtom = Geometry.Parse(
        "M12,10.8 A1.2,1.2 0 1,0 12,13.2 A1.2,1.2 0 1,0 12,10.8 Z " +
        "M3.5,12 A8.5,3.3 0 1,0 20.5,12 A8.5,3.3 0 1,0 3.5,12 Z " +
        "M7.75,4.64 A8.5,3.3 60 1,0 16.25,19.36 A8.5,3.3 60 1,0 7.75,4.64 Z " +
        "M16.25,4.64 A8.5,3.3 -60 1,0 7.75,19.36 A8.5,3.3 -60 1,0 16.25,4.64 Z");

    // Code document (C#, C++, C, TS, JS, HTML)
    public static readonly Geometry CodeFile = Geometry.Parse(
        "M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9.5,13 L7.5,15 L9.5,17 M14.5,13 L16.5,15 L14.5,17 M12.8,12.5 L11.2,17.5");

    // Style / CSS hash symbol
    public static readonly Geometry StyleFile = Geometry.Parse(
        "M9.5,5 L7.5,19 M16.5,5 L14.5,19 M5,9.5 H19 M4.5,14.5 H18.5");

    // JSON / Config curly braces
    public static readonly Geometry JsonBraces = Geometry.Parse(
        "M8.5,4.5 C6.8,4.5 6.5,5.5 6.5,7 V9.5 C6.5,10.8 5.6,11.6 4.5,12 C5.6,12.4 6.5,13.2 6.5,14.5 V17 C6.5,18.5 6.8,19.5 8.5,19.5 " +
        "M15.5,4.5 C17.2,4.5 17.5,5.5 17.5,7 V9.5 C17.5,10.8 18.4,11.6 19.5,12 C18.4,12.4 17.5,13.2 17.5,14.5 V17 C17.5,18.5 17.2,19.5 15.5,19.5");

    // Plain document / Markdown / Text
    public static readonly Geometry PlainFile = Geometry.Parse(
        "M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9,13 H15 M9,16.5 H13.5");

    public static Geometry ForLanguage(LanguageId language, bool isDirectory = false)
    {
        if (isDirectory)
        {
            return Folder;
        }

        return language switch
        {
            LanguageId.TypeScriptReact or LanguageId.JavaScriptReact => ReactAtom,
            LanguageId.Css or LanguageId.Scss => StyleFile,
            LanguageId.Json => JsonBraces,
            LanguageId.CSharp or LanguageId.Cpp or LanguageId.C or LanguageId.TypeScript
                or LanguageId.JavaScript or LanguageId.Html or LanguageId.Xml or LanguageId.Axaml or LanguageId.CMake
                => CodeFile,
            _ => PlainFile
        };
    }
}

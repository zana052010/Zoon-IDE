using System.Text.RegularExpressions;
using Zoon.Sdk.Models;

namespace Zoon.Compilers.Diagnostics;

/// <summary>
/// Универсальный парсер вывода компиляторов MSBuild/Roslyn, GCC/Clang/Zig CC, TypeScript (tsc) и esbuild/Bun
/// в кликабельные элементы диагностики (DiagnosticItem) для панели Problems.
/// </summary>
public static partial class CompilerDiagnosticParser
{
    // MSBuild / Roslyn / tsc(parens): path(line,col): error CS1002: message
    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+),(?<col>\d+)\):\s*(?<sev>error|warning|info)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.+?)(?:\s*\[[^\]]+\])?$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MsBuildOrTscParensRegex();

    // TypeScript CLI colon format: path:line:col - error TS2304: message
    [GeneratedRegex(@"^(?<file>.+?):(?<line>\d+):(?<col>\d+)\s*-\s*(?<sev>error|warning)\s+(?<code>TS\d+)\s*:\s*(?<msg>.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TscColonRegex();

    // GCC / Clang / Zig CC / TCC: path:line:col: error: message  OR  path:line: error: message
    [GeneratedRegex(@"^(?<file>.+?):(?<line>\d+)(?::(?<col>\d+))?:\s*(?<sev>fatal error|error|warning|note)\s*:\s*(?<msg>.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GccClangRegex();

    // esbuild / Bun error location line following header:  src/App.tsx:10:5:
    [GeneratedRegex(@"^\s*(?<file>[^:\s][^:]*\.[A-Za-z0-9]+):(?<line>\d+):(?<col>\d+):?\s*$", RegexOptions.Compiled)]
    private static partial Regex EsbuildLocRegex();

    public static IReadOnlyList<DiagnosticItem> Parse(string compilerOutput, string sourceName, string? fallbackFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(compilerOutput))
        {
            return [];
        }

        var results = new List<DiagnosticItem>();
        var lines = compilerOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? pendingEsbuildError = null;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            // 1. MSBuild / Roslyn / tsc (file(line,col): error CODE: msg)
            var m = MsBuildOrTscParensRegex().Match(line);
            if (m.Success)
            {
                results.Add(new DiagnosticItem(
                    m.Groups["file"].Value.Trim(),
                    ParseInt(m.Groups["line"].Value),
                    ParseInt(m.Groups["col"].Value),
                    MapSeverity(m.Groups["sev"].Value),
                    m.Groups["code"].Value,
                    m.Groups["msg"].Value.Trim(),
                    sourceName));
                continue;
            }

            // 2. TypeScript colon format
            m = TscColonRegex().Match(line);
            if (m.Success)
            {
                results.Add(new DiagnosticItem(
                    m.Groups["file"].Value.Trim(),
                    ParseInt(m.Groups["line"].Value),
                    ParseInt(m.Groups["col"].Value),
                    MapSeverity(m.Groups["sev"].Value),
                    m.Groups["code"].Value,
                    m.Groups["msg"].Value.Trim(),
                    sourceName));
                continue;
            }

            // 3. GCC / Clang / Zig CC / TCC
            m = GccClangRegex().Match(line);
            if (m.Success)
            {
                var sev = MapSeverity(m.Groups["sev"].Value);
                if (sev == DiagnosticSeverity.Info && m.Groups["sev"].Value.Equals("note", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                results.Add(new DiagnosticItem(
                    m.Groups["file"].Value.Trim(),
                    ParseInt(m.Groups["line"].Value),
                    ParseInt(m.Groups["col"].Value, 1),
                    sev,
                    "CC",
                    m.Groups["msg"].Value.Trim(),
                    sourceName));
                continue;
            }

            // 4. esbuild / Bun header + location
            if (line.StartsWith("✘ [ERROR]", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
            {
                pendingEsbuildError = line.Replace("✘ [ERROR]", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
                continue;
            }

            if (pendingEsbuildError is not null)
            {
                m = EsbuildLocRegex().Match(line);
                if (m.Success)
                {
                    results.Add(new DiagnosticItem(
                        m.Groups["file"].Value.Trim(),
                        ParseInt(m.Groups["line"].Value),
                        ParseInt(m.Groups["col"].Value, 1),
                        DiagnosticSeverity.Error,
                        "WEB",
                        pendingEsbuildError,
                        sourceName));
                    pendingEsbuildError = null;
                }
            }
        }

        if (pendingEsbuildError is not null && !string.IsNullOrWhiteSpace(fallbackFilePath))
        {
            results.Add(new DiagnosticItem(
                fallbackFilePath,
                1,
                1,
                DiagnosticSeverity.Error,
                "WEB",
                pendingEsbuildError,
                sourceName));
        }

        return results;
    }

    private static DiagnosticSeverity MapSeverity(string raw) => raw.ToLowerInvariant() switch
    {
        "error" or "fatal error" => DiagnosticSeverity.Error,
        "warning" => DiagnosticSeverity.Warning,
        _ => DiagnosticSeverity.Info
    };

    private static int ParseInt(string text, int fallback = 1) =>
        int.TryParse(text, out var val) && val > 0 ? val : fallback;
}

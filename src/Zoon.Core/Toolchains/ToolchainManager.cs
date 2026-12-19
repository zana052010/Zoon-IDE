using System.Runtime.InteropServices;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Core.Toolchains;

/// <summary>
/// Управляет встроенными портативными компиляторами Zoon (toolchains/&lt;rid&gt;/)
/// и автоматически обнаруживает системные резервные тулчейны на Windows, Linux и macOS.
/// </summary>
public sealed class ToolchainManager
{
    private readonly string _bundledRootDirectory;
    private readonly string _userToolchainsDirectory;

    public string RuntimeIdentifier { get; }
    public string BundledToolchainsPath => Path.Combine(_bundledRootDirectory, RuntimeIdentifier);
    public string UserToolchainsPath => Path.Combine(_userToolchainsDirectory, RuntimeIdentifier);

    public ToolchainManager(string? bundledRootDirectory = null, string? userToolchainsDirectory = null)
    {
        RuntimeIdentifier = DetectRid();
        _bundledRootDirectory = bundledRootDirectory
            ?? Path.Combine(AppContext.BaseDirectory, "toolchains");
        _userToolchainsDirectory = userToolchainsDirectory
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Zoon",
                "toolchains");
    }

    public IReadOnlyList<CompilerInfo> DiscoverAll()
    {
        return
        [
            DiscoverCSharpCompiler(),
            DiscoverCppCompiler(),
            DiscoverCCompiler(),
            DiscoverWebCompiler()
        ];
    }

    public CompilerInfo DiscoverForLanguage(LanguageId language)
    {
        return language switch
        {
            LanguageId.CSharp => DiscoverCSharpCompiler(),
            LanguageId.Cpp => DiscoverCppCompiler(),
            LanguageId.C => DiscoverCCompiler(),
            LanguageId.TypeScript or LanguageId.TypeScriptReact or LanguageId.JavaScript
                or LanguageId.JavaScriptReact or LanguageId.Html or LanguageId.Css or LanguageId.Scss
                => DiscoverWebCompiler(),
            _ => new CompilerInfo(
                "none",
                "No Compiler Required",
                [language],
                CompilerOrigin.EmbeddedInProcess,
                null,
                null,
                true,
                "Язык не требует отдельной компиляции")
        };
    }

    public CompilerInfo DiscoverCSharpCompiler()
    {
        // В Этапе 4 сюда подключается In-Process Roslyn (Microsoft.CodeAnalysis.CSharp),
        // который всегда встроен прямо в .NET 10 приложение; дополнительно проверяем системный dotnet SDK.
        var systemDotnet = FindExecutableInPath("dotnet");
        return new CompilerInfo(
            Id: "zoon-csharp-roslyn",
            DisplayName: systemDotnet is not null ? "Embedded Roslyn + .NET SDK" : "Embedded Roslyn (.NET 10)",
            SupportedLanguages: [LanguageId.CSharp],
            Origin: CompilerOrigin.EmbeddedInProcess,
            ExecutablePath: systemDotnet ?? Environment.ProcessPath,
            Version: Environment.Version.ToString(),
            IsReady: true,
            Notes: systemDotnet is not null
                ? $"Встроенный Roslyn + системный dotnet ({systemDotnet})"
                : "Встроенный компилятор Roslyn внутри процесса .NET 10 (без внешнего SDK)");
    }

    public CompilerInfo DiscoverCppCompiler()
    {
        // Приоритет 1: встроенный портативный Zig CC (полный Clang C++23 + libc + linker) или встроенный Clang
        var bundledZig = FindBundledExecutable("zig", "zig");
        if (bundledZig is not null)
        {
            return new CompilerInfo(
                "zoon-cpp-bundled-zig",
                "Bundled Clang/Zig C++",
                [LanguageId.Cpp, LanguageId.C],
                CompilerOrigin.BundledPortable,
                bundledZig,
                "bundled",
                true,
                "Встроенный портативный компилятор C++ (zig c++)");
        }

        var bundledClang = FindBundledExecutable("llvm", "clang++");
        if (bundledClang is not null)
        {
            return new CompilerInfo(
                "zoon-cpp-bundled-clang",
                "Bundled Clang++",
                [LanguageId.Cpp],
                CompilerOrigin.BundledPortable,
                bundledClang,
                "bundled",
                true,
                "Встроенный портативный компилятор Clang++");
        }

        // Приоритет 2: системный компилятор (clang++, g++, zig)
        foreach (var candidate in new[] { "clang++", "g++", "zig" })
        {
            var path = FindExecutableInPath(candidate);
            if (path is not null)
            {
                return new CompilerInfo(
                    $"zoon-cpp-sys-{candidate}",
                    $"System {candidate}",
                    [LanguageId.Cpp],
                    CompilerOrigin.SystemInstalled,
                    path,
                    null,
                    true,
                    $"Обнаружен системный компилятор ({path}); портативный пакет можно доустановить в toolchains/{RuntimeIdentifier}");
            }
        }

        return new CompilerInfo(
            "zoon-cpp-missing",
            "C++ Compiler (Portable Zig/Clang)",
            [LanguageId.Cpp],
            CompilerOrigin.Missing,
            null,
            null,
            false,
            $"Разместите портативный zig/clang++ в {BundledToolchainsPath} или установите через менеджер тулчейнов (Этап 4)");
    }

    public CompilerInfo DiscoverCCompiler()
    {
        var bundledTcc = FindBundledExecutable("tcc", "tcc");
        if (bundledTcc is not null)
        {
            return new CompilerInfo(
                "zoon-c-bundled-tcc",
                "Bundled TinyCC (C)",
                [LanguageId.C],
                CompilerOrigin.BundledPortable,
                bundledTcc,
                "bundled",
                true,
                "Встроенный ультралёгкий компилятор C (TinyCC)");
        }

        var bundledZig = FindBundledExecutable("zig", "zig");
        if (bundledZig is not null)
        {
            return new CompilerInfo(
                "zoon-c-bundled-zig",
                "Bundled Clang/Zig C",
                [LanguageId.C],
                CompilerOrigin.BundledPortable,
                bundledZig,
                "bundled",
                true,
                "Встроенный портативный компилятор C (zig cc)");
        }

        foreach (var candidate in new[] { "clang", "gcc", "tcc", "zig" })
        {
            var path = FindExecutableInPath(candidate);
            if (path is not null)
            {
                return new CompilerInfo(
                    $"zoon-c-sys-{candidate}",
                    $"System {candidate}",
                    [LanguageId.C],
                    CompilerOrigin.SystemInstalled,
                    path,
                    null,
                    true,
                    $"Обнаружен системный компилятор C ({path})");
            }
        }

        return new CompilerInfo(
            "zoon-c-missing",
            "C Compiler (Portable TCC/Zig)",
            [LanguageId.C],
            CompilerOrigin.Missing,
            null,
            null,
            false,
            $"Разместите портативный tcc/zig в {BundledToolchainsPath} или установите через менеджер тулчейнов (Этап 4)");
    }

    public CompilerInfo DiscoverWebCompiler()
    {
        LanguageId[] webLangs =
        [
            LanguageId.TypeScript, LanguageId.TypeScriptReact,
            LanguageId.JavaScript, LanguageId.JavaScriptReact,
            LanguageId.Html, LanguageId.Css, LanguageId.Scss
        ];

        var bundledBun = FindBundledExecutable("bun", "bun");
        if (bundledBun is not null)
        {
            return new CompilerInfo(
                "zoon-web-bundled-bun",
                "Bundled Bun (TS/JS/Web)",
                webLangs,
                CompilerOrigin.BundledPortable,
                bundledBun,
                "bundled",
                true,
                "Встроенный рантайм и компилятор TS/JSX/CSS (Bun)");
        }

        var bundledEsbuild = FindBundledExecutable("esbuild", "esbuild");
        if (bundledEsbuild is not null)
        {
            return new CompilerInfo(
                "zoon-web-bundled-esbuild",
                "Bundled esbuild (TS/JS/CSS)",
                webLangs,
                CompilerOrigin.BundledPortable,
                bundledEsbuild,
                "bundled",
                true,
                "Встроенный высокоскоростной бандлер/компилятор Web (esbuild)");
        }

        foreach (var candidate in new[] { "bun", "esbuild", "node" })
        {
            var path = FindExecutableInPath(candidate);
            if (path is not null)
            {
                return new CompilerInfo(
                    $"zoon-web-sys-{candidate}",
                    $"System {candidate}",
                    webLangs,
                    CompilerOrigin.SystemInstalled,
                    path,
                    null,
                    true,
                    $"Обнаружен системный Web-рантайм ({path})");
            }
        }

        return new CompilerInfo(
            "zoon-web-missing",
            "Web Compiler (Portable Bun/esbuild)",
            webLangs,
            CompilerOrigin.Missing,
            null,
            null,
            false,
            $"Разместите портативный bun/esbuild в {BundledToolchainsPath} или установите через менеджер тулчейнов (Этап 4)");
    }

    private string? FindBundledExecutable(string subFolder, string baseName)
    {
        var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? $"{baseName}.exe" : baseName;
        var candidates = new[]
        {
            Path.Combine(BundledToolchainsPath, subFolder, exeName),
            Path.Combine(BundledToolchainsPath, subFolder, "bin", exeName),
            Path.Combine(BundledToolchainsPath, exeName),
            Path.Combine(UserToolchainsPath, subFolder, exeName),
            Path.Combine(UserToolchainsPath, subFolder, "bin", exeName),
            Path.Combine(UserToolchainsPath, exeName)
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindExecutableInPath(string baseName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var names = isWindows
            ? new[] { $"{baseName}.exe", $"{baseName}.cmd", $"{baseName}.bat", baseName }
            : new[] { baseName };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), name);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
                catch
                {
                    // Ignore malformed PATH entries
                }
            }
        }

        return null;
    }

    public static string DetectRid()
    {
        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
            : "linux";

        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64"
        };

        return $"{os}-{arch}";
    }
}

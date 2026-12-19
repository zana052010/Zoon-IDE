using System.Text.Json;
using Zoon.Sdk.Models;

namespace Zoon.Core.Workspace;

public sealed class ProjectDetector
{
    public WorkspaceAnalysis AnalyzeDirectory(string rootPath)
    {
        var name = Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = rootPath;
        }

        if (!Directory.Exists(rootPath))
        {
            return new WorkspaceAnalysis(rootPath, name, ProjectKind.Unknown, [], [], "main");
        }

        var stacks = new List<ProjectKind>();
        var profiles = new List<RunProfile>();

        // 1. C# / .NET detection (.slnx, .sln, .csproj)
        var csprojFiles = SafeEnumerate(rootPath, "*.csproj", 2).ToList();
        var slnFiles = SafeEnumerate(rootPath, "*.sln*", 1).ToList();
        if (csprojFiles.Count > 0 || slnFiles.Count > 0)
        {
            stacks.Add(ProjectKind.DotNetCSharp);
            profiles.Add(new RunProfile(
                "dotnet-build",
                "dotnet build",
                ProjectKind.DotNetCSharp,
                "dotnet",
                "build",
                rootPath,
                "Сборка .NET / C# проекта"));

            var firstCsproj = csprojFiles.FirstOrDefault();
            var runArgs = firstCsproj is not null
                ? $"run --project \"{Path.GetRelativePath(rootPath, firstCsproj)}\""
                : "run";

            profiles.Add(new RunProfile(
                "dotnet-run",
                "dotnet run",
                ProjectKind.DotNetCSharp,
                "dotnet",
                runArgs,
                rootPath,
                "Запуск .NET / C# приложения"));
        }

        // 2. C / C++ detection (CMakeLists.txt, Makefile, .c/.cpp)
        var cmakeFile = Path.Combine(rootPath, "CMakeLists.txt");
        var makeFile = Path.Combine(rootPath, "Makefile");
        var cppFiles = SafeEnumerate(rootPath, "*.cpp", 2).Concat(SafeEnumerate(rootPath, "*.c", 2)).Take(3).ToList();

        if (File.Exists(cmakeFile))
        {
            stacks.Add(ProjectKind.CppCMake);
            profiles.Add(new RunProfile(
                "cmake-configure-build",
                "CMake Build (with clangd)",
                ProjectKind.CppCMake,
                "cmake",
                "-B build -DCMAKE_EXPORT_COMPILE_COMMANDS=ON && cmake --build build",
                rootPath,
                "Сборка C/C++ через CMake с генерацией compile_commands.json"));
        }
        else if (File.Exists(makeFile))
        {
            stacks.Add(ProjectKind.CppMake);
            profiles.Add(new RunProfile(
                "make-build",
                "Make Build",
                ProjectKind.CppMake,
                "make",
                string.Empty,
                rootPath,
                "Сборка C/C++ через Makefile"));
        }
        else if (cppFiles.Count > 0)
        {
            stacks.Add(ProjectKind.CSingleFile);
            var target = Path.GetRelativePath(rootPath, cppFiles[0]);
            var compiler = target.EndsWith(".c", StringComparison.OrdinalIgnoreCase) ? "gcc" : "g++";
            profiles.Add(new RunProfile(
                "cpp-quick-run",
                $"{compiler} {target}",
                ProjectKind.CSingleFile,
                compiler,
                $"\"{target}\" -O2 -o zoon_out && ./zoon_out",
                rootPath,
                "Быстрая компиляция и запуск C/C++ файла"));
        }

        // 3. Full Web detection (package.json, index.html)
        var packageJsonPath = Path.Combine(rootPath, "package.json");
        var indexHtmlPath = Path.Combine(rootPath, "index.html");

        if (File.Exists(packageJsonPath))
        {
            stacks.Add(ProjectKind.WebNode);
            AddNpmScriptProfiles(packageJsonPath, rootPath, profiles);
        }
        else if (File.Exists(indexHtmlPath))
        {
            stacks.Add(ProjectKind.WebStatic);
            profiles.Add(new RunProfile(
                "web-live-server",
                "Live Preview (Static Web)",
                ProjectKind.WebStatic,
                "zoon",
                "live-preview",
                rootPath,
                "Локальный Live Server для HTML/CSS/JS"));
        }

        var primary = stacks.Count switch
        {
            0 => ProjectKind.Unknown,
            1 => stacks[0],
            _ => ProjectKind.MultiStack
        };

        var gitBranch = DetectGitBranch(rootPath);
        return new WorkspaceAnalysis(rootPath, name, primary, stacks, profiles, gitBranch);
    }

    private static void AddNpmScriptProfiles(string packageJsonPath, string rootPath, List<RunProfile> profiles)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (doc.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in scripts.EnumerateObject().Take(4))
                {
                    profiles.Add(new RunProfile(
                        $"npm-{prop.Name}",
                        $"npm run {prop.Name}",
                        ProjectKind.WebNode,
                        "npm",
                        $"run {prop.Name}",
                        rootPath,
                        prop.Value.GetString() ?? $"Запуск скрипта {prop.Name}"));
                }
            }
        }
        catch
        {
            profiles.Add(new RunProfile(
                "npm-dev",
                "npm run dev",
                ProjectKind.WebNode,
                "npm",
                "run dev",
                rootPath,
                "Запуск Web dev-сервера"));
        }
    }

    private static string DetectGitBranch(string rootPath)
    {
        try
        {
            var headPath = Path.Combine(rootPath, ".git", "HEAD");
            if (!File.Exists(headPath))
            {
                return "main";
            }

            var content = File.ReadAllText(headPath).Trim();
            const string refPrefix = "ref: refs/heads/";
            return content.StartsWith(refPrefix, StringComparison.Ordinal)
                ? content[refPrefix.Length..]
                : content[..Math.Min(7, content.Length)];
        }
        catch
        {
            return "main";
        }
    }

    private static IEnumerable<string> SafeEnumerate(string root, string pattern, int maxDepth)
    {
        var results = new List<string>();
        Walk(root, pattern, 0, maxDepth, results);
        return results;
    }

    private static void Walk(string dir, string pattern, int depth, int maxDepth, List<string> results)
    {
        if (depth > maxDepth)
        {
            return;
        }

        try
        {
            results.AddRange(Directory.EnumerateFiles(dir, pattern));
            if (depth == maxDepth)
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name is ".git" or "node_modules" or "bin" or "obj" or ".vs" or "dist" or "build")
                {
                    continue;
                }

                Walk(sub, pattern, depth + 1, maxDepth, results);
            }
        }
        catch
        {
            // Ignore unreadable directories
        }
    }
}

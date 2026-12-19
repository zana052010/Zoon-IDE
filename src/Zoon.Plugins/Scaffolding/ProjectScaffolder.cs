namespace Zoon.Plugins.Scaffolding;

public enum ProjectTemplateKind
{
    CSharpConsole = 0,
    CppCMake = 1,
    CCMake = 2,
    WebStudioApp = 3
}

public sealed record ProjectTemplateDescriptor(
    ProjectTemplateKind Kind,
    string DisplayName,
    string StackLabel,
    string Description);

public sealed record ScaffoldResult(string ProjectDirectory, string EntryFilePath, IReadOnlyList<string> CreatedFiles);

/// <summary>
/// Мастер создания проектов Zoon IDE для всех 4 целевых стеков (C# .NET 10, C++20 CMake, C17 CMake, Full Web).
/// </summary>
public sealed class ProjectScaffolder
{
    public static IReadOnlyList<ProjectTemplateDescriptor> Templates { get; } =
    [
        new(ProjectTemplateKind.CSharpConsole, "C# Console App (.NET 10)", "C# / Roslyn", "Готовый проект .NET 10 с Program.cs и .csproj"),
        new(ProjectTemplateKind.CppCMake, "C++20 CMake Application", "C++ / Clang / CMake", "Проект CMakeLists.txt + src/main.cpp с поддержкой clangd"),
        new(ProjectTemplateKind.CCMake, "C17 Systems Application", "C / Clang / CMake", "Проект C17 с CMakeLists.txt + src/main.c"),
        new(ProjectTemplateKind.WebStudioApp, "Full Web Studio App (TS + HTML + CSS)", "Web / Live Server", "Готовое веб-приложение с index.html, style.css, main.ts, api.http и package.json")
    ];

    public ScaffoldResult CreateProject(string parentDirectory, string projectName, ProjectTemplateKind kind)
    {
        var safeName = SanitizeName(projectName);
        var projectDir = Path.Combine(Path.GetFullPath(parentDirectory), safeName);
        Directory.CreateDirectory(projectDir);

        var created = new List<string>();
        string entryFile;

        switch (kind)
        {
            case ProjectTemplateKind.CSharpConsole:
            {
                var csproj = Path.Combine(projectDir, $"{safeName}.csproj");
                var programCs = Path.Combine(projectDir, "Program.cs");

                File.WriteAllText(csproj, $"""
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <OutputType>Exe</OutputType>
                        <TargetFramework>net10.0</TargetFramework>
                        <ImplicitUsings>enable</ImplicitUsings>
                        <Nullable>enable</Nullable>
                      </PropertyGroup>
                    </Project>
                    """);

                File.WriteAllText(programCs, $$"""
                    using System;

                    namespace {{safeName}};

                    public static class Program
                    {
                        public static void Main(string[] args)
                        {
                            Console.WriteLine("Hello from {{safeName}} in Zoon IDE (.NET 10)!");
                        }
                    }
                    """);

                created.AddRange([csproj, programCs]);
                entryFile = programCs;
                break;
            }

            case ProjectTemplateKind.CppCMake:
            {
                var srcDir = Path.Combine(projectDir, "src");
                Directory.CreateDirectory(srcDir);
                var cmake = Path.Combine(projectDir, "CMakeLists.txt");
                var mainCpp = Path.Combine(srcDir, "main.cpp");

                File.WriteAllText(cmake, $$"""
                    cmake_minimum_required(VERSION 3.20)
                    project({{safeName}} LANGUAGES CXX)
                    set(CMAKE_CXX_STANDARD 20)
                    set(CMAKE_CXX_STANDARD_REQUIRED ON)
                    set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

                    add_executable({{safeName}} src/main.cpp)
                    """);

                File.WriteAllText(mainCpp, $$"""
                    #include <iostream>
                    #include <vector>

                    int main() {
                        std::vector<const char*> features = {"C++20", "CMake", "Zoon IDE"};
                        for (const auto* f : features) {
                            std::cout << "[{{safeName}}] " << f << '\n';
                        }
                        return 0;
                    }
                    """);

                created.AddRange([cmake, mainCpp]);
                entryFile = mainCpp;
                break;
            }

            case ProjectTemplateKind.CCMake:
            {
                var srcDir = Path.Combine(projectDir, "src");
                Directory.CreateDirectory(srcDir);
                var cmake = Path.Combine(projectDir, "CMakeLists.txt");
                var mainC = Path.Combine(srcDir, "main.c");

                File.WriteAllText(cmake, $$"""
                    cmake_minimum_required(VERSION 3.20)
                    project({{safeName}} LANGUAGES C)
                    set(CMAKE_C_STANDARD 17)
                    set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

                    add_executable({{safeName}} src/main.c)
                    """);

                File.WriteAllText(mainC, $$"""
                    #include <stdio.h>

                    int main(void) {
                        printf("[{{safeName}}] Ready in Zoon IDE (C17)\n");
                        return 0;
                    }
                    """);

                created.AddRange([cmake, mainC]);
                entryFile = mainC;
                break;
            }

            default:
            {
                var srcDir = Path.Combine(projectDir, "src");
                Directory.CreateDirectory(srcDir);

                var indexHtml = Path.Combine(projectDir, "index.html");
                var styleCss = Path.Combine(srcDir, "style.css");
                var mainTs = Path.Combine(srcDir, "main.ts");
                var pkgJson = Path.Combine(projectDir, "package.json");
                var apiHttp = Path.Combine(projectDir, "api.http");

                File.WriteAllText(indexHtml, $$"""
                    <!DOCTYPE html>
                    <html lang="en">
                    <head>
                      <meta charset="UTF-8" />
                      <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                      <title>{{safeName}}</title>
                      <link rel="stylesheet" href="src/style.css" />
                    </head>
                    <body>
                      <main class="glass-panel">
                        <h1>{{safeName}}</h1>
                        <p>Created with Zoon Web Studio.</p>
                      </main>
                      <script type="module" src="src/main.ts"></script>
                    </body>
                    </html>
                    """);

                File.WriteAllText(styleCss, """
                    :root {
                      --bg: #0a0a0a;
                      --glass: rgba(24, 24, 24, 0.65);
                      --rim: rgba(255, 255, 255, 0.22);
                    }

                    body {
                      margin: 0;
                      background: var(--bg);
                      color: #e5e5e5;
                      font-family: Inter, system-ui, sans-serif;
                      display: grid;
                      place-items: center;
                      min-height: 100vh;
                    }

                    .glass-panel {
                      background: var(--glass);
                      border: 1px solid var(--rim);
                      border-radius: 22px;
                      padding: 28px 36px;
                    }
                    """);

                File.WriteAllText(mainTs, $$"""
                    const appName: string = "{{safeName}}";
                    console.log(`[zoon-web] ${appName} initialized`);
                    """);

                File.WriteAllText(pkgJson, $$"""
                    {
                      "name": "{{safeName.ToLowerInvariant()}}",
                      "version": "1.0.0",
                      "private": true,
                      "scripts": {
                        "dev": "vite",
                        "build": "tsc && vite build"
                      }
                    }
                    """);

                File.WriteAllText(apiHttp, """
                    @host = http://127.0.0.1:5173

                    ### Health Check
                    GET {{host}}/__zoon/health
                    Accept: application/json
                    """);

                created.AddRange([indexHtml, styleCss, mainTs, pkgJson, apiHttp]);
                entryFile = indexHtml;
                break;
            }
        }

        return new ScaffoldResult(projectDir, entryFile, created);
    }

    private static string SanitizeName(string raw)
    {
        var chars = raw.Trim().Where(c => char.IsLetterOrDigit(c) || c is '_' or '-').ToArray();
        return chars.Length > 0 ? new string(chars) : "ZoonProject";
    }
}

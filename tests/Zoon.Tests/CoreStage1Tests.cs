using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Zoon.Core.Commands;
using Zoon.Core.DependencyInjection;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Core.Languages;
using Zoon.Core.Settings;
using Zoon.Core.Toolchains;
using Zoon.Core.Workspace;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Tests;

public sealed class CoreStage1Tests
{
    [Fact]
    public void EventBus_PublishAndUnsubscribe_WorksCorrectly()
    {
        var bus = new EventBus();
        var received = new List<string>();

        var sub = bus.Subscribe<StatusMessageEvent>(e => received.Add(e.Message));
        bus.Publish(new StatusMessageEvent("Ready"));
        sub.Dispose();
        bus.Publish(new StatusMessageEvent("Ignored"));

        Assert.Single(received);
        Assert.Equal("Ready", received[0]);
    }

    [Theory]
    [InlineData("Program.cs", LanguageId.CSharp, "roslyn")]
    [InlineData("engine.cpp", LanguageId.Cpp, "clangd")]
    [InlineData("kernel.c", LanguageId.C, "clangd")]
    [InlineData("App.tsx", LanguageId.TypeScriptReact, "typescript-language-server")]
    [InlineData("agent.ts", LanguageId.TypeScript, "typescript-language-server")]
    [InlineData("index.html", LanguageId.Html, "vscode-html-language-server")]
    [InlineData("theme.css", LanguageId.Css, "vscode-css-language-server")]
    [InlineData("package.json", LanguageId.Json, "vscode-json-language-server")]
    [InlineData("CMakeLists.txt", LanguageId.CMake, "cmake-language-server")]
    [InlineData("api.http", LanguageId.Http, "zoon-http")]
    public void FileLanguageClassifier_MapsAllSupportedStacks(string fileName, LanguageId expectedId, string expectedEngine)
    {
        var descriptor = FileLanguageClassifier.Classify(fileName);

        Assert.Equal(expectedId, descriptor.Id);
        Assert.Equal(expectedEngine, descriptor.LspEngine);
    }

    [Fact]
    public void ProjectDetector_DetectsMultiStackWorkspace_CSharp_Cpp_Web()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"zoon_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            File.WriteAllText(Path.Combine(tempDir, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.20)");
            File.WriteAllText(Path.Combine(tempDir, "package.json"), """{"name":"web","scripts":{"dev":"vite","build":"vite build"}}""");

            var detector = new ProjectDetector();
            var analysis = detector.AnalyzeDirectory(tempDir);

            Assert.Equal(ProjectKind.MultiStack, analysis.PrimaryKind);
            Assert.Contains(ProjectKind.DotNetCSharp, analysis.DetectedStacks);
            Assert.Contains(ProjectKind.CppCMake, analysis.DetectedStacks);
            Assert.Contains(ProjectKind.WebNode, analysis.DetectedStacks);
            Assert.Contains(analysis.RunProfiles, p => p.Id == "dotnet-build");
            Assert.Contains(analysis.RunProfiles, p => p.Id == "cmake-configure-build");
            Assert.Contains(analysis.RunProfiles, p => p.Id == "npm-dev");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DocumentService_OpensEditsAndSavesRealFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"zoon_doc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var filePath = Path.Combine(tempDir, "main.c");
            await File.WriteAllTextAsync(filePath, "int main(void) { return 0; }", ct);

            var bus = new EventBus();
            var workspace = new WorkspaceService(new ProjectDetector(), bus);
            workspace.OpenDirectory(tempDir);

            var node = workspace.EnumerateAllFiles().Single();
            var docs = new DocumentService(bus);

            var opened = await docs.OpenAsync(node, ct);
            Assert.False(opened.IsDirty);
            Assert.Equal(LanguageId.C, opened.Language.Id);

            docs.UpdateContent(opened, "int main(void) { return 42; }");
            Assert.True(opened.IsDirty);

            await docs.SaveAsync(opened, ct);
            Assert.False(opened.IsDirty);
            Assert.Equal("int main(void) { return 42; }", await File.ReadAllTextAsync(filePath, ct));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ToolchainManager_PrioritizesBundledPortableCompilersOverSystem()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zoon_tc_{Guid.NewGuid():N}");
        var rid = ToolchainManager.DetectRid();
        var exeExt = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : string.Empty;

        try
        {
            var zigPath = Path.Combine(tempRoot, rid, "zig", $"zig{exeExt}");
            var bunPath = Path.Combine(tempRoot, rid, "bun", $"bun{exeExt}");
            Directory.CreateDirectory(Path.GetDirectoryName(zigPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(bunPath)!);
            File.WriteAllText(zigPath, string.Empty);
            File.WriteAllText(bunPath, string.Empty);

            var manager = new ToolchainManager(bundledRootDirectory: tempRoot, userToolchainsDirectory: Path.Combine(tempRoot, "user"));

            var csharp = manager.DiscoverCSharpCompiler();
            var cpp = manager.DiscoverCppCompiler();
            var c = manager.DiscoverCCompiler();
            var web = manager.DiscoverWebCompiler();

            Assert.Equal(CompilerOrigin.EmbeddedInProcess, csharp.Origin);
            Assert.True(csharp.IsReady);

            Assert.Equal(CompilerOrigin.BundledPortable, cpp.Origin);
            Assert.Equal(zigPath, cpp.ExecutablePath);

            Assert.Equal(CompilerOrigin.BundledPortable, c.Origin);
            Assert.Equal(zigPath, c.ExecutablePath);

            Assert.Equal(CompilerOrigin.BundledPortable, web.Origin);
            Assert.Equal(bunPath, web.ExecutablePath);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CommandRegistry_FuzzySearchRanksBestMatchesFirst()
    {
        var registry = new CommandRegistry();
        registry.Register(new ZoonCommand("file.save", "Save File", "File", "Ctrl+S", _ => Task.CompletedTask));
        registry.Register(new ZoonCommand("view.terminal", "Toggle Terminal", "View", "Ctrl+`", _ => Task.CompletedTask));
        registry.Register(new ZoonCommand("ai.ask", "Focus AI Agent", "AI", "Ctrl+L", _ => Task.CompletedTask));

        var results = registry.Search("trm");

        Assert.Single(results);
        Assert.Equal("view.terminal", results[0].Id);
    }

    [Fact]
    public void SettingsService_SavesAndReloadsJsonConfig()
    {
        var tempConfig = Path.Combine(Path.GetTempPath(), $"zoon_cfg_{Guid.NewGuid():N}");

        try
        {
            var service = new SettingsService(tempConfig);
            service.Current.EditorFontSize = 15.0;
            service.Current.LiquidGlassIntensity = 0.92;
            service.Current.AiModel = "deepseek-coder";
            service.Save();

            var reloaded = new SettingsService(tempConfig).Load();
            Assert.Equal(15.0, reloaded.EditorFontSize);
            Assert.Equal(0.92, reloaded.LiquidGlassIntensity);
            Assert.Equal("deepseek-coder", reloaded.AiModel);
        }
        finally
        {
            if (Directory.Exists(tempConfig))
            {
                Directory.Delete(tempConfig, recursive: true);
            }
        }
    }

    [Fact]
    public void ServiceCollection_AddZoonCore_ResolvesAllCoreServices()
    {
        var provider = new ServiceCollection()
            .AddZoonCore()
            .BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IEventBus>());
        Assert.NotNull(provider.GetRequiredService<SettingsService>());
        Assert.NotNull(provider.GetRequiredService<ToolchainManager>());
        Assert.NotNull(provider.GetRequiredService<WorkspaceService>());
        Assert.NotNull(provider.GetRequiredService<DocumentService>());
        Assert.NotNull(provider.GetRequiredService<CommandRegistry>());
        Assert.NotNull(provider.GetRequiredService<IAiProvider>());
    }
}

using System.Text;
using Xunit;
using Zoon.Compilers.Cpp;
using Zoon.Compilers.CSharp;
using Zoon.Compilers.Diagnostics;
using Zoon.Compilers.Orchestration;
using Zoon.Compilers.Toolchains;
using Zoon.Compilers.Web;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Core.Toolchains;
using Zoon.Core.Workspace;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;
using Avalonia.Input;
using Zoon.Terminal.Ansi;
using Zoon.Terminal.Controls;
using Zoon.Terminal.Emulation;
using Zoon.Terminal.Pty;

namespace Zoon.Tests;

public sealed class Stage4CompilersAndTerminalTests
{
    private static string CreateTempBuildDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "zoon-stage4-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task InProcessRoslynCompiler_CompilesAndExecutesCSharpInCollectibleContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var compiler = new InProcessRoslynCompiler(new ToolchainManager());
        var outDir = CreateTempBuildDir();

        try
        {
            const string source = """
                using System;
                Console.WriteLine("ZOON_ROSLYN_14_OK:" + (21 * 2));
                """;

            var result = await compiler.CompileAsync(new CompilationRequest(
                LanguageId.CSharp,
                "virtual://zoon/Program.cs",
                source,
                outDir,
                RunAfterCompile: true), ct);

            Assert.True(result.Success, result.StandardError);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("ZOON_ROSLYN_14_OK:42", result.StandardOutput);
            Assert.NotNull(result.ArtifactPath);
            Assert.True(File.Exists(result.ArtifactPath));
            Assert.Empty(result.Diagnostics);
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task InProcessRoslynCompiler_CompilesClassLibraryWithoutMainWhenBuildOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        var compiler = new InProcessRoslynCompiler(new ToolchainManager());
        var outDir = CreateTempBuildDir();

        try
        {
            const string source = """
                namespace Demo;
                public sealed record Vector2(double X, double Y);
                """;

            var result = await compiler.CompileAsync(new CompilationRequest(
                LanguageId.CSharp,
                "virtual://zoon/Vector2.cs",
                source,
                outDir,
                RunAfterCompile: false), ct);

            Assert.True(result.Success, result.StandardError);
            Assert.NotNull(result.ArtifactPath);
            Assert.True(File.Exists(result.ArtifactPath));
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task InProcessRoslynCompiler_ReportsExactLineAndCodeOnSyntaxError()
    {
        var ct = TestContext.Current.CancellationToken;
        var compiler = new InProcessRoslynCompiler(new ToolchainManager());
        var outDir = CreateTempBuildDir();

        try
        {
            const string broken = """
                using System;
                public static class Broken
                {
                    public static void Main()
                    {
                        int x = "not_an_int";
                    }
                }
                """;

            var result = await compiler.CompileAsync(new CompilationRequest(
                LanguageId.CSharp,
                "virtual://zoon/Broken.cs",
                broken,
                outDir,
                RunAfterCompile: true), ct);

            Assert.False(result.Success);
            Assert.NotEmpty(result.Diagnostics);
            Assert.Contains(result.Diagnostics, d => d.Code == "CS0029" && d.Line == 6 && d.Severity == DiagnosticSeverity.Error);
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task CppToolchainCompiler_CompilesAndExecutesRealCAndCppAndParsesErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var toolchains = new ToolchainManager();
        var compiler = new CppToolchainCompiler(toolchains);
        var outDir = CreateTempBuildDir();

        try
        {
            if (toolchains.DiscoverCCompiler().IsReady)
            {
                const string cCode = """
                    #include <stdio.h>
                    int main(void) {
                        printf("ZOON_C17_OK:%d\n", 7 * 6);
                        return 0;
                    }
                    """;

                var cRes = await compiler.CompileAsync(new CompilationRequest(
                    LanguageId.C, "virtual://zoon/hello.c", cCode, outDir, RunAfterCompile: true), ct);

                Assert.True(cRes.Success, cRes.StandardError);
                Assert.Contains("ZOON_C17_OK:42", cRes.StandardOutput);
            }

            if (toolchains.DiscoverCppCompiler().IsReady)
            {
                const string cppCode = """
                    #include <iostream>
                    int main() {
                        std::cout << "ZOON_CPP20_OK" << std::endl;
                        return 0;
                    }
                    """;

                var cppRes = await compiler.CompileAsync(new CompilationRequest(
                    LanguageId.Cpp, "virtual://zoon/engine.cpp", cppCode, outDir, RunAfterCompile: true), ct);

                Assert.True(cppRes.Success, cppRes.StandardError);
                Assert.Contains("ZOON_CPP20_OK", cppRes.StandardOutput);

                const string brokenCpp = """
                    #include <iostream>
                    int main() {
                        std::cout << undeclared_zoon_var << std::endl;
                        return 0;
                    }
                    """;

                var brokenRes = await compiler.CompileAsync(new CompilationRequest(
                    LanguageId.Cpp, "virtual://zoon/broken.cpp", brokenCpp, outDir, RunAfterCompile: true), ct);

                Assert.False(brokenRes.Success);
                Assert.NotEmpty(brokenRes.Diagnostics);
                Assert.Contains(brokenRes.Diagnostics, d => d.Line == 3 && d.FilePath == "virtual://zoon/broken.cpp");
            }
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task WebToolchainCompiler_ValidatesJsonRunsJsAndDetectsBraceErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var compiler = new WebToolchainCompiler(new ToolchainManager());
        var outDir = CreateTempBuildDir();

        try
        {
            // 1. Valid JSON
            var validJson = await compiler.CompileAsync(new CompilationRequest(
                LanguageId.Json, "virtual://zoon/package.json", "{\"name\":\"zoon\",\"ok\":true}", outDir), ct);
            Assert.True(validJson.Success);
            Assert.Empty(validJson.Diagnostics);

            // 2. Broken JSON with exact diagnostic
            var badJson = await compiler.CompileAsync(new CompilationRequest(
                LanguageId.Json, "virtual://zoon/bad.json", "{\n  \"name\": \"zoon\",\n  \"broken\": }\n", outDir), ct);
            Assert.False(badJson.Success);
            Assert.Contains(badJson.Diagnostics, d => d.Code == "JSON001" && d.Line == 3);

            // 3. Broken CSS detects unbalanced brace
            var badCss = await compiler.CompileAsync(new CompilationRequest(
                LanguageId.Css, "virtual://zoon/theme.css", ".glass {\n  opacity: 0.6;\n", outDir), ct);
            Assert.False(badCss.Success);
            Assert.Contains(badCss.Diagnostics, d => d.Code == "WEB001" && d.Line == 1);

            // 4. Executable JavaScript
            var jsRun = await compiler.CompileAsync(new CompilationRequest(
                LanguageId.JavaScript, "virtual://zoon/script.js", "console.log('ZOON_WEB_OK:' + (20 + 22));", outDir, RunAfterCompile: true), ct);
            Assert.True(jsRun.Success, jsRun.StandardError);
        }
        finally
        {
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public void CompilerDiagnosticParser_ParsesMsBuildGccClangTscAndEsbuild()
    {
        const string sample = """
            src/Program.cs(12,5): error CS1002: ; expected [/proj/App.csproj]
            src/app.ts:7:14 - error TS2304: Cannot find name 'glassPanel'.
            native/engine.cpp:19:9: error: use of undeclared identifier 'foo'
            native/engine.cpp:25:1: warning: unused variable 'bar'
            ✘ [ERROR] Expected ";" but found "return"
                src/App.tsx:42:3:
            """;

        var items = CompilerDiagnosticParser.Parse(sample, "Multi");
        Assert.Equal(5, items.Count);

        Assert.Equal("CS1002", items[0].Code);
        Assert.Equal(12, items[0].Line);
        Assert.Equal(5, items[0].Column);

        Assert.Equal("TS2304", items[1].Code);
        Assert.Equal(7, items[1].Line);
        Assert.Equal(14, items[1].Column);

        Assert.Equal("native/engine.cpp", items[2].FilePath);
        Assert.Equal(DiagnosticSeverity.Error, items[2].Severity);
        Assert.Equal(19, items[2].Line);

        Assert.Equal(DiagnosticSeverity.Warning, items[3].Severity);
        Assert.Equal(25, items[3].Line);

        Assert.Equal("src/App.tsx", items[4].FilePath);
        Assert.Equal(42, items[4].Line);
        Assert.Equal(3, items[4].Column);
    }

    [Fact]
    public async Task CompilerOrchestrator_PublishesDiagnosticsToEventBus()
    {
        var ct = TestContext.Current.CancellationToken;
        var eventBus = new EventBus();
        var toolchains = new ToolchainManager();
        var orchestrator = new CompilerOrchestrator(
            new InProcessRoslynCompiler(toolchains),
            new CppToolchainCompiler(toolchains),
            new WebToolchainCompiler(toolchains),
            eventBus);

        IReadOnlyList<DiagnosticItem>? published = null;
        using var sub = eventBus.Subscribe<DiagnosticsUpdatedEvent>(e => published = e.Diagnostics);

        var ws = new WorkspaceService(new ProjectDetector(), eventBus);
        ws.LoadStarterWorkspace();
        var docs = new DocumentService(eventBus);
        var programNode = ws.EnumerateAllFiles().First(f => f.Name == "Program.cs");
        var doc = await docs.OpenAsync(programNode, ct);
        docs.UpdateContent(doc, "public class X { void M() { missing_symbol(); } }");

        var result = await orchestrator.CompileDocumentAsync(doc, runAfterCompile: false, ct);
        Assert.False(result.Success);
        Assert.NotNull(published);
        Assert.NotEmpty(published!);
    }

    [Fact]
    public void PortableToolchainInstaller_BuildsValidCrossPlatformPackageSpecs()
    {
        var installer = new PortableToolchainInstaller(new ToolchainManager());
        var zig = installer.GetPackageSpec(PortableToolchainPackage.ZigCpp);
        var bun = installer.GetPackageSpec(PortableToolchainPackage.BunWeb);

        Assert.StartsWith("https://ziglang.org/download/", zig.DownloadUrl);
        Assert.StartsWith("https://github.com/oven-sh/bun/releases/latest/download/", bun.DownloadUrl);
        Assert.Contains("zig", zig.ExecutableName);
        Assert.Contains("bun", bun.ExecutableName);
    }

    [Fact]
    public void AnsiTextParser_ParsesSgrTonesOscTitleCarriageReturnAndClearScreen()
    {
        var parser = new AnsiTextParser();
        var lines = new List<ParsedTerminalLine>();
        string? title = null;
        var cleared = false;

        parser.LineCompleted += lines.Add;
        parser.TitleChanged += t => title = t;
        parser.ScreenCleared += () => cleared = true;

        parser.Feed("\x1b]0;zoon-shell\x07");
        parser.Feed("\x1b[1mhello\x1b[0m\r\n");
        parser.Feed("\x1b[31merror line\x1b[0m\n");
        parser.Feed("progress 50%\rprogress 100%\n");
        parser.Feed("\x1b[2Jafter clear\n");

        Assert.Equal("zoon-shell", title);
        Assert.True(cleared);
        Assert.Equal(4, lines.Count);
        Assert.Equal("hello", lines[0].Text);
        Assert.Equal("error line", lines[1].Text);
        Assert.Equal("progress 100%", lines[2].Text);
        Assert.Equal("after clear", lines[3].Text);
    }

    [Fact]
    public async Task PtySessionFactory_StartsRealInteractivePtyAndExecutesCommands()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new PtySessionFactory();
        using var session = factory.CreateAndStart(new PtyStartOptions(Environment.CurrentDirectory, Columns: 100, Rows: 24));

        var captured = new StringBuilder();
        var markerFound = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        session.OutputReceived += chunk =>
        {
            lock (captured)
            {
                captured.Append(chunk);
                if (AnsiTextParser.StripAnsi(captured.ToString()).Contains("ZOON_PTY_READY_42", StringComparison.Ordinal))
                {
                    markerFound.TrySetResult(true);
                }
            }
        };

        Assert.True(session.IsRunning);
        session.Resize(120, 32);
        session.WriteLine("test -t 0 && echo ZOON_IS_TTY; echo ZOON_PTY_READY_42");

        var completed = await Task.WhenAny(markerFound.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
        Assert.Same(markerFound.Task, completed);

        string fullText;
        lock (captured)
        {
            fullText = AnsiTextParser.StripAnsi(captured.ToString());
        }

        Assert.Contains("ZOON_PTY_READY_42", fullText);
        if (session.IsNativePty && !OperatingSystem.IsWindows())
        {
            Assert.Contains("ZOON_IS_TTY", fullText);
            // With POSIX_SPAWN_SETSID + addopen(slavePath, O_RDWR) the child acquires a real ctty (no job control error)
            Assert.DoesNotContain("cannot set terminal process group", fullText);
        }
    }

    [Fact]
    public void Vt100Emulator_HandlesCursorMovementColorsAltScreenAndPaletteModes()
    {
        var buffer = new TerminalBuffer(columns: 40, rows: 6);
        var emu = new Vt100Emulator(buffer);
        string? title = null;
        emu.TitleChanged += t => title = t;

        emu.Feed("\x1b]0;zoon-term\x07");
        emu.Feed("\x1b[32mPASS\x1b[0m \x1b[1;36mZoon\x1b[0m\r\nline2");

        Assert.Equal("zoon-term", title);
        var (rows, _, _, _, _, _) = buffer.CaptureSnapshot(0);
        Assert.Equal('P', rows[0][0].Character);
        Assert.Equal(TerminalColorKind.Indexed16, rows[0][0].Foreground.Kind);
        Assert.Equal((byte)2, rows[0][0].Foreground.R); // Green

        // Verify pastel vs strict monochrome resolution
        var pastelGreen = TerminalPalette.ResolveForeground(rows[0][0].Foreground, TerminalCellFlags.None, monochromeMode: false);
        Assert.True(pastelGreen.G > pastelGreen.R);
        Assert.True(Math.Max(pastelGreen.R, Math.Max(pastelGreen.G, pastelGreen.B)) - Math.Min(pastelGreen.R, Math.Min(pastelGreen.G, pastelGreen.B)) <= 45);

        var monoGreen = TerminalPalette.ResolveForeground(rows[0][0].Foreground, TerminalCellFlags.None, monochromeMode: true);
        Assert.Equal(monoGreen.R, monoGreen.G);
        Assert.Equal(monoGreen.G, monoGreen.B);

        // Alternate screen (?1049h / ?1049l) preserves main buffer cleanly (like vim / htop)
        emu.Feed("\x1b[?1049h\x1b[2;3HALT_TUI");
        Assert.True(buffer.IsAlternateScreen);
        Assert.Contains("ALT_TUI", buffer.GetAllText());

        emu.Feed("\x1b[?1049l");
        Assert.False(buffer.IsAlternateScreen);
        var restored = buffer.GetAllText();
        Assert.Contains("PASS Zoon", restored);
        Assert.DoesNotContain("ALT_TUI", restored);
    }

    [Fact]
    public void TerminalBuffer_SearchSelectionAndLinkDetection_WorkAccurately()
    {
        var buffer = new TerminalBuffer(columns: 80, rows: 8);
        var emu = new Vt100Emulator(buffer);

        emu.Feed("Local server: http://localhost:5173/app\r\n");
        emu.Feed("Error at src/App.tsx:42:7 in Zoon\r\n");
        emu.Feed("Build failed: native/Program.cs(9,27)\r\n");

        // Search across buffer
        var matches = buffer.Search("zoon");
        Assert.Single(matches);
        Assert.Equal(1, matches[0].BufferRow);

        // Extract selected text
        var selected = buffer.ExtractText(new TerminalCellPosition(1, 9), new TerminalCellPosition(1, 24));
        Assert.Equal("src/App.tsx:42:7", selected);

        // URL link detection
        var urlLink = buffer.DetectLinkAt(0, 20);
        Assert.NotNull(urlLink);
        Assert.Equal(TerminalLinkKind.Url, urlLink!.Kind);
        Assert.Equal("http://localhost:5173/app", urlLink.Target);

        // File:line:col link detection
        var tsLink = buffer.DetectLinkAt(1, 14);
        Assert.NotNull(tsLink);
        Assert.Equal(TerminalLinkKind.FilePath, tsLink!.Kind);
        Assert.Equal("src/App.tsx", tsLink.Target);
        Assert.Equal(42, tsLink.Line);
        Assert.Equal(7, tsLink.Column);

        // MSBuild path(line,col) link detection
        var csLink = buffer.DetectLinkAt(2, 20);
        Assert.NotNull(csLink);
        Assert.Equal(TerminalLinkKind.FilePath, csLink!.Kind);
        Assert.Equal("native/Program.cs", csLink.Target);
        Assert.Equal(9, csLink.Line);
        Assert.Equal(27, csLink.Column);
    }

    [Fact]
    public async Task ZoonBuiltInShellSession_ExecutesCrossPlatformCommandsAndLineEditing()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempBuildDir();

        try
        {
            var factory = new PtySessionFactory(new ToolchainManager());
            var buffer = new TerminalBuffer(100, 20);
            var emu = new Vt100Emulator(buffer);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var shell = factory.CreateAndStart(
                new PtyStartOptions(tempDir, ShellKind: TerminalShellKind.ZoonBuiltIn),
                onOutput: chunk =>
                {
                    emu.Feed(chunk);
                    if (buffer.GetAllText().Contains("ZOON_SHELL_DONE_99", StringComparison.Ordinal))
                    {
                        done.TrySetResult(true);
                    }
                });

            Assert.Equal(TerminalShellKind.ZoonBuiltIn, shell.ShellKind);
            Assert.Equal("zoon-sh", shell.ShellName);

            // Test interactive editing (backspace fixes typo "echx" -> "echo"), export, touch, cat, ls, toolchains
            shell.Write("export ZOON_TEST=99\r");
            shell.Write("touch demo.txt\r");
            shell.Write("echx\x7fo ZOON_SHELL_DONE_$ZOON_TEST\r");

            var completed = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromSeconds(4), ct));
            Assert.Same(done.Task, completed);

            var all = buffer.GetAllText();
            Assert.Contains("Zoon Shell", all);
            Assert.Contains("ZOON_SHELL_DONE_99", all);
            Assert.True(File.Exists(Path.Combine(tempDir, "demo.txt")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ZoonTerminalControl_EncodesVt100KeyboardSequencesCorrectly()
    {
        Assert.Equal("\x1b[A", ZoonTerminalControl.EncodeKeyToVt100(Key.Up, KeyModifiers.None, appCursorKeys: false));
        Assert.Equal("\x1bOA", ZoonTerminalControl.EncodeKeyToVt100(Key.Up, KeyModifiers.None, appCursorKeys: true));
        Assert.Equal("\x03", ZoonTerminalControl.EncodeKeyToVt100(Key.C, KeyModifiers.Control, appCursorKeys: false));
        Assert.Equal("\x0c", ZoonTerminalControl.EncodeKeyToVt100(Key.L, KeyModifiers.Control, appCursorKeys: false));
        Assert.Equal("\x7f", ZoonTerminalControl.EncodeKeyToVt100(Key.Back, KeyModifiers.None, appCursorKeys: false));
        Assert.Equal("\r", ZoonTerminalControl.EncodeKeyToVt100(Key.Enter, KeyModifiers.None, appCursorKeys: false));
    }
}

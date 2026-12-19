using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Zoon.Core.Ai;
using Zoon.Core.Commands;
using Zoon.Core.DependencyInjection;
using Zoon.Core.Workspace;
using Zoon.Debugger.Protocol;
using Zoon.Debugger.Session;
using Zoon.Editor.Margins;
using Zoon.Git.Services;
using Zoon.Lsp.Cpp;
using Zoon.Lsp.CSharp;
using Zoon.Lsp.JsonRpc;
using Zoon.Lsp.Web;
using Zoon.Plugins.Loader;
using Zoon.Plugins.Packages;
using Zoon.Plugins.Scaffolding;
using Zoon.Plugins.Testing;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;
using Zoon.WebStudio.Colors;
using Zoon.WebStudio.Emmet;
using Zoon.WebStudio.Http;
using Zoon.WebStudio.LiveServer;

namespace Zoon.Tests;

public sealed class Stages5To8IntegrationTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"zoon-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ==================== STAGE 5: JSON-RPC 2.0, ROSLYN LSP, CLANGD & WEB ====================

    [Fact]
    public async Task Stage5_JsonRpcConnection_RoundTripsRequestAndNotificationOverPipes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var serverIn = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientOut = new AnonymousPipeClientStream(PipeDirection.Out, serverIn.ClientSafePipeHandle);
        using var clientIn = new AnonymousPipeServerStream(PipeDirection.In);
        using var serverOut = new AnonymousPipeClientStream(PipeDirection.Out, clientIn.ClientSafePipeHandle);

        using var rpc = new JsonRpcConnection(clientIn, clientOut);
        string? receivedNotification = null;
        rpc.NotificationReceived += (method, _) => receivedNotification = method;
        rpc.StartReading();

        // Simulate LSP server responder in background
        var serverTask = Task.Run(async () =>
        {
            var buf = new byte[4096];
            var read = await serverIn.ReadAsync(buf, ct);
            var reqText = Encoding.UTF8.GetString(buf, 0, read);
            Assert.Contains("textDocument/hover", reqText);

            var notifFrame = JsonRpcConnection.FrameJsonPayload(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "textDocument/publishDiagnostics",
                ["params"] = new JsonObject { ["uri"] = "file:///test.cpp" }
            });
            await serverOut.WriteAsync(notifFrame, ct);

            var respFrame = JsonRpcConnection.FrameJsonPayload(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["result"] = new JsonObject { ["contents"] = "int main()" }
            });
            await serverOut.WriteAsync(respFrame, ct);
            await serverOut.FlushAsync(ct);
        }, ct);

        var res = await rpc.SendRequestAsync("textDocument/hover", new { line = 0, character = 4 }, ct);
        await serverTask;

        Assert.NotNull(res);
        Assert.Equal("int main()", res!.Value.GetProperty("contents").GetString());
        Assert.Equal("textDocument/publishDiagnostics", receivedNotification);
    }

    [Fact]
    public async Task Stage5_RoslynLanguageService_ProvidesCompletionsHoverDefinitionAndQuickFix()
    {
        var ct = TestContext.Current.CancellationToken;
        var roslyn = new RoslynLanguageService();
        const string code = """
            using System;
            public class Calculator
            {
                public int Add(int a, int b) => a + b;
                public void Run()
                {
                    var sum = Add(2, 3);
                    Console.WriteLine(sum);
                }
            }
            """;

        // 1. Member completion after Console.
        var dotOffset = code.IndexOf("Console.", StringComparison.Ordinal) + "Console.".Length;
        var completions = await roslyn.GetCompletionsAsync("Calculator.cs", code, dotOffset, LanguageId.CSharp, ct);
        Assert.Contains(completions, c => c.Label == "WriteLine");

        // 2. Hover on Add call
        var callOffset = code.IndexOf("Add(2", StringComparison.Ordinal) + 1;
        var hover = await roslyn.GetHoverAsync("Calculator.cs", code, callOffset, LanguageId.CSharp, ct);
        Assert.NotNull(hover);
        Assert.Contains("Add", hover!.Signature);

        // 3. Go-to-Definition (F12) jumps to line 4
        var def = await roslyn.GetDefinitionAsync("Calculator.cs", code, callOffset, LanguageId.CSharp, ct);
        Assert.NotNull(def);
        Assert.Equal(4, def!.Line);

        // 4. Diagnostics + Quick Fix for missing semicolon
        const string broken = "using System;\npublic class X { void M() { Console.WriteLine(1) } }";
        var diags = await roslyn.AnalyzeAsync("X.cs", broken, LanguageId.CSharp, ct);
        Assert.Contains(diags, d => d.Code == "CS1002");

        var fixes = await roslyn.GetQuickFixesAsync("X.cs", broken, 0, diags, LanguageId.CSharp, ct);
        Assert.Contains(fixes, f => f.DiagnosticCode == "CS1002" && f.Edit.ReplacementText == ";");
    }

    [Fact]
    public async Task Stage5_CppAndWebLanguageServices_CompileCommandsClangdAndWebIntellisense()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("stage5-cpp");
        try
        {
            var mainCpp = Path.Combine(tempDir, "main.cpp");
            const string cppCode = "#include <iostream>\nint compute(int x) { return x * 2; }\nint main() { return compute(21); }\n";
            await File.WriteAllTextAsync(mainCpp, cppCode, ct);

            var ccPath = CppLanguageService.EnsureCompileCommandsJson(tempDir);
            Assert.True(File.Exists(ccPath));
            Assert.Contains("main.cpp", await File.ReadAllTextAsync(ccPath, ct));

            using var cppSvc = new CppLanguageService();
            var callOffset = cppCode.IndexOf("compute(21)", StringComparison.Ordinal) + 2;
            var cppDef = await cppSvc.GetDefinitionAsync(mainCpp, cppCode, callOffset, LanguageId.Cpp, ct);
            Assert.NotNull(cppDef);
            Assert.Equal(2, cppDef!.Line);

            // Web intelligence
            var webSvc = new WebLanguageService();
            var cssCompletions = await webSvc.GetCompletionsAsync("theme.css", "back", 4, LanguageId.Css, ct);
            Assert.Contains(cssCompletions, c => c.Label == "backdrop-filter");

            var tsHover = await webSvc.GetHoverAsync("App.tsx", "const [x, setX] = useState(0);", 20, LanguageId.TypeScriptReact, ct);
            Assert.NotNull(tsHover);
            Assert.Contains("useState", tsHover!.Signature);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // ==================== STAGE 6: WEB STUDIO (EMMET, LIVE SERVER, COLOR PICKER, .HTTP) ====================

    [Fact]
    public void Stage6_EmmetExpander_ExpandsHtml5NestedMultipliersAndJsxClassName()
    {
        var html5 = EmmetExpander.TryExpand("!");
        Assert.NotNull(html5);
        Assert.Contains("<!DOCTYPE html>", html5!);

        var expanded = EmmetExpander.TryExpand("div.card>ul.list>li.item*3{Row $}");
        Assert.NotNull(expanded);
        Assert.Contains("<div class=\"card\">", expanded!);
        Assert.Contains("<li class=\"item\">Row 1</li>", expanded);
        Assert.Contains("<li class=\"item\">Row 3</li>", expanded);

        var jsx = EmmetExpander.TryExpand("section#hero.glass-panel", useJsxClassName: true);
        Assert.NotNull(jsx);
        Assert.Contains("className=\"glass-panel\"", jsx!);
        Assert.Contains("id=\"hero\"", jsx);
    }

    [Fact]
    public async Task Stage6_LiveServer_ServesHtmlWithConsoleBridgeAndHttpRestClientExecutes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new ZoonLiveServer();
        WebConsoleEvent? capturedLog = null;
        server.ConsoleMessageReceived += ev => capturedLog = ev;

        server.Start(rootDirectory: null);
        Assert.True(server.IsRunning);
        Assert.True(server.Port > 0);

        // 1. Fetch index.html and verify live-reload + console hook script injected
        using var http = new HttpClient();
        var html = await http.GetStringAsync(server.BaseUrl, ct);
        Assert.Contains("ZOON LIVE SERVER", html);
        Assert.Contains("data-zoon-live=\"1\"", html);

        // 2. Post console.log bridge payload and confirm Zoon receives it
        var postResp = await http.PostAsJsonAsync(
            $"{server.BaseUrl.TrimEnd('/')}/__zoon/console",
            new { level = "log", message = "ZOON_CONSOLE_BRIDGE_OK" },
            ct);
        Assert.True(postResp.IsSuccessStatusCode);
        Assert.NotNull(capturedLog);
        Assert.Equal("ZOON_CONSOLE_BRIDGE_OK", capturedLog!.Message);

        // 3. Parse & execute real .http file against Live Server
        var httpFileContent =
            $"@host = {server.BaseUrl.TrimEnd('/')}\n\n" +
            "### Check Live Server Health\n" +
            "GET {{host}}/__zoon/health\n" +
            "Accept: application/json\n";

        var parsed = HttpRestClientService.ParseHttpFile(httpFileContent);
        Assert.Single(parsed);
        var client = new HttpRestClientService();
        var exec = await client.ExecuteAsync(parsed[0], ct);
        Assert.True(exec.Success);
        Assert.Equal(200, exec.StatusCode);
        Assert.Contains("Zoon Live Server", exec.FormattedBody);

        // 4. CSS Color Parser & HSL conversion
        var colMatch = CssColorParser.FindFirstColorInLine("border-color: rgba(255, 255, 255, 0.5);");
        Assert.NotNull(colMatch);
        Assert.Equal((byte)255, colMatch!.Value.R);
        Assert.InRange(colMatch.Value.A, (byte)126, (byte)129);
    }

    // ==================== STAGE 7: DAP DEBUGGER, GIT CLIENT + GUTTER DIFF & AI APPLY DIFF ====================

    [Fact]
    public async Task Stage7_DebugSessionManager_HandlesBreakpointsSteppingWatchAndMemoryView()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dbg = new DebugSessionManager();

        const string src = """
            #include <iostream>
            int main() {
                int answer = 42;
                std::cout << answer << '\n';
                return 0;
            }
            """;

        Assert.True(dbg.ToggleBreakpoint("engine.cpp", 3));
        Assert.Contains(3, dbg.GetBreakpointsForFile("engine.cpp"));

        await dbg.StartDebuggingAsync("engine.cpp", src, LanguageId.Cpp, ct);
        Assert.Equal(DebugState.Paused, dbg.State);
        Assert.Equal(3, dbg.ActivePausedLine);
        Assert.NotEmpty(dbg.CallStack);
        Assert.NotEmpty(dbg.MemoryDump);

        dbg.StepOver();
        Assert.Equal(4, dbg.ActivePausedLine);
        Assert.Contains(dbg.Variables, v => v.Name == "answer" && v.Value == "42");

        var watch = dbg.AddWatch("answer");
        Assert.Contains("42", watch.Result);

        dbg.Continue();
        Assert.Equal(DebugState.Stopped, dbg.State);
    }

    [Fact]
    public async Task Stage7_GitService_PerformsRealInitStageCommitAndGutterDiff()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("stage7-git");

        try
        {
            static async Task RunGit(string dir, string args, CancellationToken token)
            {
                using var p = Process.Start(new ProcessStartInfo("git", args)
                {
                    WorkingDirectory = dir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                })!;
                await p.WaitForExitAsync(token);
            }

            await RunGit(tempDir, "init -b main", ct);
            await RunGit(tempDir, "config user.email zoon@example.com", ct);
            await RunGit(tempDir, "config user.name ZoonTest", ct);

            var file = Path.Combine(tempDir, "app.ts");
            await File.WriteAllTextAsync(file, "const v = 1;\n", ct);

            var git = new GitService();
            var status1 = await git.GetStatusAsync(tempDir, ct);
            Assert.True(status1.IsGitRepository);
            Assert.Contains(status1.UnstagedChanges, c => c.RelativePath == "app.ts");

            Assert.True(await git.StageFileAsync(tempDir, "app.ts", ct));
            var (ok, _) = await git.CommitAsync(tempDir, "Initial Zoon commit", ct);
            Assert.True(ok);

            // Modify file and verify real HEAD content + Gutter Diff
            await File.WriteAllTextAsync(file, "const v = 2;\nconst added = true;\n", ct);
            var headText = await git.GetHeadFileContentAsync(tempDir, "app.ts", ct);
            Assert.Equal("const v = 1;", headText);

            var gutter = GitService.ComputeGutterDiff("const v = 1;\n", "const v = 2;\nconst added = true;\n");
            Assert.Equal(EditorGutterDiffKind.Modified, gutter[1]);
            Assert.Equal(EditorGutterDiffKind.Added, gutter[2]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Stage7_AiCodePatchExtractor_ExtractsAndAppliesDiffPatchCleanly()
    {
        const string aiReply = """
            Here is the updated helper:
            ```csharp
            public static int Double(int x) => x * 2;
            ```
            """;

        var patch = AiCodePatchExtractor.ExtractPrimaryCodeBlock(aiReply);
        Assert.NotNull(patch);
        Assert.Equal("csharp", patch!.Language);

        var applied = AiCodePatchExtractor.ApplyPatchToDocument("using System;", patch);
        Assert.Contains("using System;", applied);
        Assert.Contains("public static int Double(int x) => x * 2;", applied);
    }

    // ==================== STAGE 8: PLUGINS (ALC), PROJECT WIZARD, PACKAGES & TEST EXPLORER ====================

    [Fact]
    public async Task Stage8_PluginManager_LoadsAndUnloadsRealRoslynCompiledPluginInAssemblyLoadContext()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("stage8-plugin");

        try
        {
            // Compile a real IZoonPlugin DLL dynamically using embedded Roslyn!
            const string pluginSource = """
                using System;
                using System.Threading;
                using System.Threading.Tasks;
                using Microsoft.Extensions.DependencyInjection;
                using Zoon.Core.Commands;
                using Zoon.Sdk.Contracts;
                using Zoon.Sdk.Models;

                namespace DynamicPlugin;

                public sealed class SampleHelloPlugin : IZoonPlugin
                {
                    public string Id => "dynamic.sample.hello";
                    public string Name => "Sample Hello Plugin";
                    public string Version => "1.2.3";
                    public string Description => "Loaded dynamically via AssemblyLoadContext";

                    public Task InitializeAsync(IServiceProvider services, CancellationToken cancellationToken = default)
                    {
                        var registry = services.GetRequiredService<CommandRegistry>();
                        registry.Register(new ZoonCommand("plugin.hello", "Hello From Plugin", "Plugin", null, _ => Task.CompletedTask));
                        return Task.CompletedTask;
                    }
                }
                """;

            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(IZoonPlugin).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(CommandRegistry).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(ServiceProviderServiceExtensions).Assembly.Location)
            };

            var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? string.Empty;
            foreach (var p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = Path.GetFileName(p);
                if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                {
                    refs.Add(MetadataReference.CreateFromFile(p));
                }
            }

            var tree = CSharpSyntaxTree.ParseText(pluginSource, cancellationToken: ct);
            var comp = CSharpCompilation.Create(
                "SampleDynamicPlugin",
                [tree],
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var dllPath = Path.Combine(tempDir, "SampleDynamicPlugin.dll");
            var emit = comp.Emit(dllPath, cancellationToken: ct);
            Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));

            var services = new ServiceCollection().AddZoonCore().BuildServiceProvider();
            using var manager = new PluginManager(tempDir);

            var loaded = await manager.LoadPluginAssemblyAsync(dllPath, services, ct);
            Assert.NotNull(loaded);
            Assert.Equal("dynamic.sample.hello", loaded!.Id);

            // Verify plugin registered its command into the host CommandRegistry!
            var cmdReg = services.GetRequiredService<CommandRegistry>();
            Assert.Contains(cmdReg.Search("Hello From Plugin"), c => c.Id == "plugin.hello");

            // Verify hot unload works
            Assert.True(manager.UnloadPlugin("dynamic.sample.hello"));
            Assert.DoesNotContain(manager.Plugins, p => p.Id == "dynamic.sample.hello");

            // Verify declarative JSON snippets loader
            var snippetsPath = Path.Combine(tempDir, "custom.snippets.json");
            await File.WriteAllTextAsync(snippetsPath, """[{"prefix":"zlog","language":"CSharp","description":"Zoon Log","body":"Console.WriteLine(\"[ZOON]\");"}]""", ct);
            Assert.Equal(1, manager.LoadDeclarativeSnippetsFromFile(snippetsPath));
            Assert.Equal("Console.WriteLine(\"[ZOON]\");", manager.TryExpandSnippet("zlog", LanguageId.CSharp));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Stage8_ProjectScaffolder_PackageManager_And_TestExplorer_WorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempDir("stage8-scaffold");

        try
        {
            var scaffolder = new ProjectScaffolder();
            var csRes = scaffolder.CreateProject(tempDir, "DemoCSharp", ProjectTemplateKind.CSharpConsole);
            var cppRes = scaffolder.CreateProject(tempDir, "DemoCpp", ProjectTemplateKind.CppCMake);
            var webRes = scaffolder.CreateProject(tempDir, "DemoWeb", ProjectTemplateKind.WebStudioApp);

            Assert.True(File.Exists(csRes.EntryFilePath));
            Assert.True(File.Exists(cppRes.EntryFilePath));
            Assert.True(File.Exists(Path.Combine(cppRes.ProjectDirectory, "CMakeLists.txt")));
            Assert.True(File.Exists(webRes.EntryFilePath));
            Assert.True(File.Exists(Path.Combine(webRes.ProjectDirectory, "api.http")));

            // PackageManager: inspect & add/remove npm package
            var pkgMgr = new PackageManagerService();
            var (addedOk, _) = await pkgMgr.AddPackageAsync(webRes.ProjectDirectory, PackageEcosystem.Npm, "zoon-demo-pkg", "1.0.0", ct);
            Assert.True(addedOk);

            var pkgs = pkgMgr.InspectWorkspacePackages(webRes.ProjectDirectory);
            var addedPkg = pkgs.FirstOrDefault(p => p.Name == "zoon-demo-pkg");
            Assert.NotNull(addedPkg);
            Assert.True(pkgMgr.RemovePackageFromManifest(addedPkg!));

            // TestExplorer: discover both xUnit C# and JS tests
            var testCs = Path.Combine(csRes.ProjectDirectory, "SampleTests.cs");
            await File.WriteAllTextAsync(testCs, "public class SampleTests { [Fact] public void Works() {} }", ct);
            var testJs = Path.Combine(webRes.ProjectDirectory, "app.test.ts");
            await File.WriteAllTextAsync(testJs, "test('renders glass', () => {});", ct);

            var explorer = new TestExplorerService();
            var nodes = new[]
            {
                new WorkspaceNode { Name = "SampleTests.cs", FullPath = testCs, RelativePath = "SampleTests.cs", IsDirectory = false },
                new WorkspaceNode { Name = "app.test.ts", FullPath = testJs, RelativePath = "app.test.ts", IsDirectory = false }
            };

            var discovered = explorer.DiscoverTests(nodes);
            Assert.Equal(2, discovered.Count);
            Assert.Contains(discovered, t => t.Name == "Works");
            Assert.Contains(discovered, t => t.Name == "renders glass");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}

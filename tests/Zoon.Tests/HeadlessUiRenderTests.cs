using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;
using Zoon.App.Editor;
using Zoon.App.ViewModels;
using Zoon.App.Views;
using Zoon.Compilers.DependencyInjection;
using Zoon.Core.Ai.Agent;
using Zoon.Core.DependencyInjection;
using Zoon.Debugger.Session;
using Zoon.Editor.Controls;
using Zoon.Git.Services;
using Zoon.Lsp.Orchestration;
using Zoon.Plugins.Testing;
using Zoon.Terminal.Controls;
using Zoon.Terminal.Emulation;
using Zoon.Terminal.Pty;
using Zoon.UI.Controls;
using Zoon.WebStudio.Colors;

[assembly: AvaloniaTestApplication(typeof(Zoon.Tests.ZoonHeadlessTestAppBuilder))]

namespace Zoon.Tests;

public static class ZoonHeadlessTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<global::Zoon.App.App>()
        .UseSkia()
        .WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions
        {
            UseHeadlessDrawing = false
        });
}

public sealed class HeadlessUiRenderTests
{
    private static MainWindowViewModel CreateMainViewModel(
        bool strictMonochromeTerminal = true,
        bool loadDemoWorkspace = true)
    {
        var isolatedConfigDir = Path.Combine(Path.GetTempPath(), $"zoon-test-cfg-{Guid.NewGuid():N}");
        var services = new ServiceCollection()
            .AddZoonCore()
            .AddSingleton(new Zoon.Core.Settings.SettingsService(isolatedConfigDir))
            .AddZoonCompilers()
            .AddZoonTerminal()
            .AddZoonLsp()
            .AddZoonWebStudio()
            .AddZoonDebugger()
            .AddZoonGit()
            .AddZoonPlugins()
            .AddSingleton<MainWindowViewModel>()
            .BuildServiceProvider();

        var vm = services.GetRequiredService<MainWindowViewModel>();
        vm.TerminalMonochromeMode = strictMonochromeTerminal;
        if (loadDemoWorkspace)
        {
            vm.LoadDemoWorkspace();
        }
        return vm;
    }

    [AvaloniaFact]
    public void MainWindow_RendersStrictDarkMonochromeLiquidGlass_ZeroForeignColors()
    {
        var vm = CreateMainViewModel();
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        var theme = ZoonTextMateThemeLoader.LoadMonochromeIceTheme();
        Assert.NotNull(theme);
        Assert.Equal("Zoon Dark Monochrome Ice", theme.GetName());

        window.Show();

        var primaryPane = window.FindControl<ZoonCodeEditorPane>("PrimaryEditorPane");
        Assert.NotNull(primaryPane);
        var braceIdx = primaryPane!.Editor.Text.IndexOf('{');
        if (braceIdx >= 0)
        {
            primaryPane.Editor.CaretOffset = braceIdx;
        }

        // Verify main layout GridSplitters + Split View dividers are present
        var splitters = window.GetVisualDescendants().OfType<GridSplitter>().ToList();
        Assert.True(splitters.Count >= 3);

        var buttons = window.GetVisualDescendants().OfType<LiquidGlassButton>().ToList();
        Assert.NotEmpty(buttons);
        buttons[0].TriggerLiquidPress(new Point(24, 15));

        var pngBytes = CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_PREVIEW_PATH"));
        Assert.NotEmpty(pngBytes);

        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_Stage3_SplitView_FindReplace_And_DiffViewer_RenderStrictMonochrome()
    {
        var vm = CreateMainViewModel();
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // 1. Activate Vertical Split View + Floating Find & Replace Bar
        vm.CycleSplitModeCommand.Execute(null);
        Assert.Equal(EditorSplitMode.Vertical, vm.SplitMode);
        Assert.NotNull(vm.SecondaryTab);

        vm.OpenReplaceBarCommand.Execute(null);
        vm.FindQuery = "const";
        vm.ReplaceQuery = "let";
        Assert.True(vm.IsFindBarOpen);
        Assert.True(vm.IsReplaceVisible);
        Assert.Contains("/", vm.FindStatusText);

        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_SPLIT_FIND_PATH"));

        // 2. Edit active file and open Built-in Monochrome Diff Viewer
        vm.CloseFindBarCommand.Execute(null);
        vm.CycleSplitModeCommand.Execute(null); // Horizontal
        Assert.Equal(EditorSplitMode.Horizontal, vm.SplitMode);

        var edited = vm.ActiveDocumentContent.Replace("temperature: 0.2", "temperature: 0.15,\n        stream: true");
        vm.OnEditorTextChanged(edited);
        vm.ToggleDiffModeCommand.Execute(null);
        Assert.True(vm.IsDiffModeOpen);

        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_DIFF_PATH"));

        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_Responsive1040p_EmptyStates_PanelCollapse_And_CommandPalette_RenderCleanly()
    {
        var vm = CreateMainViewModel();
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1040,
            Height = 640
        };

        window.Show();

        vm.ToggleTerminalCommand.Execute(null);
        vm.ToggleAiAgentCommand.Execute(null);
        Assert.False(vm.IsTerminalVisible);
        Assert.False(vm.IsAiAgentVisible);
        Assert.NotNull(window.CaptureRenderedFrame());

        vm.ToggleTerminalCommand.Execute(null);
        vm.ToggleAiAgentCommand.Execute(null);
        Assert.True(vm.IsTerminalVisible);
        Assert.True(vm.IsAiAgentVisible);

        vm.ClearAiChatCommand.Execute(null);
        Assert.True(vm.IsAiChatEmpty);

        vm.SelectSidebarCommand.Execute("Search");
        Assert.True(vm.IsSearchEmpty);

        foreach (var tab in vm.OpenTabs.ToList())
        {
            vm.CloseTabCommand.Execute(tab);
        }
        Assert.True(vm.HasNoActiveTab);

        vm.OpenCommandPaletteCommand.Execute(null);
        Assert.True(vm.IsCommandPaletteOpen);

        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);

        var secondaryPreviewPath = Environment.GetEnvironmentVariable("ZOON_RENDER_OVERLAY_PATH");
        if (!string.IsNullOrWhiteSpace(secondaryPreviewPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(secondaryPreviewPath)!);
            using var fs = File.Create(secondaryPreviewPath);
            frame!.Save(fs, new PngBitmapEncoderOptions());
        }

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_Stage4_CompileRunAndClickableProblems_RenderStrictMonochrome()
    {
        var vm = CreateMainViewModel();
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // 1. Expand native/ and open native/Program.cs
        var nativeDir = vm.VisibleTreeItems.First(i => i.IsDirectory && i.Name == "native");
        await vm.OpenTreeItemCommand.ExecuteAsync(nativeDir);
        var programCs = vm.VisibleTreeItems.First(i => !i.IsDirectory && i.Name == "Program.cs");
        await vm.OpenTreeItemCommand.ExecuteAsync(programCs);
        Assert.Equal("Program.cs", vm.ActiveTab?.FileName);

        // 2. Compile & Run clean C# in-process via Embedded Roslyn
        await vm.RunActiveFileCommand.ExecuteAsync(null);
        Assert.True(vm.HasNoProblems);
        Assert.Contains("Zoon IDE (.NET 10 + Roslyn ready)", vm.ActiveTerminalBuffer.GetAllText());

        // 3. Introduce a C# compilation error -> Problems panel should populate & auto-focus
        var broken = vm.ActiveDocumentContent.Replace(
            "Console.WriteLine(\"Zoon IDE (.NET 10 + Roslyn ready)\");",
            "Console.WriteLine(undefinedSymbol) // missing semicolon");
        vm.OnEditorTextChanged(broken);

        await vm.RunActiveFileCommand.ExecuteAsync(null);
        Assert.True(vm.HasProblems);
        Assert.True(vm.IsProblemsTabActive);
        Assert.Contains("Problems (", vm.ProblemsTabLabel);

        // 4. Click problem to jump to exact file & line and verify strict monochrome pixels
        await vm.NavigateToProblemCommand.ExecuteAsync(vm.Problems[0]);
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_STAGE4_PATH"));

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_EmbeddedVsCodeTerminal_PastelSearchAndMonochromeToggle_RenderCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var vm = CreateMainViewModel(strictMonochromeTerminal: false);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // 1. Open built-in cross-platform Zoon Shell tab alongside system PTY
        vm.NewZoonShellTabCommand.Execute(null);
        Assert.True(vm.HasMultipleTerminalTabs);
        Assert.Equal("zoon-sh", vm.ActiveTerminalSession?.ShellName);

        // 2. Run commands with muted pastel ANSI output + clickable link
        vm.ActiveTerminalSession!.WriteLine("toolchains");
        vm.ActiveTerminalSession!.WriteLine("echo Preview: http://localhost:5173/ · Check src/App.tsx:10:5");
        await Task.Delay(250, ct);

        var terminalCanvas = window.FindControl<ZoonTerminalControl>("TerminalCanvas");
        Assert.NotNull(terminalCanvas);

        // 3. Open inline Liquid Glass Terminal Search bar and find matches
        vm.ToggleTerminalFindCommand.Execute(null);
        vm.TerminalFindQuery = "Roslyn";
        Assert.True(vm.IsTerminalFindOpen);
        Assert.Contains("/", vm.TerminalFindStatus);

        // 4. Verify pastel ANSI mode keeps all pixels softly muted (no neon oversaturation)
        CaptureAndAssertMaxSpread(window, maxAllowedSpread: 68, Environment.GetEnvironmentVariable("ZOON_RENDER_VSCODE_TERM_PATH"));

        // 5. Verify clickable file link jumps straight into editor
        var link = new TerminalLinkHit(0, 0, 16, "native/Program.cs:6", TerminalLinkKind.FilePath, "native/Program.cs", 6, 1);
        await vm.HandleTerminalLinkAsync(link);
        Assert.Equal("Program.cs", vm.ActiveTab?.FileName);

        // 6. Toggle strict monochrome terminal mode -> 100% full-screen monochrome QA (spread <= 16)
        vm.ToggleTerminalMonochromeCommand.Execute(null);
        Assert.True(vm.TerminalMonochromeMode);
        CaptureAndAssertMonochrome(window, null);

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_Stages5To8_LspDebugWebStudioAiPatchAndWizard_RenderStrictMonochrome()
    {
        var vm = CreateMainViewModel(strictMonochromeTerminal: true);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // Stage 5: Trigger Roslyn IntelliSense on Program.cs
        var nativeDir = vm.VisibleTreeItems.First(i => i.IsDirectory && i.Name == "native");
        await vm.OpenTreeItemCommand.ExecuteAsync(nativeDir);
        var programCs = vm.VisibleTreeItems.First(i => !i.IsDirectory && i.Name == "Program.cs");
        await vm.OpenTreeItemCommand.ExecuteAsync(programCs);

        var dotOffset = vm.ActiveDocumentContent.IndexOf("Console.", StringComparison.Ordinal) + "Console.".Length;
        await vm.TriggerCompletionAsync(dotOffset);
        Assert.True(vm.IsCompletionOpen);
        Assert.Contains(vm.CompletionItems, c => c.Label == "WriteLine");

        // Stage 7: Toggle breakpoint & start DAP Debugger + show Debug panel
        vm.ToggleBreakpointAtLine(9);
        await vm.StartDebugSessionCommand.ExecuteAsync(null);
        Assert.True(vm.IsDebugActive);
        Assert.True(vm.IsDebugTabActive);
        Assert.NotEmpty(vm.DebugCallStack);
        Assert.NotEmpty(vm.DebugMemoryLines);

        // Stage 7: AI message with code patch displays Apply Diff button
        vm.ChatMessages.Add(new ChatMessageViewModel(
            "assistant",
            "Оптимизированный патч для Program.cs:\n```csharp\n// Optimized by Zoon AI\n```"));
        Assert.True(vm.ChatMessages[^1].HasCodePatch);

        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_FINAL_SUITE_PATH"));

        // Stage 6 & 8: Switch to Web Studio Live Server & open New Project Wizard modal
        vm.CloseLanguageOverlaysCommand.Execute(null);
        vm.ToggleLiveServerCommand.Execute(null);
        Assert.True(vm.IsLiveServerRunning);
        await vm.RunHttpRestRequestCommand.ExecuteAsync(null);
        Assert.Contains("200", vm.HttpResponseSummary);

        vm.OpenNewProjectWizardCommand.Execute(null);
        Assert.True(vm.IsNewProjectWizardOpen);
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_WIZARD_PATH"));

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_FreshStartup_HasNoPreloadedProjectOrFakeChat_AndRendersMonochromeWelcome()
    {
        var vm = CreateMainViewModel(strictMonochromeTerminal: true, loadDemoWorkspace: false);

        // 1. Default startup MUST be completely clean (zero demo project, zero open tabs, zero fake AI chat)
        Assert.False(vm.HasOpenWorkspace);
        Assert.True(vm.HasNoOpenWorkspace);
        Assert.Empty(vm.VisibleTreeItems);
        Assert.Empty(vm.OpenTabs);
        Assert.Empty(vm.ChatMessages);
        Assert.True(vm.HasNoActiveTab);

        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_WELCOME_PATH"));

        // 2. Creating a scratch file works immediately without an open workspace folder
        vm.CreateScratchFileCommand.Execute(null);
        Assert.Single(vm.OpenTabs);
        Assert.NotNull(vm.ActiveTab);
        Assert.True(vm.ActiveTab!.Document.IsUntitled);

        vm.OnEditorTextChanged("using System;\nConsole.WriteLine(\"Clean scratch buffer OK\");");
        await vm.RunActiveFileCommand.ExecuteAsync(null);
        Assert.Contains("Clean scratch buffer OK", vm.ActiveTerminalBuffer.GetAllText());

        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_ClickingPluginsButtonBeforeSettings_WithRestrictedFolders_NeverCrashesAndRendersMonochrome()
    {
        // 1. Verify PackageManagerService never throws on root '/', unopened workspace, or chmod-0000 restricted directories
        var pkgService = new Zoon.Plugins.Packages.PackageManagerService();
        Assert.Empty(pkgService.InspectWorkspacePackages("/"));
        Assert.Empty(pkgService.InspectWorkspacePackages(string.Empty));

        var tempWorkspace = Path.Combine(Path.GetTempPath(), $"zoon-perm-test-{Guid.NewGuid():N}");
        var restrictedSubdir = Path.Combine(tempWorkspace, "restricted_dir");
        Directory.CreateDirectory(restrictedSubdir);
        File.WriteAllText(Path.Combine(tempWorkspace, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Avalonia" Version="12.0.0" />
              </ItemGroup>
            </Project>
            """);

        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(restrictedSubdir, UnixFileMode.None);
            }

            var packages = pkgService.InspectWorkspacePackages(tempWorkspace);
            Assert.Contains(packages, p => p.Name == "Avalonia");
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(restrictedSubdir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
            }
            try { Directory.Delete(tempWorkspace, recursive: true); } catch { }
        }

        // 2. Verify clicking the 4th Activity Bar button ("Extensions" / Plugins, right before Settings) never crashes
        var vm = CreateMainViewModel(strictMonochromeTerminal: true, loadDemoWorkspace: false);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        vm.SelectSidebarCommand.Execute("Extensions");
        Assert.True(vm.IsExtensionsActive);
        Assert.Equal("PLUGINS", vm.SidebarTitle);
        Assert.True(vm.IsPluginsSubTabActive);
        Assert.NotEmpty(vm.LoadedPlugins);
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_PLUGINS_PATH"));

        vm.SelectExtensionsSubTabCommand.Execute("Compilers");
        Assert.True(vm.IsCompilersSubTabActive);
        Assert.NotEmpty(vm.Compilers);
        CaptureAndAssertMonochrome(window, null);

        vm.SelectExtensionsSubTabCommand.Execute("Packages");
        Assert.True(vm.IsPackagesSubTabActive);
        Assert.True(vm.HasNoWorkspacePackages);
        CaptureAndAssertMonochrome(window, null);

        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_FreeWindowPlacement_DockSwapFloatingCanvasDetachedAndReset_RenderStrictMonochrome()
    {
        var vm = CreateMainViewModel(strictMonochromeTerminal: true, loadDemoWorkspace: true);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // 1. Swap Left & Right (Explorer <-> AI Agent) and Top & Bottom (Editor <-> Terminal)
        vm.SwapLeftRightPanelsCommand.Execute(null);
        Assert.Equal(PanelPlacementMode.DockRight, vm.GetPanelMode(WorkspacePanelId.Explorer));
        Assert.Equal(PanelPlacementMode.DockLeft, vm.GetPanelMode(WorkspacePanelId.AiAgent));

        vm.SwapTopBottomPanelsCommand.Execute(null);
        Assert.Equal(PanelPlacementMode.DockBottom, vm.GetPanelMode(WorkspacePanelId.Editor));
        Assert.Equal(PanelPlacementMode.DockTop, vm.GetPanelMode(WorkspacePanelId.Terminal));
        CaptureAndAssertMonochrome(window, null);

        // 2. Place Terminal and AI Agent as free-floating windows at custom (X, Y, W, H)
        vm.FloatPanelAt(WorkspacePanelId.Terminal, 180, 120, 620, 260);
        vm.FloatPanelAt(WorkspacePanelId.AiAgent, 820, 90, 360, 520);
        Assert.Equal(PanelPlacementMode.Floating, vm.GetPanelMode(WorkspacePanelId.Terminal));
        Assert.Equal(PanelPlacementMode.Floating, vm.GetPanelMode(WorkspacePanelId.AiAgent));
        CaptureAndAssertMonochrome(window, null);

        // 3. Enable full Free Canvas Mode (all 4 windows freely floating)
        vm.EnableFreeCanvasLayoutCommand.Execute(null);
        Assert.True(vm.IsFreeCanvasMode);
        Assert.All(vm.PanelLayouts.Values, p => Assert.Equal(PanelPlacementMode.Floating, p.Mode));
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_FREE_WINDOWS_PATH"));

        // 4. Detach Terminal into standalone OS window and dock it back cleanly
        vm.SetPanelPlacementCommand.Execute("Terminal:DetachedWindow");
        Assert.Equal(PanelPlacementMode.DetachedWindow, vm.GetPanelMode(WorkspacePanelId.Terminal));
        vm.RestorePanelFromDetachedWindow(WorkspacePanelId.Terminal);
        Assert.Equal(PanelPlacementMode.Floating, vm.GetPanelMode(WorkspacePanelId.Terminal));

        // 5. Reset to standard layout
        vm.ResetWindowLayoutCommand.Execute(null);
        Assert.False(vm.IsFreeCanvasMode);
        Assert.Equal(PanelPlacementMode.DockLeft, vm.GetPanelMode(WorkspacePanelId.Explorer));
        Assert.Equal(PanelPlacementMode.DockTop, vm.GetPanelMode(WorkspacePanelId.Editor));
        Assert.Equal(PanelPlacementMode.DockBottom, vm.GetPanelMode(WorkspacePanelId.Terminal));
        Assert.Equal(PanelPlacementMode.DockRight, vm.GetPanelMode(WorkspacePanelId.AiAgent));
        CaptureAndAssertMonochrome(window, null);

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_VisualStudioIntelliSense_CaretAnchoredPopupSideDocsSnippetsAndParameterInfo_RenderStrictMonochrome()
    {
        var vm = CreateMainViewModel(strictMonochromeTerminal: true, loadDemoWorkspace: true);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // 1. Open native/engine.cpp and edit C++20 code on line 10 so popup anchors directly under the caret
        var nativeDir = vm.VisibleTreeItems.First(i => i.IsDirectory && i.Name == "native");
        await vm.OpenTreeItemCommand.ExecuteAsync(nativeDir);
        var engineCpp = vm.VisibleTreeItems.First(i => !i.IsDirectory && i.Name == "engine.cpp");
        await vm.OpenTreeItemCommand.ExecuteAsync(engineCpp);
        Assert.Equal("engine.cpp", vm.ActiveTab?.FileName);

        var pane = window.FindControl<ZoonCodeEditorPane>("PrimaryEditorPane");
        Assert.NotNull(pane);

        const string cppBuffer = """
            #include <iostream>
            #include <vector>
            #include <string>

            int computeTotal(int baseValue, int multiplier, bool clampZero) {
                return baseValue * multiplier;
            }

            int main() {
                std::vec
            }
            """;

        vm.OnEditorTextChanged(cppBuffer);
        pane!.SyncExternalText(cppBuffer);

        var caretAtStdVec = cppBuffer.IndexOf("std::vec", StringComparison.Ordinal) + "std::vec".Length;
        pane.Editor.CaretOffset = caretAtStdVec;

        // 2. Trigger Visual Studio Caret-Anchored IntelliSense
        await pane.ShowCompletionsAtOffsetAsync(caretAtStdVec, explicitTrigger: true);
        Assert.True(pane.IsCompletionPopupOpen);
        Assert.NotNull(pane.SelectedCompletion);
        Assert.Equal("vector", pane.SelectedCompletion!.Label);

        var completionCard = pane.FindControl<LiquidGlassPanel>("CompletionListCard");
        var sideDocCard = pane.FindControl<LiquidGlassPanel>("CompletionSideDocCard");
        Assert.NotNull(completionCard);
        Assert.NotNull(sideDocCard);
        Assert.True(completionCard!.IsVisible);
        Assert.True(sideDocCard!.IsVisible);

        // Verify popup is anchored below line 10 (Y > 140), NOT hardcoded at top-left (76, 42)!
        var popupTop = Canvas.GetTop(completionCard);
        Assert.True(popupTop > 140, $"Expected caret-anchored popup Y > 140 on line 10, got {popupTop}");

        // Render & verify 100% strict Dark Monochrome Liquid Glass pixels
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_VS_INTELLISENSE_PATH"));

        // 3. Commit 'vector' -> must produce clean 'std::vector' (zero 'std::std::vector' duplication!)
        pane.CommitSelectedCompletion();
        Assert.False(pane.IsCompletionPopupOpen);
        Assert.Contains("std::vector", pane.Editor.Text);
        Assert.DoesNotContain("std::std::", pane.Editor.Text);

        // 4. Test Parameter Info (Signature Help) above caret on function call 'computeTotal(42, '
        var callText = cppBuffer.Replace("std::vec", "computeTotal(42, ");
        vm.OnEditorTextChanged(callText);
        pane.SyncExternalText(callText);
        var callCaret = callText.IndexOf("computeTotal(42, ", StringComparison.Ordinal) + "computeTotal(42, ".Length;
        pane.Editor.CaretOffset = callCaret;

        await pane.ShowSignatureHelpAtOffsetAsync(callCaret);
        Assert.True(pane.IsSignatureHelpOpen);
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_VS_SIGHELP_PATH"));

        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_MultiAiApiHub_28Providers_PerProviderProfiles_AndSettingsUi_RenderStrictMonochrome()
    {
        var vm = CreateMainViewModel(strictMonochromeTerminal: true, loadDemoWorkspace: false);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // 1. Open Settings panel and verify all 28+ built-in AI APIs are registered
        vm.OpenAiApiSettingsCommand.Execute(null);
        Assert.True(vm.IsSettingsActive);
        Assert.True(vm.AllAiProviders.Count >= 28);

        // 2. Configure OpenAI profile, switch to Anthropic Claude, switch to Azure & Yandex, then switch back -> per-provider keys preserved!
        vm.SelectAiProviderByIdCommand.Execute("openai");
        Assert.Equal("https://api.openai.com/v1", vm.AiEndpoint);
        vm.AiApiKey = "sk-openai-saved-key";
        vm.AiModel = "gpt-4.1";

        vm.SelectAiProviderByIdCommand.Execute("anthropic");
        Assert.Equal("https://api.anthropic.com/v1", vm.AiEndpoint);
        Assert.Equal(string.Empty, vm.AiApiKey);
        vm.AiApiKey = "sk-ant-saved-key";

        vm.SelectAiProviderByIdCommand.Execute("azure");
        Assert.True(vm.HasAiExtraField);
        Assert.Equal("Azure API Version", vm.AiExtraFieldLabel);

        vm.SelectAiProviderByIdCommand.Execute("yandex");
        Assert.True(vm.HasAiExtraField);
        Assert.Contains("Folder ID", vm.AiExtraFieldLabel);

        vm.SelectAiProviderByIdCommand.Execute("openrouter");
        Assert.Equal("https://openrouter.ai/api/v1", vm.AiEndpoint);
        Assert.Contains("OpenRouter", vm.AiActiveBadgeText);

        // Category filters
        vm.SelectAiCategoryFilterCommand.Execute("Local");
        Assert.True(vm.IsAiCatLocal);
        vm.SelectAiCategoryFilterCommand.Execute("All");
        Assert.True(vm.IsAiCatAll);

        // Switching back to OpenAI must restore its saved key & model cleanly
        vm.SelectAiProviderByIdCommand.Execute("openai");
        Assert.Equal("sk-openai-saved-key", vm.AiApiKey);
        Assert.Equal("gpt-4.1", vm.AiModel);

        // Render & verify 100% strict Dark Monochrome Liquid Glass pixels
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_AI_HUB_PATH"));

        window.Close();
    }

    [AvaloniaFact]
    public void MainWindow_AutonomousClineAgent_TimelineCardsSideBySideDiffAndApprovalBar_RenderStrictMonochrome()
    {
        var vm = CreateMainViewModel(strictMonochromeTerminal: true, loadDemoWorkspace: true);
        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1440,
            Height = 860
        };

        window.Show();

        // 1. Default mode is Act + Full Autonomy ON
        Assert.True(vm.IsAgentActMode);
        Assert.False(vm.IsAgentPlanMode);
        Assert.Equal("Полная автономия (Все действия)", vm.AgentAutoApproveSummary);

        // 2. Toggle Plan / Act and Auto-approve policy flags
        vm.SetAgentModeCommand.Execute("Plan");
        Assert.True(vm.IsAgentPlanMode);
        vm.SetAgentModeCommand.Execute("Act");
        Assert.True(vm.IsAgentActMode);

        vm.ToggleAgentAutoApproveDeleteCommand.Execute(null);
        Assert.False(vm.AgentAutoApproveDelete);
        Assert.Contains("Чтение", vm.AgentAutoApproveSummary);
        vm.EnableFullAgentAutonomyCommand.Execute(null);
        Assert.True(vm.AgentAutoApproveDelete);

        // 3. Populate realistic Cline-style autonomous task timeline + Side-by-Side Diff Viewer
        vm.HasActiveAgentTask = true;
        vm.ActiveAgentTaskTitle = "Добавь поиск по email в контроллер и обнови сервис";
        vm.AgentCurrentStep = 4;
        vm.AgentContextTokensUsed = 22_400;
        vm.AgentModifiedFilesCount = 2;

        vm.ChatMessages.Clear();
        vm.ChatMessages.Add(new ChatMessageViewModel("user", "Добавь поиск по email и обнови сервис"));

        var readCall = new AgentToolCall(AgentToolKind.ReadFile, Path: "src/App.tsx");
        vm.ChatMessages.Add(ChatMessageViewModel.CreateAgentStep(
            1, readCall,
            new AgentToolExecutionResult(true, AgentToolKind.ReadFile, string.Empty, "Прочитан файл", "src/App.tsx", "42 строк"),
            vm.AiActiveBadgeText));

        var listCall = new AgentToolCall(AgentToolKind.ListFiles, Path: "src");
        vm.ChatMessages.Add(ChatMessageViewModel.CreateAgentStep(
            2, listCall,
            new AgentToolExecutionResult(true, AgentToolKind.ListFiles, string.Empty, "Просмотрена папка", "src", "6 элементов"),
            vm.AiActiveBadgeText));

        var originalCode = """
            export class InvoiceController {
              index(params: { status?: string; userId?: string }) {
                let query = Invoice.order('created_at DESC');
                if (params.status) {
                  query = query.where({ status: params.status });
                }
                return query.all();
              }
            }
            """;

        var modifiedCode = """
            export class InvoiceController {
              index(params: { status?: string; userId?: string; email?: string }) {
                let query = Invoice.includes('user').order('created_at DESC');
                if (params.status) {
                  query = query.where({ status: params.status });
                }
                if (params.email) {
                  query = query.joins('user').where('users.email ILIKE ?', `%${params.email}%`);
                }
                return query.all();
              }
            }
            """;

        var editCheckpoint = new AgentFileCheckpoint(
            "src/InvoiceController.ts",
            "virtual://zoon/src/InvoiceController.ts",
            ExistedBefore: true,
            PreviousContent: originalCode,
            NewContent: modifiedCode);

        var editCall = new AgentToolCall(AgentToolKind.ReplaceInFile, Path: "src/InvoiceController.ts");
        var editStepVm = ChatMessageViewModel.CreateAgentStep(
            3, editCall,
            new AgentToolExecutionResult(
                true,
                AgentToolKind.ReplaceInFile,
                string.Empty,
                "Изменён файл",
                "src/InvoiceController.ts",
                "Правки применены автономно",
                AddedLines: 5,
                RemovedLines: 2,
                Checkpoint: editCheckpoint),
            vm.AiActiveBadgeText);
        vm.ChatMessages.Add(editStepVm);

        // Open Side-by-Side Monochrome Diff Viewer via Cline Step Diff button!
        vm.InspectAgentStepDiffCommand.Execute(editStepVm);
        Assert.True(vm.IsDiffModeOpen);

        var diffViewer = window.GetVisualDescendants().OfType<MonochromeDiffViewer>().FirstOrDefault();
        Assert.NotNull(diffViewer);
        Assert.True(diffViewer!.IsSplitMode);

        // Render & verify 100% strict Dark Monochrome Liquid Glass pixels (spread <= 16)
        CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_CLINE_AGENT_PATH"));

        window.Close();
    }

    [AvaloniaFact]
    public async Task MainWindow_BuiltInFolderBrowser_NavigatesCreatesAndOpensRealProjectFolder_StrictMonochrome()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zoon-folder-browser-{Guid.NewGuid():N}");
        var sampleProjectDir = Path.Combine(tempRoot, "DemoCppProject");
        var webProjectDir = Path.Combine(tempRoot, "WebLanding");
        Directory.CreateDirectory(sampleProjectDir);
        Directory.CreateDirectory(webProjectDir);
        File.WriteAllText(Path.Combine(sampleProjectDir, "CMakeLists.txt"), "cmake_minimum_required(VERSION 3.20)\nproject(Demo)\n");
        File.WriteAllText(Path.Combine(sampleProjectDir, "main.cpp"), "#include <iostream>\nint main() { std::cout << \"hi\"; }\n");
        File.WriteAllText(Path.Combine(webProjectDir, "package.json"), "{ \"name\": \"web-landing\" }\n");

        try
        {
            var vm = CreateMainViewModel(strictMonochromeTerminal: true, loadDemoWorkspace: false);
            var window = new MainWindow
            {
                DataContext = vm,
                Width = 1440,
                Height = 860
            };

            window.Show();

            // 1. Trigger OpenFolderCommand -> opens built-in Liquid Glass Folder Browser immediately
            await vm.OpenFolderCommand.ExecuteAsync(null);
            Assert.True(vm.IsFolderBrowserOpen);

            // 2. Navigate to tempRoot, verify project stack badges detected (C/C++, Web)
            vm.NavigateFolderBrowser(tempRoot);
            Assert.Equal(Path.GetFullPath(tempRoot), vm.FolderBrowserCurrentPath);
            Assert.Equal(2, vm.FolderBrowserEntries.Count);

            var cppEntry = vm.FolderBrowserEntries.Single(e => e.Name == "DemoCppProject");
            Assert.Equal("C/C++", cppEntry.ProjectHint);

            var webEntry = vm.FolderBrowserEntries.Single(e => e.Name == "WebLanding");
            Assert.Equal("Web", webEntry.ProjectHint);

            // 3. Select DemoCppProject and render modal in strict Dark Monochrome Liquid Glass
            vm.SelectBrowseFolderEntryCommand.Execute(cppEntry);
            Assert.True(cppEntry.IsSelected);
            Assert.Contains("DemoCppProject", vm.FolderBrowserConfirmLabel);

            CaptureAndAssertMonochrome(window, Environment.GetEnvironmentVariable("ZOON_RENDER_FOLDER_BROWSER_PATH"));

            // 4. Confirm selection -> closes browser and actually opens DemoCppProject in Explorer & Editor!
            await vm.ConfirmFolderBrowserSelectionCommand.ExecuteAsync(null);
            Assert.False(vm.IsFolderBrowserOpen);
            Assert.True(vm.HasOpenWorkspace);
            Assert.True(vm.HasRealWorkspace);
            Assert.Equal("DemoCppProject", vm.OpenedWorkspaceName);
            Assert.Contains(vm.VisibleTreeItems, item => item.Name == "CMakeLists.txt");
            Assert.Contains(vm.VisibleTreeItems, item => item.Name == "main.cpp");

            window.Close();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static byte[] CaptureAndAssertMonochrome(Window window, string? savePath) =>
        CaptureAndAssertMaxSpread(window, maxAllowedSpread: 16, savePath);

    private static byte[] CaptureAndAssertMaxSpread(Window window, int maxAllowedSpread, string? savePath)
    {
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);

        using var ms = new MemoryStream();
        frame!.Save(ms, new PngBitmapEncoderOptions());
        var pngBytes = ms.ToArray();

        if (!string.IsNullOrWhiteSpace(savePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
            File.WriteAllBytes(savePath, pngBytes);
        }

        using var skBitmap = SKBitmap.Decode(pngBytes);
        Assert.NotNull(skBitmap);

        for (var y = 0; y < skBitmap.Height; y += 3)
        {
            for (var x = 0; x < skBitmap.Width; x += 3)
            {
                var px = skBitmap.GetPixel(x, y);
                var maxCh = Math.Max(px.Red, Math.Max(px.Green, px.Blue));
                var minCh = Math.Min(px.Red, Math.Min(px.Green, px.Blue));
                var spread = maxCh - minCh;
                Assert.True(
                    spread <= maxAllowedSpread,
                    $"Color spread exceeded {maxAllowedSpread} at ({x},{y}): R={px.Red}, G={px.Green}, B={px.Blue} (spread={spread}).");
            }
        }

        return pngBytes;
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;
using Zoon.Core.Ai;
using Zoon.Core.Ai.Agent;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Core.Settings;
using Zoon.Core.Workspace;

namespace Zoon.Tests;

public sealed class AutonomousAgentTests
{
    private sealed class SequentialSseHandler(Queue<string> responses) : HttpMessageHandler
    {
        public List<string> CapturedRequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            CapturedRequestBodies.Add(body);

            var nextText = responses.Count > 0
                ? responses.Dequeue()
                : "<attempt_completion><result>Done.</result></attempt_completion>";

            // Stream in 2 SSE chunks to exercise live streaming + XML stripping
            var mid = Math.Max(1, nextText.Length / 2);
            var c1 = JsonSerializer.Serialize(nextText[..mid]);
            var c2 = JsonSerializer.Serialize(nextText[mid..]);

            var sse =
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":{c1}}}}}]}}\n\n" +
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":{c2}}}}}]}}\n\n" +
                "data: [DONE]\n\n";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class RecordingCallbacks(Func<AgentPendingApproval, bool>? approvalDecision = null) : IAutonomousAgentCallbacks
    {
        public List<(int Step, AgentToolCall Call, AgentToolExecutionResult Result)> ExecutedTools { get; } = [];
        public List<AgentPendingApproval> ManualApprovalsRequested { get; } = [];
        public string? CompletedSummary { get; private set; }
        public int CompletedSteps { get; private set; }

        public void OnStepStarted(int stepNumber, int maxSteps, string providerBadge) { }

        public void OnStreamingProseUpdated(int stepNumber, string proseText, int estimatedTokens) { }

        public Task<bool> RequestManualApprovalAsync(AgentPendingApproval pending, CancellationToken ct)
        {
            ManualApprovalsRequested.Add(pending);
            return Task.FromResult(approvalDecision?.Invoke(pending) ?? true);
        }

        public void OnToolExecuted(int stepNumber, AgentToolCall call, AgentToolExecutionResult result, int estimatedTokens)
        {
            ExecutedTools.Add((stepNumber, call, result));
        }

        public void OnTaskCompleted(string finalSummary, int totalSteps, int estimatedTokens)
        {
            CompletedSummary = finalSummary;
            CompletedSteps = totalSteps;
        }
    }

    private static string CreateTempWorkspaceDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"zoon-agent-ws-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static (WorkspaceService Workspace, DocumentService Documents) CreateWorkspaceServices(string dir)
    {
        var bus = new EventBus();
        var ws = new WorkspaceService(new ProjectDetector(), bus);
        ws.OpenDirectory(dir);
        var docs = new DocumentService(bus);
        return (ws, docs);
    }

    private static SettingsService CreateIsolatedSettings()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"zoon-agent-cfg-{Guid.NewGuid():N}");
        var settings = new SettingsService(dir);
        settings.Current.AiProvider = "openai";
        var profile = settings.Current.GetOrCreateAiProfile("openai", "https://api.openai.com/v1", "gpt-4.1");
        profile.ApiKey = "sk-test-autonomous";
        return settings;
    }

    [Fact]
    public void AgentToolProtocol_ParsesAllTools_HandlesNestedHtmlInContent_AndAppliesSearchReplace()
    {
        // 1. Nested HTML / JSX tags inside <write_to_file><content>...</content>
        var writeResponse = """
            Создаю компонент интерфейса:
            <write_to_file>
            <path>src/App.tsx</path>
            <content>
            export function App() {
              return <div className="glass"><span>Hello Zoon</span></div>;
            }
            </content>
            </write_to_file>
            """;

        var parsedWrite = AgentToolProtocol.ParseResponse(writeResponse);
        Assert.Single(parsedWrite.ToolCalls);
        var writeCall = parsedWrite.ToolCalls[0];
        Assert.Equal(AgentToolKind.WriteToFile, writeCall.Kind);
        Assert.Equal("src/App.tsx", writeCall.Path);
        Assert.Contains("<div className=\"glass\"><span>Hello Zoon</span></div>", writeCall.Content);
        Assert.Contains("Создаю компонент интерфейса:", parsedWrite.ProseText);

        // 2. SEARCH/REPLACE exact + line-trimmed fallback + multi-block
        var original = "public class Calc\n{\n    public int Add(int a, int b)\n    {\n        return a + b;\n    }\n}\n";
        var diff = """
            <<<<<<< SEARCH
              public int Add(int a, int b)
              {
                  return a + b;
              }
            =======
              public int Add(int a, int b)
              {
                  return checked(a + b);
              }

              public int Sub(int a, int b) => a - b;
            >>>>>>> REPLACE
            """;

        var (ok, updated, appliedBlocks, err) = AgentToolProtocol.ApplySearchReplaceDiff(original, diff);
        Assert.True(ok, err);
        Assert.Equal(1, appliedBlocks);
        Assert.Contains("return checked(a + b);", updated);
        Assert.Contains("public int Sub(int a, int b) => a - b;", updated);

        var (added, removed) = AgentToolProtocol.CountSimpleLineDiff(original, updated);
        Assert.True(added >= 3);
        Assert.True(removed >= 1);

        // 3. Delete, Rename, Search, Execute, AttemptCompletion parsing
        var delParsed = AgentToolProtocol.ParseResponse("<delete_file><path>old.cs</path></delete_file>");
        Assert.Single(delParsed.ToolCalls);
        Assert.Equal(AgentToolKind.DeleteFile, delParsed.ToolCalls[0].Kind);
        Assert.Equal("old.cs", delParsed.ToolCalls[0].Path);

        var renParsed = AgentToolProtocol.ParseResponse("<rename_file><path>a.cs</path><new_path>b.cs</new_path></rename_file>");
        Assert.Single(renParsed.ToolCalls);
        Assert.Equal(AgentToolKind.RenameFile, renParsed.ToolCalls[0].Kind);
        Assert.Equal("a.cs", renParsed.ToolCalls[0].Path);
        Assert.Equal("b.cs", renParsed.ToolCalls[0].NewPath);

        var doneParsed = AgentToolProtocol.ParseResponse("<attempt_completion><result>Все файлы обновлены.</result></attempt_completion>");
        Assert.Single(doneParsed.ToolCalls);
        Assert.Equal(AgentToolKind.AttemptCompletion, doneParsed.ToolCalls[0].Kind);
        Assert.Equal("Все файлы обновлены.", doneParsed.ToolCalls[0].ResultText);
    }

    [Fact]
    public async Task WorkspaceToolExecutor_ExecutesAllFileOps_BlocksPathTraversal_AndRevertsCheckpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempWorkspaceDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
            File.WriteAllText(Path.Combine(tempDir, ".git", "HEAD"), "ref: refs/heads/main\n");
            File.WriteAllText(Path.Combine(tempDir, "README.md"), "# Zoon Test\nLine 2\n");

            var (ws, docs) = CreateWorkspaceServices(tempDir);
            var executor = new WorkspaceToolExecutor(ws, docs);

            // 1. list_files
            var listRes = await executor.ExecuteAsync(new AgentToolCall(AgentToolKind.ListFiles, ".", Recursive: true), AgentMode.Act, ct);
            Assert.True(listRes.Success);
            Assert.Contains("README.md", listRes.OutputForModel);

            // 2. write_to_file (creates nested directory + file)
            var writeRes = await executor.ExecuteAsync(new AgentToolCall(
                AgentToolKind.WriteToFile,
                Path: "src/MathOps.cs",
                Content: "namespace Demo;\npublic static class MathOps\n{\n    public static int Double(int x) => x * 2;\n}\n"), AgentMode.Act, ct);
            Assert.True(writeRes.Success);
            Assert.NotNull(writeRes.Checkpoint);
            Assert.False(writeRes.Checkpoint!.ExistedBefore);
            Assert.True(File.Exists(Path.Combine(tempDir, "src", "MathOps.cs")));

            // 3. replace_in_file
            var editRes = await executor.ExecuteAsync(new AgentToolCall(
                AgentToolKind.ReplaceInFile,
                Path: "src/MathOps.cs",
                Diff: "<<<<<<< SEARCH\n    public static int Double(int x) => x * 2;\n=======\n    public static int Double(int x) => x * 2;\n    public static int Triple(int x) => x * 3;\n>>>>>>> REPLACE"), AgentMode.Act, ct);
            Assert.True(editRes.Success);
            Assert.NotNull(editRes.Checkpoint);
            Assert.True(editRes.Checkpoint!.ExistedBefore);
            Assert.Contains("Triple", File.ReadAllText(Path.Combine(tempDir, "src", "MathOps.cs")));

            // 4. search_files
            var searchRes = await executor.ExecuteAsync(new AgentToolCall(
                AgentToolKind.SearchFiles,
                Path: ".",
                Pattern: "Triple"), AgentMode.Act, ct);
            Assert.True(searchRes.Success);
            Assert.Contains("src/MathOps.cs", searchRes.OutputForModel);

            // 5. Security guard: path traversal blocked
            var escapeRes = await executor.ExecuteAsync(new AgentToolCall(
                AgentToolKind.WriteToFile,
                Path: "../escaped_secret.txt",
                Content: "nope"), AgentMode.Act, ct);
            Assert.False(escapeRes.Success);

            // 6. Security guard: .git deletion blocked
            var gitDelRes = await executor.ExecuteAsync(new AgentToolCall(
                AgentToolKind.DeleteFile,
                Path: ".git/HEAD"), AgentMode.Act, ct);
            Assert.False(gitDelRes.Success);
            Assert.True(File.Exists(Path.Combine(tempDir, ".git", "HEAD")));

            // 7. delete_file + RevertCheckpoint restores deleted file!
            var delRes = await executor.ExecuteAsync(new AgentToolCall(AgentToolKind.DeleteFile, Path: "README.md"), AgentMode.Act, ct);
            Assert.True(delRes.Success);
            Assert.False(File.Exists(Path.Combine(tempDir, "README.md")));
            Assert.NotNull(delRes.Checkpoint);

            var (restoredDel, _) = executor.RevertCheckpoint(delRes.Checkpoint!);
            Assert.True(restoredDel);
            Assert.True(File.Exists(Path.Combine(tempDir, "README.md")));
            Assert.Contains("# Zoon Test", File.ReadAllText(Path.Combine(tempDir, "README.md")));

            // 8. Revert edit checkpoint -> Triple disappears; revert create checkpoint -> MathOps.cs deleted!
            var (revertedEdit, _) = executor.RevertCheckpoint(editRes.Checkpoint!);
            Assert.True(revertedEdit);
            Assert.DoesNotContain("Triple", File.ReadAllText(Path.Combine(tempDir, "src", "MathOps.cs")));

            var (revertedCreate, _) = executor.RevertCheckpoint(writeRes.Checkpoint!);
            Assert.True(revertedCreate);
            Assert.False(File.Exists(Path.Combine(tempDir, "src", "MathOps.cs")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AutonomousAgentOrchestrator_ExecutesMultiStepTaskHandsFree_CreateEditDeleteComplete()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempWorkspaceDir();
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Legacy.cs"), "// deprecated file\n");

            var (ws, docs) = CreateWorkspaceServices(tempDir);
            var settings = CreateIsolatedSettings();

            var scriptedTurns = new Queue<string>(
            [
                // Turn 1: Inspect workspace
                "Сначала изучу файлы проекта.\n<list_files><path>.</path><recursive>true</recursive></list_files>",
                // Turn 2: Autonomously create a new file
                "Создаю сервис поиска по email.\n<write_to_file><path>src/InvoiceSearch.cs</path><content>namespace Billing;\npublic static class InvoiceSearch\n{\n    public static bool Match(string email) => email.Contains(\"@\");\n}\n</content></write_to_file>",
                // Turn 3: Autonomously patch the created file via SEARCH/REPLACE
                "Усилю проверку email.\n<replace_in_file><path>src/InvoiceSearch.cs</path><diff><<<<<<< SEARCH\n    public static bool Match(string email) => email.Contains(\"@\");\n=======\n    public static bool Match(string email) => !string.IsNullOrWhiteSpace(email) && email.Contains(\"@\");\n>>>>>>> REPLACE</diff></replace_in_file>",
                // Turn 4: Autonomously delete deprecated file
                "Удаляю устаревший файл.\n<delete_file><path>Legacy.cs</path></delete_file>",
                // Turn 5: Finalize task
                "<attempt_completion><result>Создан src/InvoiceSearch.cs, добавлена валидация email и удалён Legacy.cs.</result></attempt_completion>"
            ]);

            var handler = new SequentialSseHandler(scriptedTurns);
            var aiService = new AiAgentService(settings, handler);
            var executor = new WorkspaceToolExecutor(ws, docs);
            var orchestrator = new AutonomousAgentOrchestrator(aiService, executor);
            var callbacks = new RecordingCallbacks();

            await orchestrator.RunTaskAsync(
                "Создай InvoiceSearch.cs, улучши его и удали Legacy.cs",
                [],
                AgentMode.Act,
                new AgentAutoApprovePolicy(), // Full Autonomy ON by default
                activeFilePath: null,
                activeFileContent: null,
                callbacks,
                maxSteps: 10,
                cancellationToken: ct);

            // Verify zero manual approvals were needed
            Assert.Empty(callbacks.ManualApprovalsRequested);

            // Verify all 5 steps executed autonomously
            Assert.Equal(5, callbacks.CompletedSteps);
            Assert.Contains("src/InvoiceSearch.cs", callbacks.CompletedSummary);
            Assert.Equal(5, handler.CapturedRequestBodies.Count);

            // Verify real disk state matches every autonomous tool action!
            var createdPath = Path.Combine(tempDir, "src", "InvoiceSearch.cs");
            Assert.True(File.Exists(createdPath));
            Assert.Contains("!string.IsNullOrWhiteSpace(email)", File.ReadAllText(createdPath));
            Assert.False(File.Exists(Path.Combine(tempDir, "Legacy.cs")));

            // Verify <tool_result> feedback was looped back into subsequent API turns
            Assert.Contains("list_files", handler.CapturedRequestBodies[1]);
            Assert.Contains("write_to_file", handler.CapturedRequestBodies[2]);
            Assert.Contains("replace_in_file", handler.CapturedRequestBodies[3]);
            Assert.Contains("delete_file", handler.CapturedRequestBodies[4]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AutonomousAgentOrchestrator_PlanModeBlocksEdits_AndManualApprovalSaveRejectWorks()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = CreateTempWorkspaceDir();
        try
        {
            var (ws, docs) = CreateWorkspaceServices(tempDir);
            var settings = CreateIsolatedSettings();
            var executor = new WorkspaceToolExecutor(ws, docs);

            // 1. Plan mode refuses write_to_file without modifying disk
            var planHandler = new SequentialSseHandler(new Queue<string>(
            [
                "<write_to_file><path>plan_should_not_create.cs</path><content>// nope</content></write_to_file>",
                "<attempt_completion><result>План готов, переключитесь на Act для внесения правок.</result></attempt_completion>"
            ]));
            var planOrchestrator = new AutonomousAgentOrchestrator(new AiAgentService(settings, planHandler), executor);
            var planCallbacks = new RecordingCallbacks();

            await planOrchestrator.RunTaskAsync(
                "Сделай план",
                [],
                AgentMode.Plan,
                new AgentAutoApprovePolicy(),
                null, null,
                planCallbacks,
                maxSteps: 5,
                cancellationToken: ct);

            Assert.False(File.Exists(Path.Combine(tempDir, "plan_should_not_create.cs")));
            Assert.Contains(planCallbacks.ExecutedTools, x => !x.Result.Success && x.Call.Kind == AgentToolKind.WriteToFile);

            // 2. Manual Approval (AutoApproveEdit = false): Reject blocks write, Save allows write!
            var approveHandler = new SequentialSseHandler(new Queue<string>(
            [
                "<write_to_file><path>rejected.cs</path><content>// reject me</content></write_to_file>",
                "<write_to_file><path>approved.cs</path><content>// approved!</content></write_to_file>",
                "<attempt_completion><result>Готово с подтверждением.</result></attempt_completion>"
            ]));
            var manualPolicy = new AgentAutoApprovePolicy { AutoApproveEdit = false };
            var decisionIndex = 0;
            var approveCallbacks = new RecordingCallbacks(_ => decisionIndex++ == 1); // 1st rejected, 2nd approved
            var approveOrchestrator = new AutonomousAgentOrchestrator(new AiAgentService(settings, approveHandler), executor);

            await approveOrchestrator.RunTaskAsync(
                "Создай файл с ручным подтверждением",
                [],
                AgentMode.Act,
                manualPolicy,
                null, null,
                approveCallbacks,
                maxSteps: 6,
                cancellationToken: ct);

            Assert.Equal(2, approveCallbacks.ManualApprovalsRequested.Count);
            Assert.False(File.Exists(Path.Combine(tempDir, "rejected.cs")));
            Assert.True(File.Exists(Path.Combine(tempDir, "approved.cs")));
            Assert.Contains("// approved!", File.ReadAllText(Path.Combine(tempDir, "approved.cs")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}

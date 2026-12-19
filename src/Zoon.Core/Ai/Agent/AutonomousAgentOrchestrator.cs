using System.Text;
using Zoon.Sdk.Models;

namespace Zoon.Core.Ai.Agent;

public interface IAutonomousAgentCallbacks
{
    void OnStepStarted(int stepNumber, int maxSteps, string providerBadge);
    void OnStreamingProseUpdated(int stepNumber, string proseText, int estimatedTokens);
    Task<bool> RequestManualApprovalAsync(AgentPendingApproval pending, CancellationToken ct);
    void OnToolExecuted(int stepNumber, AgentToolCall call, AgentToolExecutionResult result, int estimatedTokens);
    void OnTaskCompleted(string finalSummary, int totalSteps, int estimatedTokens);
}

/// <summary>
/// Автономный оркестратор задач уровня Cline / Roo Code:
/// выполняет многошаговый цикл Think → Tool Call → (Auto-Approve / Save-Reject) → Execute → Observe
/// до полного решения задачи пользователя без ручного вмешательства.
/// </summary>
public sealed class AutonomousAgentOrchestrator(
    AiAgentService aiService,
    WorkspaceToolExecutor toolExecutor)
{
    public const int DefaultMaxSteps = 20;

    public async Task RunTaskAsync(
        string userPrompt,
        IReadOnlyList<AiChatMessage> priorConversation,
        AgentMode mode,
        AgentAutoApprovePolicy policy,
        string? activeFilePath,
        string? activeFileContent,
        IAutonomousAgentCallbacks callbacks,
        int maxSteps = DefaultMaxSteps,
        CancellationToken cancellationToken = default)
    {
        var config = aiService.ResolveActiveConfig();
        var providerBadge = $"{config.Provider.DisplayName.Split('(')[0].Trim()} · {config.Model}";

        var workingMessages = new List<AiChatMessage>();
        foreach (var prev in priorConversation.TakeLast(8))
        {
            if (!string.IsNullOrWhiteSpace(prev.Content))
            {
                workingMessages.Add(prev);
            }
        }
        workingMessages.Add(new AiChatMessage(Guid.NewGuid().ToString("N"), "user", userPrompt, DateTimeOffset.UtcNow));

        var systemPrompt = AgentToolProtocol.BuildSystemPrompt(
            mode,
            toolExecutor.BuildWorkspaceOverview(),
            activeFilePath,
            activeFileContent,
            config.CustomSystemPrompt);

        var totalChars = systemPrompt.Length + workingMessages.Sum(m => m.Content.Length);
        var executedToolsCount = 0;

        for (var step = 1; step <= maxSteps; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            callbacks.OnStepStarted(step, maxSteps, providerBadge);

            var rawBuilder = new StringBuilder();
            await foreach (var chunk in aiService.StreamAgentTurnAsync(systemPrompt, workingMessages, cancellationToken))
            {
                rawBuilder.Append(chunk);
                var partial = rawBuilder.ToString();
                var liveProse = ExtractReadableStreamingProse(partial);
                var estTokens = EstimateTokens(totalChars + rawBuilder.Length);
                callbacks.OnStreamingProseUpdated(step, liveProse, estTokens);
            }

            var fullRaw = rawBuilder.ToString().Trim();
            totalChars += fullRaw.Length;
            var currentTokens = EstimateTokens(totalChars);

            if (string.IsNullOrWhiteSpace(fullRaw))
            {
                callbacks.OnTaskCompleted("Модель вернула пустой ответ.", step, currentTokens);
                return;
            }

            workingMessages.Add(new AiChatMessage(Guid.NewGuid().ToString("N"), "assistant", fullRaw, DateTimeOffset.UtcNow));

            var parsed = AgentToolProtocol.ParseResponse(fullRaw);
            callbacks.OnStreamingProseUpdated(step, parsed.ProseText, currentTokens);

            // If no XML tool calls were emitted, the LLM gave a direct final answer
            if (parsed.ToolCalls.Count == 0)
            {
                callbacks.OnTaskCompleted(parsed.ProseText, step, currentTokens);
                return;
            }

            var stepFeedback = new StringBuilder();
            var finishedByCompletionTool = false;
            string? completionSummary = null;

            foreach (var toolCall in parsed.ToolCalls)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (toolCall.Kind == AgentToolKind.AttemptCompletion)
                {
                    finishedByCompletionTool = true;
                    completionSummary = string.IsNullOrWhiteSpace(toolCall.ResultText)
                        ? (string.IsNullOrWhiteSpace(parsed.ProseText) ? "Задача успешно выполнена." : parsed.ProseText)
                        : toolCall.ResultText;

                    var doneRes = await toolExecutor.ExecuteAsync(toolCall, mode, cancellationToken);
                    callbacks.OnToolExecuted(step, toolCall, doneRes, currentTokens);
                    break;
                }

                // Check Auto-Approve vs Manual Approval (Save / Reject)
                var approved = policy.IsAutoApproved(toolCall.Kind);
                if (!approved && !(mode == AgentMode.Plan && WorkspaceToolExecutor.IsMutatingTool(toolCall.Kind)))
                {
                    var pending = toolExecutor.BuildPendingApproval(toolCall);
                    approved = await callbacks.RequestManualApprovalAsync(pending, cancellationToken);
                }

                AgentToolExecutionResult execResult;
                if (!approved)
                {
                    execResult = new AgentToolExecutionResult(
                        false,
                        toolCall.Kind,
                        $"User rejected tool call '{toolCall.Kind}' on '{toolCall.Path ?? toolCall.Command}'. Adjust your plan or finish.",
                        "Отклонено пользователем",
                        toolCall.Path ?? toolCall.Command);
                }
                else
                {
                    execResult = await toolExecutor.ExecuteAsync(toolCall, mode, cancellationToken);
                    executedToolsCount++;
                }

                callbacks.OnToolExecuted(step, toolCall, execResult, currentTokens);

                stepFeedback.AppendLine($"<tool_result tool=\"{toolCall.Kind}\" success=\"{(execResult.Success ? "true" : "false")}\">");
                stepFeedback.AppendLine(execResult.OutputForModel);
                stepFeedback.AppendLine("</tool_result>");
            }

            if (finishedByCompletionTool)
            {
                callbacks.OnTaskCompleted(completionSummary ?? "Задача выполнена.", step, EstimateTokens(totalChars));
                return;
            }

            // Refresh workspace overview in system prompt if files changed, then loop automatically!
            if (parsed.ToolCalls.Any(c => WorkspaceToolExecutor.IsMutatingTool(c.Kind)))
            {
                systemPrompt = AgentToolProtocol.BuildSystemPrompt(
                    mode,
                    toolExecutor.BuildWorkspaceOverview(),
                    activeFilePath,
                    activeFileContent,
                    config.CustomSystemPrompt);
            }

            var feedbackText = stepFeedback.ToString().Trim();
            totalChars += feedbackText.Length;
            workingMessages.Add(new AiChatMessage(Guid.NewGuid().ToString("N"), "user", feedbackText, DateTimeOffset.UtcNow));
        }

        callbacks.OnTaskCompleted(
            $"Достигнут лимит автономных шагов ({maxSteps}, выполнено инструментов: {executedToolsCount}). Отправьте «продолжай», чтобы продолжить.",
            maxSteps,
            EstimateTokens(totalChars));
    }

    private static string ExtractReadableStreamingProse(string partial)
    {
        // While streaming, hide raw XML tool tags from the chat bubble so the UI looks crisp like Cline
        string[] tags =
        [
            "<list_files>", "<read_file>", "<search_files>", "<write_to_file>",
            "<replace_in_file>", "<delete_file>", "<rename_file>", "<execute_command>", "<attempt_completion>"
        ];

        var cutIdx = -1;
        foreach (var t in tags)
        {
            var idx = partial.IndexOf(t, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (cutIdx < 0 || idx < cutIdx))
            {
                cutIdx = idx;
            }
        }

        if (cutIdx >= 0)
        {
            var before = partial[..cutIdx].Trim();
            return string.IsNullOrEmpty(before) ? "Подготовка действия агента..." : before;
        }

        return partial;
    }

    public static int EstimateTokens(int characterCount) => Math.Max(1, characterCount / 4);
}

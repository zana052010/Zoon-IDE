using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoon.Core.Ai;
using Zoon.Core.Ai.Agent;
using Zoon.Core.Workspace;
using Zoon.Sdk.Models;

namespace Zoon.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly List<AgentFileCheckpoint> _taskCheckpoints = [];
    private TaskCompletionSource<bool>? _pendingApprovalTcs;
    private ChatMessageViewModel? _activeStreamingStepVm;
    private int _activeStreamingStepNumber;

    public AgentAutoApprovePolicy AgentAutoApprovePolicy { get; } = new();

    [ObservableProperty]
    private AgentMode _activeAgentMode = AgentMode.Act;

    [ObservableProperty]
    private bool _agentAutoApproveRead = true;

    [ObservableProperty]
    private bool _agentAutoApproveEdit = true;

    [ObservableProperty]
    private bool _agentAutoApproveDelete = true;

    [ObservableProperty]
    private bool _agentAutoApproveCommands = true;

    [ObservableProperty]
    private bool _hasActiveAgentTask;

    [ObservableProperty]
    private string _activeAgentTaskTitle = string.Empty;

    [ObservableProperty]
    private int _agentCurrentStep;

    [ObservableProperty]
    private int _agentMaxSteps = AutonomousAgentOrchestrator.DefaultMaxSteps;

    [ObservableProperty]
    private int _agentContextTokensUsed;

    [ObservableProperty]
    private int _agentContextTokensLimit = 128_000;

    [ObservableProperty]
    private int _agentModifiedFilesCount;

    [ObservableProperty]
    private bool _isPendingAgentApproval;

    [ObservableProperty]
    private string _pendingApprovalTitle = string.Empty;

    [ObservableProperty]
    private string _pendingApprovalTarget = string.Empty;

    [ObservableProperty]
    private string _pendingApprovalStats = string.Empty;

    public bool IsAgentActMode => ActiveAgentMode == AgentMode.Act;
    public bool IsAgentPlanMode => ActiveAgentMode == AgentMode.Plan;
    public bool HasAgentCheckpoints => _taskCheckpoints.Count > 0;
    public string AgentStepBadgeText => $"Шаг {AgentCurrentStep}/{AgentMaxSteps}";
    public string AgentFilesBadgeText => AgentModifiedFilesCount > 0 ? $"Файлов: {AgentModifiedFilesCount}" : string.Empty;
    public bool HasAgentModifiedFiles => AgentModifiedFilesCount > 0;

    public string AgentContextUsedLabel => AgentContextTokensUsed >= 1000
        ? $"{AgentContextTokensUsed / 1000.0:0.0}k"
        : AgentContextTokensUsed.ToString();

    public string AgentContextLimitLabel => $"{AgentContextTokensLimit / 1000}k";
    public double AgentContextRatio => Math.Clamp((double)AgentContextTokensUsed / Math.Max(1, AgentContextTokensLimit), 0.0, 1.0);
    public double AgentContextBarWidth => Math.Round(AgentContextRatio * 180.0, 1);

    public string AgentAutoApproveSummary => AgentAutoApprovePolicy.SummaryLabel;
    public bool HasPendingApprovalStats => !string.IsNullOrWhiteSpace(PendingApprovalStats);

    public string AutoApproveReadMenuLabel => $"{(AgentAutoApproveRead ? "✓" : "○")} Чтение и поиск файлов";
    public string AutoApproveEditMenuLabel => $"{(AgentAutoApproveEdit ? "✓" : "○")} Создание и изменение файлов";
    public string AutoApproveDeleteMenuLabel => $"{(AgentAutoApproveDelete ? "✓" : "○")} Удаление и переименование файлов";
    public string AutoApproveCommandsMenuLabel => $"{(AgentAutoApproveCommands ? "✓" : "○")} Выполнение команд терминала";

    partial void OnPendingApprovalStatsChanged(string value) => OnPropertyChanged(nameof(HasPendingApprovalStats));

    partial void OnActiveAgentModeChanged(AgentMode value)
    {
        OnPropertyChanged(nameof(IsAgentActMode));
        OnPropertyChanged(nameof(IsAgentPlanMode));
        StatusMessage = value == AgentMode.Act
            ? "AI Agent: режим Act (автономное редактирование файлов)"
            : "AI Agent: режим Plan (только чтение и планирование)";
    }

    partial void OnAgentAutoApproveReadChanged(bool value)
    {
        AgentAutoApprovePolicy.AutoApproveRead = value;
        OnPropertyChanged(nameof(AgentAutoApproveSummary));
        OnPropertyChanged(nameof(AutoApproveReadMenuLabel));
    }

    partial void OnAgentAutoApproveEditChanged(bool value)
    {
        AgentAutoApprovePolicy.AutoApproveEdit = value;
        OnPropertyChanged(nameof(AgentAutoApproveSummary));
        OnPropertyChanged(nameof(AutoApproveEditMenuLabel));
    }

    partial void OnAgentAutoApproveDeleteChanged(bool value)
    {
        AgentAutoApprovePolicy.AutoApproveDelete = value;
        OnPropertyChanged(nameof(AgentAutoApproveSummary));
        OnPropertyChanged(nameof(AutoApproveDeleteMenuLabel));
    }

    partial void OnAgentAutoApproveCommandsChanged(bool value)
    {
        AgentAutoApprovePolicy.AutoApproveCommands = value;
        OnPropertyChanged(nameof(AgentAutoApproveSummary));
        OnPropertyChanged(nameof(AutoApproveCommandsMenuLabel));
    }

    partial void OnAgentCurrentStepChanged(int value) => OnPropertyChanged(nameof(AgentStepBadgeText));
    partial void OnAgentMaxStepsChanged(int value) => OnPropertyChanged(nameof(AgentStepBadgeText));

    partial void OnAgentContextTokensUsedChanged(int value)
    {
        OnPropertyChanged(nameof(AgentContextUsedLabel));
        OnPropertyChanged(nameof(AgentContextRatio));
        OnPropertyChanged(nameof(AgentContextBarWidth));
    }

    partial void OnAgentModifiedFilesCountChanged(int value)
    {
        OnPropertyChanged(nameof(AgentFilesBadgeText));
        OnPropertyChanged(nameof(HasAgentModifiedFiles));
    }

    [RelayCommand]
    private void SetAgentMode(string? modeName)
    {
        if (Enum.TryParse<AgentMode>(modeName, ignoreCase: true, out var mode))
        {
            ActiveAgentMode = mode;
        }
    }

    [RelayCommand]
    private void EnableFullAgentAutonomy()
    {
        AgentAutoApproveRead = true;
        AgentAutoApproveEdit = true;
        AgentAutoApproveDelete = true;
        AgentAutoApproveCommands = true;
        ActiveAgentMode = AgentMode.Act;
        StatusMessage = "Включена полная автономия AI-агента (Act + Auto-approve всех действий)";
    }

    [RelayCommand]
    private void ToggleAgentAutoApproveRead() => AgentAutoApproveRead = !AgentAutoApproveRead;

    [RelayCommand]
    private void ToggleAgentAutoApproveEdit() => AgentAutoApproveEdit = !AgentAutoApproveEdit;

    [RelayCommand]
    private void ToggleAgentAutoApproveDelete() => AgentAutoApproveDelete = !AgentAutoApproveDelete;

    [RelayCommand]
    private void ToggleAgentAutoApproveCommands() => AgentAutoApproveCommands = !AgentAutoApproveCommands;

    [RelayCommand]
    private void ApprovePendingAgentAction()
    {
        IsPendingAgentApproval = false;
        _pendingApprovalTcs?.TrySetResult(true);
    }

    [RelayCommand]
    private void RejectPendingAgentAction()
    {
        IsPendingAgentApproval = false;
        _pendingApprovalTcs?.TrySetResult(false);
    }

    [RelayCommand]
    private void InspectAgentStepDiff(ChatMessageViewModel? stepVm)
    {
        if (stepVm?.Checkpoint is null) return;
        ShowAgentCheckpointDiff(stepVm.Checkpoint);
    }

    private void ShowAgentCheckpointDiff(AgentFileCheckpoint cp)
    {
        _customDiffCompareTitle = $"{cp.RelativePath} · Original ↔ Zoon Agent Changes";
        _customDiffOriginalText = cp.PreviousContent ?? string.Empty;
        IsDiffModeOpen = true;
        DiffViewUpdated?.Invoke(
            _customDiffCompareTitle,
            cp.PreviousContent ?? string.Empty,
            cp.NewContent ?? string.Empty);
    }

    [RelayCommand]
    private async Task OpenAgentStepFileAsync(ChatMessageViewModel? stepVm)
    {
        if (stepVm is null || !stepVm.HasStepTargetPath) return;
        var rel = WorkspaceToolExecutor.NormalizeRelativePath(stepVm.StepTargetPath);
        var node = _workspaceService.FindNodeByRelativePath(rel);
        if (node is not null && !node.IsDirectory)
        {
            IsDiffModeOpen = false;
            await OpenTreeItemAsync(new FileTreeItemViewModel(node, 0));
            return;
        }

        var openTab = OpenTabs.FirstOrDefault(t =>
            t.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
            t.FileName.Equals(Path.GetFileName(rel), StringComparison.OrdinalIgnoreCase));
        if (openTab is not null)
        {
            IsDiffModeOpen = false;
            ActivateTab(openTab);
        }
    }

    [RelayCommand]
    private void RevertAgentStep(ChatMessageViewModel? stepVm)
    {
        if (stepVm?.Checkpoint is null || stepVm.IsReverted) return;

        var (ok, msg) = _workspaceToolExecutor.RevertCheckpoint(stepVm.Checkpoint);
        if (ok)
        {
            stepVm.IsReverted = true;
            _taskCheckpoints.Remove(stepVm.Checkpoint);
            SyncUiAfterWorkspaceMutation(stepVm.Checkpoint.RelativePath, stepVm.Checkpoint.FullPath, deleted: !stepVm.Checkpoint.ExistedBefore, openDiff: false, checkpoint: null);
            OnPropertyChanged(nameof(HasAgentCheckpoints));
            StatusMessage = msg;
            AppendOutputAndTerminal($"[agent-revert] {msg}", TermInfoBrush);
        }
        else
        {
            StatusMessage = msg;
        }
    }

    [RelayCommand]
    private void RevertAllAgentChanges()
    {
        if (_taskCheckpoints.Count == 0) return;

        var revertedCount = 0;
        for (var i = _taskCheckpoints.Count - 1; i >= 0; i--)
        {
            var cp = _taskCheckpoints[i];
            var (ok, _) = _workspaceToolExecutor.RevertCheckpoint(cp);
            if (ok)
            {
                revertedCount++;
                foreach (var msg in ChatMessages.Where(m => ReferenceEquals(m.Checkpoint, cp)))
                {
                    msg.IsReverted = true;
                }
            }
        }

        _taskCheckpoints.Clear();
        AgentModifiedFilesCount = 0;
        RebuildVisibleTree();
        SyncAllOpenTabsFromBuffers();
        IsDiffModeOpen = false;
        OnPropertyChanged(nameof(HasAgentCheckpoints));
        StatusMessage = $"Откачено изменений агента: {revertedCount}";
        AppendOutputAndTerminal($"[agent-revert] reverted {revertedCount} file checkpoint(s)", TermInfoBrush);
    }

    private void CancelPendingAgentApproval()
    {
        IsPendingAgentApproval = false;
        _pendingApprovalTcs?.TrySetCanceled();
        _pendingApprovalTcs = null;
    }

    private void ResetAutonomousAgentState()
    {
        CancelPendingAgentApproval();
        HasActiveAgentTask = false;
        ActiveAgentTaskTitle = string.Empty;
        AgentCurrentStep = 0;
        AgentContextTokensUsed = 0;
        AgentModifiedFilesCount = 0;
        _taskCheckpoints.Clear();
        _activeStreamingStepVm = null;
        _activeStreamingStepNumber = 0;
        OnPropertyChanged(nameof(HasAgentCheckpoints));
    }

    private void RegisterAutonomousAgentCommands()
    {
        _commandRegistry.Register(new ZoonCommand("agent.modeAct", "AI Agent: Mode Act (Autonomous Editing)", "AI Agent", null, _ => { ActiveAgentMode = AgentMode.Act; return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("agent.modePlan", "AI Agent: Mode Plan (Read-Only Analysis)", "AI Agent", null, _ => { ActiveAgentMode = AgentMode.Plan; return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("agent.fullAutonomy", "AI Agent: Enable Full Autonomy (Auto-Approve All)", "AI Agent", null, _ => { EnableFullAgentAutonomy(); return Task.CompletedTask; }));
        _commandRegistry.Register(new ZoonCommand("agent.revertAll", "AI Agent: Revert All File Checkpoints", "AI Agent", null, _ => { RevertAllAgentChanges(); return Task.CompletedTask; }));
    }

    private async Task RunAutonomousAgentTaskAsync(string userPrompt)
    {
        SyncActiveAiConfigToSettings(persistToDisk: false);

        HasActiveAgentTask = true;
        ActiveAgentTaskTitle = userPrompt;
        AgentCurrentStep = 0;
        AgentContextTokensUsed = 0;

        var priorMessages = ChatMessages
            .Where(m => m.IsUser || m.IsAssistant)
            .Where(m => !string.IsNullOrWhiteSpace(m.Content))
            .Select(m => new AiChatMessage(Guid.NewGuid().ToString("N"), m.Role, m.Content, DateTimeOffset.Now))
            .ToList();

        ChatMessages.Add(new ChatMessageViewModel("user", userPrompt));

        _aiStreamCts?.Dispose();
        _aiStreamCts = new CancellationTokenSource();
        var ct = _aiStreamCts.Token;

        IsAiStreaming = true;
        AiStatusText = ActiveAgentMode == AgentMode.Act ? "Agent Working..." : "Planning...";
        _activeStreamingStepVm = null;
        _activeStreamingStepNumber = 0;

        var callbacks = new ViewModelAgentCallbacks(this);
        try
        {
            await _agentOrchestrator.RunTaskAsync(
                userPrompt,
                priorMessages,
                ActiveAgentMode,
                AgentAutoApprovePolicy,
                ActiveTab?.RelativePath,
                ActiveTab?.Document.Content,
                callbacks,
                AutonomousAgentOrchestrator.DefaultMaxSteps,
                ct);
        }
        catch (OperationCanceledException)
        {
            IsPendingAgentApproval = false;
            _pendingApprovalTcs?.TrySetCanceled();
            ChatMessages.Add(new ChatMessageViewModel("assistant", "Выполнение задачи остановлено пользователем.", AiActiveBadgeText));
        }
        catch (Exception ex)
        {
            ChatMessages.Add(new ChatMessageViewModel("assistant", $"Ошибка автономного агента: {ex.Message}", AiActiveBadgeText));
        }
        finally
        {
            IsPendingAgentApproval = false;
            IsAiStreaming = false;
            AiStatusText = "Connected";
            _activeStreamingStepVm = null;
        }
    }

    private void ExpandParentFoldersForRelativePath(string relativePath)
    {
        var normalized = WorkspaceToolExecutor.NormalizeRelativePath(relativePath);
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return;

        var current = string.Empty;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            current = string.IsNullOrEmpty(current) ? parts[i] : $"{current}/{parts[i]}";
            _expandedFolders[current] = true;
        }
    }

    private async Task OpenNodeAndOptionallyShowDiffAsync(WorkspaceNode node, bool openDiff, AgentFileCheckpoint? checkpoint)
    {
        await OpenTreeItemAsync(new FileTreeItemViewModel(node, 0));
        if (openDiff && checkpoint is not null)
        {
            ShowAgentCheckpointDiff(checkpoint);
        }
    }

    private void SyncUiAfterWorkspaceMutation(
        string? relativePath,
        string? fullPath,
        bool deleted,
        bool openDiff,
        AgentFileCheckpoint? checkpoint)
    {
        if (!deleted && !string.IsNullOrWhiteSpace(relativePath))
        {
            ExpandParentFoldersForRelativePath(relativePath);
        }

        RebuildVisibleTree();

        if (deleted)
        {
            var deadTabs = OpenTabs.Where(t =>
                (!string.IsNullOrWhiteSpace(fullPath) && t.Document.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(relativePath) && t.RelativePath.Equals(relativePath, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var dt in deadTabs)
            {
                CloseTab(dt);
            }
            return;
        }

        // Synchronize open tab or open newly created/edited file so user sees agent work live!
        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            var rel = WorkspaceToolExecutor.NormalizeRelativePath(relativePath);
            var existingTab = OpenTabs.FirstOrDefault(t =>
                t.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(fullPath) && t.Document.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase)));

            if (existingTab is not null)
            {
                existingTab.IsDirty = existingTab.Document.IsDirty;
                DocumentContentReplacedExternally?.Invoke(existingTab.Document);
                if (ReferenceEquals(ActiveTab, existingTab))
                {
                    ActiveDocumentContent = existingTab.Document.Content;
                }
                else
                {
                    ActivateTab(existingTab);
                }

                if (openDiff && checkpoint is not null)
                {
                    ShowAgentCheckpointDiff(checkpoint);
                }
                return;
            }

            var node = _workspaceService.FindNodeByRelativePath(rel);
            if (node is not null && !node.IsDirectory)
            {
                _ = OpenNodeAndOptionallyShowDiffAsync(node, openDiff, checkpoint);
                return;
            }

            // Newly created untitled buffer when no folder is open
            var doc = _documentService.OpenDocuments.FirstOrDefault(d =>
                d.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(fullPath) && d.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase)));
            if (doc is not null)
            {
                var newTab = new EditorTabViewModel(doc);
                OpenTabs.Add(newTab);
                ActivateTab(newTab);
            }
        }

        if (openDiff && checkpoint is not null)
        {
            ShowAgentCheckpointDiff(checkpoint);
        }
    }

    private void SyncAllOpenTabsFromBuffers()
    {
        foreach (var tab in OpenTabs.ToList())
        {
            tab.IsDirty = tab.Document.IsDirty;
            DocumentContentReplacedExternally?.Invoke(tab.Document);
        }

        if (ActiveTab is not null)
        {
            ActiveDocumentContent = ActiveTab.Document.Content;
        }
    }

    private sealed class ViewModelAgentCallbacks(MainWindowViewModel owner) : IAutonomousAgentCallbacks
    {
        public void OnStepStarted(int stepNumber, int maxSteps, string providerBadge)
        {
            RunOnUi(() =>
            {
                owner.AgentCurrentStep = stepNumber;
                owner.AgentMaxSteps = maxSteps;
                owner.AiStatusText = $"Step {stepNumber} · {owner.ActiveAgentMode}";
                owner._activeStreamingStepNumber = stepNumber;
                owner._activeStreamingStepVm = new ChatMessageViewModel("assistant", string.Empty, providerBadge);
                owner.ChatMessages.Add(owner._activeStreamingStepVm);
            });
        }

        public void OnStreamingProseUpdated(int stepNumber, string proseText, int estimatedTokens)
        {
            RunOnUi(() =>
            {
                owner.AgentContextTokensUsed = estimatedTokens;
                if (owner._activeStreamingStepVm is not null && owner._activeStreamingStepNumber == stepNumber)
                {
                    owner._activeStreamingStepVm.Content = proseText;
                }
            });
        }

        public async Task<bool> RequestManualApprovalAsync(AgentPendingApproval pending, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

            RunOnUi(() =>
            {
                owner._pendingApprovalTcs = tcs;
                owner.PendingApprovalTitle = pending.ActionHeader;
                owner.PendingApprovalTarget = pending.TargetLabel;
                owner.PendingApprovalStats = pending.AddedLines > 0 || pending.RemovedLines > 0
                    ? $"+{pending.AddedLines} / -{pending.RemovedLines}"
                    : string.Empty;
                owner.IsPendingAgentApproval = true;
                owner.AiStatusText = "Awaiting Save/Reject";

                if (pending.PreviewOriginalText is not null || pending.PreviewModifiedText is not null)
                {
                    owner.IsDiffModeOpen = true;
                    owner.DiffViewUpdated?.Invoke(
                        $"{pending.TargetLabel} · Original ↔ Proposed Agent Changes",
                        pending.PreviewOriginalText ?? string.Empty,
                        pending.PreviewModifiedText ?? string.Empty);
                }
            });

            return await tcs.Task;
        }

        public void OnToolExecuted(int stepNumber, AgentToolCall call, AgentToolExecutionResult result, int estimatedTokens)
        {
            RunOnUi(() =>
            {
                owner.AgentContextTokensUsed = estimatedTokens;

                // Remove empty streaming placeholder before adding the clean structured Cline step card
                if (owner._activeStreamingStepVm is not null && string.IsNullOrWhiteSpace(owner._activeStreamingStepVm.Content))
                {
                    owner.ChatMessages.Remove(owner._activeStreamingStepVm);
                    owner._activeStreamingStepVm = null;
                }

                var stepVm = ChatMessageViewModel.CreateAgentStep(stepNumber, call, result, owner.AiActiveBadgeText);
                owner.ChatMessages.Add(stepVm);

                if (result.Success && result.Checkpoint is not null)
                {
                    owner._taskCheckpoints.Add(result.Checkpoint);
                    owner.AgentModifiedFilesCount = owner._taskCheckpoints
                        .Select(c => c.RelativePath)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count();
                    owner.OnPropertyChanged(nameof(owner.HasAgentCheckpoints));

                    owner.SyncUiAfterWorkspaceMutation(
                        result.Checkpoint.RelativePath,
                        result.Checkpoint.FullPath,
                        deleted: call.Kind == AgentToolKind.DeleteFile,
                        openDiff: call.Kind is AgentToolKind.WriteToFile or AgentToolKind.ReplaceInFile,
                        checkpoint: result.Checkpoint);
                }

                owner.AppendOutputAndTerminal(
                    $"[ai-agent #{stepNumber}] {result.UiTitle}: {result.TargetPath ?? string.Empty} {result.DetailText ?? string.Empty}".Trim(),
                    result.Success ? TermSuccessBrush : TermErrorBrush);
            });
        }

        public void OnTaskCompleted(string finalSummary, int totalSteps, int estimatedTokens)
        {
            RunOnUi(() =>
            {
                owner.AgentCurrentStep = totalSteps;
                owner.AgentContextTokensUsed = estimatedTokens;

                if (owner._activeStreamingStepVm is not null && string.IsNullOrWhiteSpace(owner._activeStreamingStepVm.Content))
                {
                    owner.ChatMessages.Remove(owner._activeStreamingStepVm);
                    owner._activeStreamingStepVm = null;
                }

                if (!string.IsNullOrWhiteSpace(finalSummary))
                {
                    var lastMsg = owner.ChatMessages.LastOrDefault();
                    if (lastMsg is null || !lastMsg.IsAssistant || !string.Equals(lastMsg.Content.Trim(), finalSummary.Trim(), StringComparison.Ordinal))
                    {
                        owner.ChatMessages.Add(new ChatMessageViewModel("assistant", finalSummary, owner.AiActiveBadgeText));
                    }
                }

                owner.StatusMessage = $"AI Agent завершил задачу (шагов: {totalSteps})";
            });
        }
    }
}

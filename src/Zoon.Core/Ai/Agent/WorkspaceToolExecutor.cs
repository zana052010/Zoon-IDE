using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Zoon.Core.Documents;
using Zoon.Core.Workspace;

namespace Zoon.Core.Ai.Agent;

/// <summary>
/// Безопасный исполнитель инструментов автономного AI-агента (Cline-style):
/// - Создаёт, читает, точечно редактирует (SEARCH/REPLACE), переименовывает и удаляет файлы в воркспейсе;
/// - Выполняет поиск по файлам и запускает команды сборки/тестов;
/// - Жёстко ограничивает операции корнем открытого проекта (защита от path traversal '..' и удаления .git);
/// - Создаёт снимки (Checkpoints) перед каждым изменением для мгновенного отката/восстановления.
/// </summary>
public sealed class WorkspaceToolExecutor(WorkspaceService workspaceService, DocumentService documentService)
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", ".idea", "dist", "build", "__pycache__"
    };

    public string BuildWorkspaceOverview()
    {
        if (!workspaceService.HasOpenWorkspace)
        {
            var openNames = documentService.OpenDocuments.Select(d => d.RelativePath).ToList();
            return openNames.Count > 0
                ? $"No folder open. Open scratch buffers: {string.Join(", ", openNames)}"
                : "No workspace folder is currently open. You can still create scratch files via <write_to_file> or ask the user to open a folder.";
        }

        var rootName = workspaceService.CurrentAnalysis?.Name ?? "workspace";
        var rootPath = workspaceService.IsDemoWorkspace ? "virtual://zoon" : workspaceService.CurrentAnalysis?.RootPath;
        var files = workspaceService.EnumerateAllFiles().Take(45).Select(f => f.RelativePath).ToList();
        var more = workspaceService.EnumerateAllFiles().Count() - files.Count;

        var sb = new StringBuilder();
        sb.AppendLine($"Workspace: {rootName} ({rootPath})");
        sb.AppendLine($"Files ({files.Count}{(more > 0 ? $" +{more} more" : string.Empty)}):");
        foreach (var f in files)
        {
            sb.AppendLine($"- {f}");
        }
        return sb.ToString().TrimEnd();
    }

    public AgentPendingApproval BuildPendingApproval(AgentToolCall call)
    {
        var path = NormalizeRelativePath(call.Path ?? ".");
        string? orig = null;
        string? mod = null;
        var added = 0;
        var removed = 0;

        switch (call.Kind)
        {
            case AgentToolKind.WriteToFile:
                TryReadExistingContent(path, out orig);
                mod = call.Content ?? string.Empty;
                (added, removed) = AgentToolProtocol.CountSimpleLineDiff(orig, mod);
                return new AgentPendingApproval(
                    call,
                    orig is null ? "Агент хочет создать файл:" : "Агент хочет перезаписать файл:",
                    path,
                    orig ?? string.Empty,
                    mod,
                    added,
                    removed);

            case AgentToolKind.ReplaceInFile:
                TryReadExistingContent(path, out orig);
                var (ok, patched, _, _) = AgentToolProtocol.ApplySearchReplaceDiff(orig ?? string.Empty, call.Diff ?? string.Empty);
                mod = ok ? patched : (orig ?? string.Empty);
                (added, removed) = AgentToolProtocol.CountSimpleLineDiff(orig, mod);
                return new AgentPendingApproval(
                    call,
                    "Агент хочет изменить файл:",
                    path,
                    orig ?? string.Empty,
                    mod,
                    added,
                    removed);

            case AgentToolKind.DeleteFile:
                TryReadExistingContent(path, out orig);
                (added, removed) = AgentToolProtocol.CountSimpleLineDiff(orig, string.Empty);
                return new AgentPendingApproval(
                    call,
                    "Агент хочет удалить файл:",
                    path,
                    orig ?? string.Empty,
                    string.Empty,
                    0,
                    removed);

            case AgentToolKind.RenameFile:
                return new AgentPendingApproval(
                    call,
                    "Агент хочет переименовать файл:",
                    $"{path} → {NormalizeRelativePath(call.NewPath ?? string.Empty)}",
                    null,
                    null,
                    0,
                    0);

            case AgentToolKind.ExecuteCommand:
                return new AgentPendingApproval(
                    call,
                    "Агент хочет выполнить команду:",
                    call.Command ?? string.Empty,
                    null,
                    null,
                    0,
                    0);

            default:
                return new AgentPendingApproval(call, "Агент запрашивает действие:", path, null, null, 0, 0);
        }
    }

    public async Task<AgentToolExecutionResult> ExecuteAsync(
        AgentToolCall call,
        AgentMode mode,
        CancellationToken cancellationToken = default)
    {
        if (mode == AgentMode.Plan && IsMutatingTool(call.Kind))
        {
            return new AgentToolExecutionResult(
                false,
                call.Kind,
                "Error: Current mode is PLAN (read-only). File modifications and commands are blocked until the user switches to ACT mode.",
                "Заблокировано в режиме Plan",
                call.Path ?? call.Command);
        }

        try
        {
            return call.Kind switch
            {
                AgentToolKind.ListFiles => ExecuteListFiles(call),
                AgentToolKind.ReadFile => await ExecuteReadFileAsync(call, cancellationToken),
                AgentToolKind.SearchFiles => await ExecuteSearchFilesAsync(call, cancellationToken),
                AgentToolKind.WriteToFile => await ExecuteWriteToFileAsync(call, cancellationToken),
                AgentToolKind.ReplaceInFile => await ExecuteReplaceInFileAsync(call, cancellationToken),
                AgentToolKind.DeleteFile => ExecuteDeleteFile(call),
                AgentToolKind.RenameFile => ExecuteRenameFile(call),
                AgentToolKind.ExecuteCommand => await ExecuteCommandAsync(call, cancellationToken),
                AgentToolKind.AttemptCompletion => new AgentToolExecutionResult(
                    true,
                    AgentToolKind.AttemptCompletion,
                    call.ResultText ?? "Task completed.",
                    "Задача завершена",
                    null,
                    call.ResultText),
                _ => new AgentToolExecutionResult(false, call.Kind, "Unsupported tool.", "Неизвестный инструмент", null)
            };
        }
        catch (Exception ex)
        {
            return new AgentToolExecutionResult(
                false,
                call.Kind,
                $"Tool error ({call.Kind}): {ex.Message}",
                $"Ошибка: {call.Kind}",
                call.Path ?? call.Command,
                ex.Message);
        }
    }

    public (bool Success, string Message) RevertCheckpoint(AgentFileCheckpoint checkpoint)
    {
        try
        {
            if (workspaceService.IsDemoWorkspace || checkpoint.FullPath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase))
            {
                if (!checkpoint.ExistedBefore)
                {
                    var node = workspaceService.FindNodeByRelativePath(checkpoint.RelativePath);
                    if (node is not null) workspaceService.DeleteNode(node);
                    documentService.CloseByPathPrefix(checkpoint.FullPath);
                    return (true, $"Удалён созданный файл {checkpoint.RelativePath}");
                }

                workspaceService.UpsertVirtualFile(checkpoint.RelativePath, checkpoint.PreviousContent ?? string.Empty);
                var openDoc = documentService.OpenDocuments.FirstOrDefault(d =>
                    d.FullPath.Equals(checkpoint.FullPath, StringComparison.OrdinalIgnoreCase));
                if (openDoc is not null)
                {
                    openDoc.Content = checkpoint.PreviousContent ?? string.Empty;
                    openDoc.OriginalContent = openDoc.Content;
                    openDoc.IsDirty = false;
                }
                return (true, $"Восстановлен файл {checkpoint.RelativePath}");
            }

            if (!string.IsNullOrWhiteSpace(checkpoint.RenamedFromFullPath))
            {
                if (File.Exists(checkpoint.FullPath))
                {
                    var origDir = Path.GetDirectoryName(checkpoint.RenamedFromFullPath);
                    if (!string.IsNullOrWhiteSpace(origDir)) Directory.CreateDirectory(origDir);
                    File.Move(checkpoint.FullPath, checkpoint.RenamedFromFullPath, overwrite: true);
                }
                workspaceService.RefreshTree();
                return (true, $"Возвращено имя {checkpoint.RenamedFromRelativePath}");
            }

            if (!checkpoint.ExistedBefore)
            {
                if (File.Exists(checkpoint.FullPath))
                {
                    File.Delete(checkpoint.FullPath);
                }
                documentService.CloseByPathPrefix(checkpoint.FullPath);
                workspaceService.RefreshTree();
                return (true, $"Откат: удалён созданный файл {checkpoint.RelativePath}");
            }

            var parentDir = Path.GetDirectoryName(checkpoint.FullPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }
            File.WriteAllText(checkpoint.FullPath, checkpoint.PreviousContent ?? string.Empty, Encoding.UTF8);

            var liveDoc = documentService.OpenDocuments.FirstOrDefault(d =>
                d.FullPath.Equals(checkpoint.FullPath, StringComparison.OrdinalIgnoreCase));
            if (liveDoc is not null)
            {
                liveDoc.Content = checkpoint.PreviousContent ?? string.Empty;
                liveDoc.OriginalContent = liveDoc.Content;
                liveDoc.IsDirty = false;
            }

            workspaceService.RefreshTree();
            return (true, $"Восстановлена исходная версия {checkpoint.RelativePath}");
        }
        catch (Exception ex)
        {
            return (false, $"Не удалось откатить {checkpoint.RelativePath}: {ex.Message}");
        }
    }

    public static bool IsMutatingTool(AgentToolKind kind) =>
        kind is AgentToolKind.WriteToFile
            or AgentToolKind.ReplaceInFile
            or AgentToolKind.DeleteFile
            or AgentToolKind.RenameFile
            or AgentToolKind.ExecuteCommand;

    // ==================== TOOL IMPLEMENTATIONS ====================

    private AgentToolExecutionResult ExecuteListFiles(AgentToolCall call)
    {
        var rel = NormalizeRelativePath(call.Path ?? ".");
        var entries = new List<string>();

        if (workspaceService.IsDemoWorkspace)
        {
            foreach (var f in workspaceService.EnumerateAllFiles())
            {
                if (rel == "." || f.RelativePath.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase) || f.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase))
                {
                    entries.Add(f.RelativePath);
                }
            }
        }
        else if (workspaceService.HasRealWorkspace)
        {
            var fullDir = ResolveSafeDiskPath(rel, allowRoot: true);
            if (!Directory.Exists(fullDir))
            {
                return new AgentToolExecutionResult(false, AgentToolKind.ListFiles, $"Directory not found: {rel}", "Папка не найдена", rel);
            }

            var root = Path.GetFullPath(workspaceService.CurrentAnalysis!.RootPath);
            EnumerateSafeEntries(root, fullDir, call.Recursive, 0, call.Recursive ? 5 : 0, entries);
        }
        else
        {
            entries.AddRange(documentService.OpenDocuments.Select(d => d.RelativePath));
        }

        var output = entries.Count == 0
            ? $"(empty directory: {rel})"
            : string.Join('\n', entries.Take(220));

        return new AgentToolExecutionResult(
            true,
            AgentToolKind.ListFiles,
            output,
            "Просмотрена директория",
            rel == "." ? "/" : rel,
            $"Найдено элементов: {entries.Count}");
    }

    private async Task<AgentToolExecutionResult> ExecuteReadFileAsync(AgentToolCall call, CancellationToken ct)
    {
        var rel = NormalizeRelativePath(call.Path ?? string.Empty);
        if (string.IsNullOrWhiteSpace(rel) || rel == ".")
        {
            return new AgentToolExecutionResult(false, AgentToolKind.ReadFile, "Missing <path> for read_file.", "Не указан путь", null);
        }

        if (!TryReadExistingContent(rel, out var content, out _))
        {
            return new AgentToolExecutionResult(false, AgentToolKind.ReadFile, $"File not found: {rel}", "Файл не найден", rel);
        }

        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();

        var lines = (content ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder();
        var maxLines = Math.Min(lines.Length, 500);
        for (var i = 0; i < maxLines; i++)
        {
            sb.Append(i + 1).Append(" | ").AppendLine(lines[i]);
            if (sb.Length > 22_000)
            {
                sb.AppendLine($"... [truncated at line {i + 1} of {lines.Length}]");
                break;
            }
        }

        return new AgentToolExecutionResult(
            true,
            AgentToolKind.ReadFile,
            sb.ToString(),
            "Прочитан файл",
            rel,
            $"{lines.Length} строк");
    }

    private async Task<AgentToolExecutionResult> ExecuteSearchFilesAsync(AgentToolCall call, CancellationToken ct)
    {
        var pattern = call.Pattern ?? string.Empty;
        var rel = NormalizeRelativePath(call.Path ?? ".");
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return new AgentToolExecutionResult(false, AgentToolKind.SearchFiles, "Missing <regex> pattern.", "Пустой запрос поиска", rel);
        }

        Regex? regex = null;
        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));
        }
        catch
        {
            // Fall back to literal case-insensitive substring search
        }

        var hits = new List<string>();
        var files = workspaceService.EnumerateAllFiles()
            .Where(f => rel == "." || f.RelativePath.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase) || f.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase));

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!TryReadExistingContent(file.RelativePath, out var text, out _)) continue;
            var lines = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var matched = regex is not null
                    ? regex.IsMatch(lines[i])
                    : lines[i].Contains(pattern, StringComparison.OrdinalIgnoreCase);

                if (matched)
                {
                    var preview = lines[i].Trim();
                    if (preview.Length > 140) preview = preview[..140] + "...";
                    hits.Add($"{file.RelativePath}:{i + 1}: {preview}");
                    if (hits.Count >= 60) break;
                }
            }
            if (hits.Count >= 60) break;
        }

        await Task.CompletedTask;
        var outText = hits.Count == 0 ? $"No matches found for '{pattern}' in '{rel}'." : string.Join('\n', hits);
        return new AgentToolExecutionResult(
            true,
            AgentToolKind.SearchFiles,
            outText,
            "Поиск по проекту",
            pattern,
            $"Совпадений: {hits.Count}");
    }

    private async Task<AgentToolExecutionResult> ExecuteWriteToFileAsync(AgentToolCall call, CancellationToken ct)
    {
        var rel = NormalizeRelativePath(call.Path ?? string.Empty);
        if (string.IsNullOrWhiteSpace(rel) || rel == ".")
        {
            return new AgentToolExecutionResult(false, AgentToolKind.WriteToFile, "Missing <path> for write_to_file.", "Не указан путь", null);
        }

        var newContent = call.Content ?? string.Empty;
        var existed = TryReadExistingContent(rel, out var prevContent, out var existingFullPath);
        var (added, removed) = AgentToolProtocol.CountSimpleLineDiff(prevContent, newContent);

        string targetFullPath;
        if (workspaceService.IsDemoWorkspace)
        {
            var node = workspaceService.UpsertVirtualFile(rel, newContent);
            targetFullPath = node.FullPath;
        }
        else if (workspaceService.HasRealWorkspace)
        {
            targetFullPath = ResolveSafeDiskPath(rel, allowRoot: false);
            var dir = Path.GetDirectoryName(targetFullPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(targetFullPath, newContent, Encoding.UTF8, ct);
            workspaceService.RefreshTree();
        }
        else
        {
            // No workspace folder open: create or update an untitled scratch buffer cleanly!
            var existingDoc = documentService.OpenDocuments.FirstOrDefault(d =>
                d.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
                d.FileName.Equals(Path.GetFileName(rel), StringComparison.OrdinalIgnoreCase));

            if (existingDoc is not null)
            {
                existingDoc.Content = newContent;
                existingDoc.IsDirty = true;
                targetFullPath = existingDoc.FullPath;
            }
            else
            {
                var created = documentService.CreateUntitled(Path.GetFileName(rel), newContent);
                targetFullPath = created.FullPath;
            }
        }

        SyncOpenDocumentBuffer(targetFullPath, newContent);

        var checkpoint = new AgentFileCheckpoint(
            rel,
            existingFullPath ?? targetFullPath,
            existed,
            prevContent,
            newContent);

        var actionVerb = existed ? "Перезаписан файл" : "Создан файл";
        return new AgentToolExecutionResult(
            true,
            AgentToolKind.WriteToFile,
            $"Successfully {(existed ? "updated" : "created")} '{rel}' (+{added} / -{removed} lines).",
            actionVerb,
            rel,
            $"+{added} / -{removed} строк",
            added,
            removed,
            checkpoint);
    }

    private async Task<AgentToolExecutionResult> ExecuteReplaceInFileAsync(AgentToolCall call, CancellationToken ct)
    {
        var rel = NormalizeRelativePath(call.Path ?? string.Empty);
        if (string.IsNullOrWhiteSpace(rel) || rel == ".")
        {
            return new AgentToolExecutionResult(false, AgentToolKind.ReplaceInFile, "Missing <path> for replace_in_file.", "Не указан путь", null);
        }

        if (!TryReadExistingContent(rel, out var original, out var fullPath))
        {
            return new AgentToolExecutionResult(false, AgentToolKind.ReplaceInFile, $"Cannot edit '{rel}': file does not exist. Use <write_to_file> to create it.", "Файл не найден", rel);
        }

        var (ok, updated, blocks, err) = AgentToolProtocol.ApplySearchReplaceDiff(original ?? string.Empty, call.Diff ?? string.Empty);
        if (!ok)
        {
            return new AgentToolExecutionResult(false, AgentToolKind.ReplaceInFile, $"replace_in_file failed on '{rel}': {err}", "Не удалось применить правку", rel, err);
        }

        if (workspaceService.IsDemoWorkspace)
        {
            workspaceService.UpsertVirtualFile(rel, updated);
        }
        else if (workspaceService.HasRealWorkspace && !string.IsNullOrWhiteSpace(fullPath))
        {
            await File.WriteAllTextAsync(fullPath, updated, Encoding.UTF8, ct);
            workspaceService.RefreshTree();
        }

        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            SyncOpenDocumentBuffer(fullPath, updated);
        }

        var (added, removed) = AgentToolProtocol.CountSimpleLineDiff(original, updated);
        var checkpoint = new AgentFileCheckpoint(
            rel,
            fullPath ?? rel,
            ExistedBefore: true,
            PreviousContent: original,
            NewContent: updated);

        return new AgentToolExecutionResult(
            true,
            AgentToolKind.ReplaceInFile,
            $"Successfully applied {blocks} SEARCH/REPLACE block(s) to '{rel}' (+{added} / -{removed} lines).",
            "Изменён файл",
            rel,
            $"+{added} / -{removed} · блоков: {blocks}",
            added,
            removed,
            checkpoint);
    }

    private AgentToolExecutionResult ExecuteDeleteFile(AgentToolCall call)
    {
        var rel = NormalizeRelativePath(call.Path ?? string.Empty);
        if (string.IsNullOrWhiteSpace(rel) || rel == ".")
        {
            return new AgentToolExecutionResult(false, AgentToolKind.DeleteFile, "Missing <path> for delete_file.", "Не указан путь", null);
        }

        if (rel.Equals(".git", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
        {
            return new AgentToolExecutionResult(false, AgentToolKind.DeleteFile, "Refused: deleting .git metadata is prohibited.", "Удаление .git запрещено", rel);
        }

        var existed = TryReadExistingContent(rel, out var prevContent, out var fullPath);
        var (_, removed) = AgentToolProtocol.CountSimpleLineDiff(prevContent, string.Empty);

        if (workspaceService.IsDemoWorkspace)
        {
            var node = workspaceService.FindNodeByRelativePath(rel);
            if (node is null)
            {
                return new AgentToolExecutionResult(false, AgentToolKind.DeleteFile, $"File not found: {rel}", "Файл не найден", rel);
            }
            fullPath = node.FullPath;
            workspaceService.DeleteNode(node);
            documentService.CloseByPathPrefix(node.FullPath);
        }
        else if (workspaceService.HasRealWorkspace)
        {
            fullPath = ResolveSafeDiskPath(rel, allowRoot: false);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
            else if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }
            else
            {
                return new AgentToolExecutionResult(false, AgentToolKind.DeleteFile, $"Path not found: {rel}", "Путь не найден", rel);
            }

            documentService.CloseByPathPrefix(fullPath);
            workspaceService.RefreshTree();
        }
        else
        {
            return new AgentToolExecutionResult(false, AgentToolKind.DeleteFile, "No workspace folder is open.", "Папка проекта не открыта", rel);
        }

        var checkpoint = new AgentFileCheckpoint(
            rel,
            fullPath ?? rel,
            ExistedBefore: existed,
            PreviousContent: prevContent,
            NewContent: null);

        return new AgentToolExecutionResult(
            true,
            AgentToolKind.DeleteFile,
            $"Successfully deleted '{rel}'.",
            "Удалён файл",
            rel,
            removed > 0 ? $"-{removed} строк" : "удалено",
            0,
            removed,
            checkpoint);
    }

    private AgentToolExecutionResult ExecuteRenameFile(AgentToolCall call)
    {
        var oldRel = NormalizeRelativePath(call.Path ?? string.Empty);
        var newRel = NormalizeRelativePath(call.NewPath ?? string.Empty);
        if (string.IsNullOrWhiteSpace(oldRel) || string.IsNullOrWhiteSpace(newRel))
        {
            return new AgentToolExecutionResult(false, AgentToolKind.RenameFile, "Both <old_path> and <new_path> are required.", "Не указаны пути", oldRel);
        }

        if (!workspaceService.HasRealWorkspace)
        {
            return new AgentToolExecutionResult(false, AgentToolKind.RenameFile, "Rename requires an open workspace folder.", "Папка проекта не открыта", oldRel);
        }

        var oldFull = ResolveSafeDiskPath(oldRel, allowRoot: false);
        var newFull = ResolveSafeDiskPath(newRel, allowRoot: false);
        if (!File.Exists(oldFull))
        {
            return new AgentToolExecutionResult(false, AgentToolKind.RenameFile, $"Source file not found: {oldRel}", "Файл не найден", oldRel);
        }

        var destDir = Path.GetDirectoryName(newFull);
        if (!string.IsNullOrWhiteSpace(destDir)) Directory.CreateDirectory(destDir);
        File.Move(oldFull, newFull, overwrite: true);
        workspaceService.RefreshTree();

        var checkpoint = new AgentFileCheckpoint(
            newRel,
            newFull,
            ExistedBefore: true,
            PreviousContent: null,
            NewContent: null,
            RenamedFromRelativePath: oldRel,
            RenamedFromFullPath: oldFull);

        return new AgentToolExecutionResult(
            true,
            AgentToolKind.RenameFile,
            $"Renamed '{oldRel}' -> '{newRel}'.",
            "Переименован файл",
            $"{oldRel} → {newRel}",
            null,
            0,
            0,
            checkpoint);
    }

    private async Task<AgentToolExecutionResult> ExecuteCommandAsync(AgentToolCall call, CancellationToken ct)
    {
        var command = call.Command?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(command))
        {
            return new AgentToolExecutionResult(false, AgentToolKind.ExecuteCommand, "Empty command.", "Пустая команда", null);
        }

        var cwd = workspaceService.HasRealWorkspace
            ? workspaceService.CurrentAnalysis!.RootPath
            : Environment.CurrentDirectory;

        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var psi = new ProcessStartInfo
        {
            FileName = isWin ? "cmd.exe" : "/bin/bash",
            WorkingDirectory = Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (isWin)
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.ArgumentList.Add("-lc");
            psi.ArgumentList.Add(command);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить shell-процесс.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        await proc.WaitForExitAsync(timeoutCts.Token);

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        var combined = (stdout + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : "\n[stderr]\n" + stderr)).Trim();
        if (combined.Length > 8000)
        {
            combined = combined[..8000] + "\n... [output truncated]";
        }

        var ok = proc.ExitCode == 0;
        var modelOut = $"Command: {command}\nExitCode: {proc.ExitCode}\n{(string.IsNullOrEmpty(combined) ? "(no output)" : combined)}";

        return new AgentToolExecutionResult(
            ok,
            AgentToolKind.ExecuteCommand,
            modelOut,
            ok ? "Выполнена команда" : $"Команда завершилась с кодом {proc.ExitCode}",
            command,
            string.IsNullOrEmpty(combined) ? $"exit {proc.ExitCode}" : combined);
    }

    // ==================== SAFE PATH & BUFFER SYNC HELPERS ====================

    public bool TryReadExistingContent(string relativePath, out string? content) =>
        TryReadExistingContent(relativePath, out content, out _);

    private bool TryReadExistingContent(string relativePath, out string? content, out string? resolvedFullPath)
    {
        content = null;
        resolvedFullPath = null;
        var rel = NormalizeRelativePath(relativePath);

        // Prefer live open editor buffer if currently open in IDE
        var openDoc = documentService.OpenDocuments.FirstOrDefault(d =>
            d.RelativePath.Equals(rel, StringComparison.OrdinalIgnoreCase) ||
            (!workspaceService.HasRealWorkspace && d.FileName.Equals(Path.GetFileName(rel), StringComparison.OrdinalIgnoreCase)));
        if (openDoc is not null)
        {
            content = openDoc.Content;
            resolvedFullPath = openDoc.FullPath;
            return true;
        }

        if (workspaceService.IsDemoWorkspace)
        {
            var node = workspaceService.FindNodeByRelativePath(rel);
            if (node is not null && !node.IsDirectory)
            {
                content = node.VirtualContent ?? string.Empty;
                resolvedFullPath = node.FullPath;
                return true;
            }
            return false;
        }

        if (workspaceService.HasRealWorkspace)
        {
            var full = ResolveSafeDiskPath(rel, allowRoot: false);
            if (File.Exists(full))
            {
                content = File.ReadAllText(full, Encoding.UTF8);
                resolvedFullPath = full;
                return true;
            }
        }

        return false;
    }

    private void SyncOpenDocumentBuffer(string fullPath, string newContent)
    {
        var openDoc = documentService.OpenDocuments.FirstOrDefault(d =>
            d.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        if (openDoc is not null)
        {
            openDoc.Content = newContent;
            openDoc.OriginalContent = newContent;
            openDoc.IsDirty = false;
        }
    }

    public string ResolveSafeDiskPath(string relativePath, bool allowRoot)
    {
        var rootRaw = workspaceService.CurrentAnalysis?.RootPath
            ?? throw new InvalidOperationException("Папка проекта не открыта.");
        var root = Path.GetFullPath(rootRaw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var cleaned = NormalizeRelativePath(relativePath);
        if (cleaned == ".")
        {
            if (!allowRoot) throw new InvalidOperationException("Недопустимая операция над корневой папкой проекта.");
            return root;
        }

        var candidate = Path.GetFullPath(Path.Combine(root, cleaned.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = root + Path.DirectorySeparatorChar;
        var inside = candidate.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                     candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);

        if (!inside)
        {
            throw new UnauthorizedAccessException($"Доступ за пределы папки проекта запрещён: '{relativePath}'.");
        }

        if (!allowRoot && candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Нельзя перезаписать или удалить корень проекта.");
        }

        return candidate;
    }

    public static string NormalizeRelativePath(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim().Replace('\\', '/');
        while (trimmed.StartsWith("./", StringComparison.Ordinal)) trimmed = trimmed[2..];
        trimmed = trimmed.TrimStart('/');
        return string.IsNullOrWhiteSpace(trimmed) ? "." : trimmed;
    }

    private static void EnumerateSafeEntries(
        string workspaceRoot,
        string dir,
        bool recursive,
        int depth,
        int maxDepth,
        List<string> results)
    {
        if (results.Count >= 220 || depth > maxDepth) return;
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (IgnoredDirectories.Contains(name)) continue;
                var rel = Path.GetRelativePath(workspaceRoot, sub).Replace('\\', '/') + "/";
                results.Add(rel);
                if (recursive && depth < maxDepth)
                {
                    EnumerateSafeEntries(workspaceRoot, sub, true, depth + 1, maxDepth, results);
                }
                if (results.Count >= 220) return;
            }

            foreach (var file in Directory.EnumerateFiles(dir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(Path.GetRelativePath(workspaceRoot, file).Replace('\\', '/'));
                if (results.Count >= 220) return;
            }
        }
        catch
        {
            // Ignore inaccessible subdirectories
        }
    }
}

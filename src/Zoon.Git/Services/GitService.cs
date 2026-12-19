using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Zoon.Editor.Diff;
using Zoon.Editor.Margins;

namespace Zoon.Git.Services;

public sealed record GitFileStatusItem(
    string RelativePath,
    string StatusCode,
    bool IsStaged,
    bool IsUntracked);

public sealed record GitCommitEntry(string ShortHash, string Author, string RelativeDate, string Message);

public sealed record GitStatusSnapshot(
    bool IsGitRepository,
    string CurrentBranch,
    IReadOnlyList<string> Branches,
    IReadOnlyList<GitFileStatusItem> StagedChanges,
    IReadOnlyList<GitFileStatusItem> UnstagedChanges,
    IReadOnlyList<GitCommitEntry> RecentCommits);

/// <summary>
/// Полноценный Git-клиент Zoon IDE:
/// status, branches, checkout, stage/unstage, commit, diff против HEAD, лог коммитов и расчёт Gutter Diff.
/// </summary>
public sealed class GitService
{
    public async Task<GitStatusSnapshot> GetStatusAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) ||
            workspaceRoot.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(workspaceRoot))
        {
            return new GitStatusSnapshot(false, "main", ["main"], [], [], []);
        }

        var (checkCode, _, _) = await RunGitAsync(workspaceRoot, "rev-parse --is-inside-work-tree", cancellationToken);
        if (checkCode != 0)
        {
            return new GitStatusSnapshot(false, "main", ["main"], [], [], []);
        }

        var (_, branchOut, _) = await RunGitAsync(workspaceRoot, "branch --show-current", cancellationToken);
        var currentBranch = string.IsNullOrWhiteSpace(branchOut) ? "HEAD" : branchOut.Trim();

        var (_, allBranchesOut, _) = await RunGitAsync(workspaceRoot, "branch --format=%(refname:short)", cancellationToken);
        var branches = allBranchesOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (branches.Count == 0) branches.Add(currentBranch);

        var (_, statusOut, _) = await RunGitAsync(workspaceRoot, "status --porcelain=v1", cancellationToken);
        var staged = new List<GitFileStatusItem>();
        var unstaged = new List<GitFileStatusItem>();

        foreach (var rawLine in statusOut.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (rawLine.Length < 4) continue;
            var x = rawLine[0];
            var y = rawLine[1];
            var path = rawLine[3..].Trim().Trim('"');

            if (x == '?' && y == '?')
            {
                unstaged.Add(new GitFileStatusItem(path, "U", IsStaged: false, IsUntracked: true));
                continue;
            }

            if (x != ' ' && x != '?')
            {
                staged.Add(new GitFileStatusItem(path, x.ToString(), IsStaged: true, IsUntracked: false));
            }

            if (y != ' ')
            {
                unstaged.Add(new GitFileStatusItem(path, y.ToString(), IsStaged: false, IsUntracked: false));
            }
        }

        var commits = new List<GitCommitEntry>();
        var (logCode, logOut, _) = await RunGitAsync(workspaceRoot, "log -n 10 --pretty=format:%h|%an|%ar|%s", cancellationToken);
        if (logCode == 0 && !string.IsNullOrWhiteSpace(logOut))
        {
            foreach (var line in logOut.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('|', 4);
                if (parts.Length == 4)
                {
                    commits.Add(new GitCommitEntry(parts[0], parts[1], parts[2], parts[3]));
                }
            }
        }

        return new GitStatusSnapshot(true, currentBranch, branches, staged, unstaged, commits);
    }

    public async Task<bool> StageFileAsync(string workspaceRoot, string relativePath, CancellationToken cancellationToken = default)
    {
        var (code, _, _) = await RunGitAsync(workspaceRoot, $"add -- \"{relativePath}\"", cancellationToken);
        return code == 0;
    }

    public async Task<bool> StageAllAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        var (code, _, _) = await RunGitAsync(workspaceRoot, "add -A", cancellationToken);
        return code == 0;
    }

    public async Task<bool> UnstageFileAsync(string workspaceRoot, string relativePath, CancellationToken cancellationToken = default)
    {
        var (code, _, _) = await RunGitAsync(workspaceRoot, $"reset HEAD -- \"{relativePath}\"", cancellationToken);
        return code == 0;
    }

    public async Task<(bool Success, string Output)> CommitAsync(string workspaceRoot, string message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return (false, "Введите сообщение коммита.");
        }

        var escaped = message.Replace("\"", "\\\"", StringComparison.Ordinal);
        var (code, stdout, stderr) = await RunGitAsync(workspaceRoot, $"commit -m \"{escaped}\"", cancellationToken);
        return (code == 0, code == 0 ? stdout : stderr);
    }

    public async Task<(bool Success, string Output)> CheckoutBranchAsync(string workspaceRoot, string branchName, bool createNew = false, CancellationToken cancellationToken = default)
    {
        var flag = createNew ? "-b " : string.Empty;
        var (code, stdout, stderr) = await RunGitAsync(workspaceRoot, $"checkout {flag}\"{branchName}\"", cancellationToken);
        return (code == 0, code == 0 ? stdout : stderr);
    }

    public async Task<string?> GetHeadFileContentAsync(string workspaceRoot, string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = relativePath.Replace('\\', '/');
        var (code, stdout, _) = await RunGitAsync(workspaceRoot, $"show \"HEAD:{normalized}\"", cancellationToken);
        return code == 0 ? stdout : null;
    }

    /// <summary>
    /// Вычисляет индикаторы изменений строк (Added / Modified / Deleted) для Gutter Margin редактора.
    /// </summary>
    public static Dictionary<int, EditorGutterDiffKind> ComputeGutterDiff(string? originalContent, string? currentContent)
    {
        var result = new Dictionary<int, EditorGutterDiffKind>();
        if (originalContent is null || currentContent is null || string.Equals(originalContent, currentContent, StringComparison.Ordinal))
        {
            return result;
        }

        var diffResult = LineDiffEngine.Compute(originalContent, currentContent);
        var pendingRemoved = false;

        foreach (var line in diffResult.Lines)
        {
            if (line.Kind == DiffLineKind.Removed)
            {
                pendingRemoved = true;
                continue;
            }

            if (line.Kind == DiffLineKind.Added && line.NewLineNumber.HasValue)
            {
                result[line.NewLineNumber.Value] = pendingRemoved
                    ? EditorGutterDiffKind.Modified
                    : EditorGutterDiffKind.Added;
                pendingRemoved = false;
            }
            else if (line.Kind == DiffLineKind.Unchanged)
            {
                if (pendingRemoved && line.NewLineNumber.HasValue)
                {
                    var markLine = Math.Max(1, line.NewLineNumber.Value - 1);
                    result.TryAdd(markLine, EditorGutterDiffKind.Deleted);
                    pendingRemoved = false;
                }
            }
        }

        return result;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string workingDir,
        string arguments,
        CancellationToken cancellationToken)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = arguments,
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        try
        {
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync(cancellationToken);
            return (proc.ExitCode, stdout.ToString().TrimEnd(), stderr.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return (1, string.Empty, ex.Message);
        }
    }
}

public static class ZoonGitExtensions
{
    public static IServiceCollection AddZoonGit(this IServiceCollection services)
    {
        services.AddSingleton<GitService>();
        return services;
    }
}

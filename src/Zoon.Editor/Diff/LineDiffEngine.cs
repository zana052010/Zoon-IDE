namespace Zoon.Editor.Diff;

public enum DiffLineKind
{
    Unchanged = 0,
    Added = 1,
    Removed = 2
}

public sealed record DiffLine(
    DiffLineKind Kind,
    int? OldLineNumber,
    int? NewLineNumber,
    string Text)
{
    public string Prefix => Kind switch
    {
        DiffLineKind.Added => "+",
        DiffLineKind.Removed => "-",
        _ => " "
    };

    public string OldLineText => OldLineNumber?.ToString() ?? string.Empty;
    public string NewLineText => NewLineNumber?.ToString() ?? string.Empty;
}

public sealed record DiffResult(
    IReadOnlyList<DiffLine> Lines,
    int AddedCount,
    int RemovedCount)
{
    public bool HasChanges => AddedCount > 0 || RemovedCount > 0;
}

/// <summary>
/// Построчный алгоритм сравнения версий (LCS Diff) для встроенного Diff Viewer.
/// </summary>
public static class LineDiffEngine
{
    public static DiffResult Compute(string? originalText, string? modifiedText)
    {
        var oldLines = SplitLines(originalText);
        var newLines = SplitLines(modifiedText);

        var m = oldLines.Length;
        var n = newLines.Length;

        // Trim common prefix and suffix for speed on large files
        var prefix = 0;
        while (prefix < m && prefix < n && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < (m - prefix) && suffix < (n - prefix) &&
               string.Equals(oldLines[m - 1 - suffix], newLines[n - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var result = new List<DiffLine>(Math.Max(m, n));
        var added = 0;
        var removed = 0;

        for (var i = 0; i < prefix; i++)
        {
            result.Add(new DiffLine(DiffLineKind.Unchanged, i + 1, i + 1, oldLines[i]));
        }

        var midOldLen = m - prefix - suffix;
        var midNewLen = n - prefix - suffix;

        if (midOldLen > 0 || midNewLen > 0)
        {
            var lcs = new int[midOldLen + 1, midNewLen + 1];
            for (var i = midOldLen - 1; i >= 0; i--)
            {
                for (var j = midNewLen - 1; j >= 0; j--)
                {
                    lcs[i, j] = string.Equals(oldLines[prefix + i], newLines[prefix + j], StringComparison.Ordinal)
                        ? lcs[i + 1, j + 1] + 1
                        : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
                }
            }

            var oi = 0;
            var ni = 0;
            while (oi < midOldLen && ni < midNewLen)
            {
                if (string.Equals(oldLines[prefix + oi], newLines[prefix + ni], StringComparison.Ordinal))
                {
                    result.Add(new DiffLine(DiffLineKind.Unchanged, prefix + oi + 1, prefix + ni + 1, oldLines[prefix + oi]));
                    oi++;
                    ni++;
                }
                else if (lcs[oi + 1, ni] >= lcs[oi, ni + 1])
                {
                    result.Add(new DiffLine(DiffLineKind.Removed, prefix + oi + 1, null, oldLines[prefix + oi]));
                    removed++;
                    oi++;
                }
                else
                {
                    result.Add(new DiffLine(DiffLineKind.Added, null, prefix + ni + 1, newLines[prefix + ni]));
                    added++;
                    ni++;
                }
            }

            while (oi < midOldLen)
            {
                result.Add(new DiffLine(DiffLineKind.Removed, prefix + oi + 1, null, oldLines[prefix + oi]));
                removed++;
                oi++;
            }

            while (ni < midNewLen)
            {
                result.Add(new DiffLine(DiffLineKind.Added, null, prefix + ni + 1, newLines[prefix + ni]));
                added++;
                ni++;
            }
        }

        for (var i = 0; i < suffix; i++)
        {
            var oldIdx = m - suffix + i;
            var newIdx = n - suffix + i;
            result.Add(new DiffLine(DiffLineKind.Unchanged, oldIdx + 1, newIdx + 1, oldLines[oldIdx]));
        }

        return new DiffResult(result, added, removed);
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }
}

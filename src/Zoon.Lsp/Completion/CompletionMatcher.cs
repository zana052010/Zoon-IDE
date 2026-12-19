using System.Collections.Concurrent;
using Zoon.Lsp.Protocol;

namespace Zoon.Lsp.Completion;

public sealed record ScoredCompletionItem(
    CompletionSuggestion Suggestion,
    int Score,
    IReadOnlyList<int> MatchedIndices);

/// <summary>
/// Движок ранжирования и фильтрации подсказок уровня Visual Studio IntelliSense:
/// - Точное префиксное совпадение, регистрозависимый бонус;
/// - Сопоставление по заглавным буквам CamelCase (например, "WL" или "wl" -> "WriteLine", "cwl" -> "Console.WriteLine");
/// - Сопоставление сегментов snake_case / kebab-case / :: ("uptr" -> "unique_ptr", "um" -> "unordered_map", "bf" -> "backdrop-filter");
/// - Кэш недавно выбранных элементов (MRU — Most Recently Used), как в Visual Studio;
/// - Возвращает точные индексы совпавших символов для подсветки жирным белым шрифтом в списке.
/// </summary>
public static class CompletionMatcher
{
    private static readonly ConcurrentDictionary<string, long> MruRanks = new(StringComparer.Ordinal);
    private static long _mruSequence;

    public static void RecordAccepted(string label)
    {
        if (!string.IsNullOrWhiteSpace(label))
        {
            MruRanks[label] = Interlocked.Increment(ref _mruSequence);
        }
    }

    public static void ClearMru()
    {
        MruRanks.Clear();
    }

    public static IReadOnlyList<ScoredCompletionItem> FilterAndRank(
        IEnumerable<CompletionSuggestion> candidates,
        string? query,
        CompletionKind? kindFilter = null,
        int maxItems = 120)
    {
        var needle = (query ?? string.Empty).Trim();
        var results = new List<ScoredCompletionItem>();

        foreach (var item in candidates)
        {
            if (kindFilter.HasValue && !MatchesKindCategory(item.Kind, kindFilter.Value))
            {
                continue;
            }

            if (string.IsNullOrEmpty(needle))
            {
                var emptyScore = 100 + item.BasePriority + GetMruBonus(item.Label, isEmptyQuery: true) + GetKindWeight(item.Kind);
                results.Add(new ScoredCompletionItem(item, emptyScore, []));
                continue;
            }

            if (TryScoreMatch(item.Label, needle, out var matchScore, out var indices))
            {
                var total = matchScore + item.BasePriority + GetMruBonus(item.Label, isEmptyQuery: false) + GetKindWeight(item.Kind);
                results.Add(new ScoredCompletionItem(item, total, indices));
            }
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Suggestion.Label.Length)
            .ThenBy(r => r.Suggestion.Label, StringComparer.OrdinalIgnoreCase)
            .Take(maxItems)
            .ToList();
    }

    public static bool MatchesKindCategory(CompletionKind itemKind, CompletionKind filter) => filter switch
    {
        CompletionKind.Method => itemKind == CompletionKind.Method,
        CompletionKind.Class => itemKind is CompletionKind.Class or CompletionKind.Enum or CompletionKind.Namespace or CompletionKind.Header,
        CompletionKind.Property => itemKind is CompletionKind.Property or CompletionKind.Field or CompletionKind.CssProperty,
        CompletionKind.Variable => itemKind == CompletionKind.Variable,
        CompletionKind.Snippet => itemKind is CompletionKind.Snippet or CompletionKind.Keyword or CompletionKind.Tag,
        _ => true
    };

    public static bool TryScoreMatch(string candidate, string query, out int score, out IReadOnlyList<int> matchedIndices)
    {
        score = 0;
        matchedIndices = [];

        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(query) || query.Length > candidate.Length)
        {
            return false;
        }

        // 1. Fast path: Exact match
        if (string.Equals(candidate, query, StringComparison.Ordinal))
        {
            score = 2000;
            matchedIndices = Enumerable.Range(0, query.Length).ToArray();
            return true;
        }

        if (string.Equals(candidate, query, StringComparison.OrdinalIgnoreCase))
        {
            score = 1850;
            matchedIndices = Enumerable.Range(0, query.Length).ToArray();
            return true;
        }

        // 2. Exact prefix match
        if (candidate.StartsWith(query, StringComparison.Ordinal))
        {
            score = 1500 - Math.Min(120, candidate.Length - query.Length);
            matchedIndices = Enumerable.Range(0, query.Length).ToArray();
            return true;
        }

        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            score = 1380 - Math.Min(120, candidate.Length - query.Length);
            matchedIndices = Enumerable.Range(0, query.Length).ToArray();
            return true;
        }

        // 3. Match right after scope qualifier (e.g. query "vec" matching "std::vector" or "log" matching "console.log")
        var sepIdx = Math.Max(candidate.LastIndexOf("::", StringComparison.Ordinal), candidate.LastIndexOf('.'));
        if (sepIdx >= 0)
        {
            var memberOffset = candidate[sepIdx] == ':' ? sepIdx + 2 : sepIdx + 1;
            if (memberOffset < candidate.Length)
            {
                var memberSpan = candidate.AsSpan(memberOffset);
                if (memberSpan.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                {
                    var exactCase = memberSpan.StartsWith(query, StringComparison.Ordinal);
                    score = (exactCase ? 1320 : 1240) - Math.Min(100, memberSpan.Length - query.Length);
                    matchedIndices = Enumerable.Range(memberOffset, query.Length).ToArray();
                    return true;
                }
            }
        }

        // 4. CamelCase / snake_case / word-boundary subsequence greedy + DP optimal boundary matching
        if (TryMatchBoundariesAndSubsequence(candidate, query, out var fuzzyScore, out var fuzzyIndices))
        {
            score = fuzzyScore;
            matchedIndices = fuzzyIndices;
            return true;
        }

        return false;
    }

    private static bool TryMatchBoundariesAndSubsequence(
        string candidate,
        string query,
        out int score,
        out IReadOnlyList<int> indices)
    {
        score = 0;
        indices = [];

        var n = candidate.Length;
        var m = query.Length;

        // Quick feasibility check
        var qiCheck = 0;
        for (var ci = 0; ci < n && qiCheck < m; ci++)
        {
            if (char.ToLowerInvariant(candidate[ci]) == char.ToLowerInvariant(query[qiCheck]))
            {
                qiCheck++;
            }
        }
        if (qiCheck < m)
        {
            return false;
        }

        // Dynamic programming to pick the highest-scoring Visual Studio boundary/CamelCase alignment
        const int negInf = -1_000_000;
        var dp = new int[m, n];
        var prev = new int[m, n];

        for (var i = 0; i < m; i++)
        {
            for (var j = 0; j < n; j++)
            {
                dp[i, j] = negInf;
                prev[i, j] = -1;
            }
        }

        for (var j = 0; j < n; j++)
        {
            if (char.ToLowerInvariant(candidate[j]) == char.ToLowerInvariant(query[0]))
            {
                var s = 400 + CharBoundaryBonus(candidate, j) + (candidate[j] == query[0] ? 35 : 0) - j * 6;
                dp[0, j] = s;
            }
        }

        for (var i = 1; i < m; i++)
        {
            var qLower = char.ToLowerInvariant(query[i]);
            var bestPrevVal = negInf;
            var bestPrevIdx = -1;

            for (var j = i; j < n; j++)
            {
                if (dp[i - 1, j - 1] > bestPrevVal)
                {
                    bestPrevVal = dp[i - 1, j - 1];
                    bestPrevIdx = j - 1;
                }

                if (bestPrevVal <= negInf / 2 || char.ToLowerInvariant(candidate[j]) != qLower)
                {
                    continue;
                }

                var exactCase = candidate[j] == query[i] ? 25 : 0;
                var boundary = CharBoundaryBonus(candidate, j);

                // Prefer contiguous match OR clean CamelCase/snake_case boundary jump
                var bestHere = negInf;
                var chosenPrev = -1;

                // Option A: contiguous from j - 1
                if (dp[i - 1, j - 1] > negInf / 2)
                {
                    var contiguousScore = dp[i - 1, j - 1] + 95 + exactCase + (boundary / 2);
                    bestHere = contiguousScore;
                    chosenPrev = j - 1;
                }

                // Option B: boundary jump from bestPrevIdx
                var gap = j - bestPrevIdx - 1;
                var jumpPenalty = boundary > 0 ? gap * 3 : gap * 18 + 45;
                var jumpScore = bestPrevVal + 40 + boundary + exactCase - jumpPenalty;
                if (jumpScore > bestHere)
                {
                    bestHere = jumpScore;
                    chosenPrev = bestPrevIdx;
                }

                dp[i, j] = bestHere;
                prev[i, j] = chosenPrev;
            }
        }

        var finalScore = negInf;
        var endCol = -1;
        for (var j = m - 1; j < n; j++)
        {
            var candidateFinal = dp[m - 1, j] - Math.Min(60, n - m);
            if (candidateFinal > finalScore)
            {
                finalScore = candidateFinal;
                endCol = j;
            }
        }

        // Reject noisy scattered matches where characters aren't contiguous or on word boundaries
        if (endCol < 0 || finalScore < 320)
        {
            return false;
        }

        var path = new int[m];
        var cur = endCol;
        for (var i = m - 1; i >= 0; i--)
        {
            path[i] = cur;
            cur = prev[i, cur];
        }

        score = finalScore;
        indices = path;
        return true;
    }

    private static int CharBoundaryBonus(string text, int index)
    {
        if (index == 0)
        {
            return 140;
        }

        var prev = text[index - 1];
        var cur = text[index];

        if (prev is '_' or '-' or ':' or '.' or '/' or '<' or '#')
        {
            return 130;
        }

        if (char.IsUpper(cur) && (char.IsLower(prev) || char.IsDigit(prev)))
        {
            return 125; // CamelCase hump!
        }

        return 0;
    }

    private static int GetMruBonus(string label, bool isEmptyQuery)
    {
        if (!MruRanks.TryGetValue(label, out var seq))
        {
            return 0;
        }

        var age = Math.Max(0, Interlocked.Read(ref _mruSequence) - seq);
        if (age > 40)
        {
            return 25;
        }

        var recency = (int)(180 - age * 4);
        return isEmptyQuery ? recency + 120 : recency;
    }

    private static int GetKindWeight(CompletionKind kind) => kind switch
    {
        CompletionKind.Variable => 26,
        CompletionKind.Property or CompletionKind.Field => 24,
        CompletionKind.Method => 22,
        CompletionKind.Class or CompletionKind.Enum => 18,
        CompletionKind.Header or CompletionKind.CssProperty or CompletionKind.Tag => 18,
        CompletionKind.Snippet => 14,
        CompletionKind.Namespace => 12,
        CompletionKind.Keyword => 10,
        _ => 0
    };
}

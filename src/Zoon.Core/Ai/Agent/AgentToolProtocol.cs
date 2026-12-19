using System.Text;
using System.Text.RegularExpressions;

namespace Zoon.Core.Ai.Agent;

/// <summary>
/// Протокол инструментов автономного AI-агента Zoon (совместимый по стилю с Cline / Roo Code):
/// XML-блоки инструментов работают со ВСЕМИ 28+ провайдерами API (OpenAI, Claude, Gemini, DeepSeek,
/// OpenRouter, Groq, Mistral, Qwen, YandexGPT, Ollama, LM Studio, vLLM и Custom).
/// </summary>
public static partial class AgentToolProtocol
{
    private static readonly (string Tag, AgentToolKind Kind)[] ToolTagMap =
    [
        ("list_files", AgentToolKind.ListFiles),
        ("read_file", AgentToolKind.ReadFile),
        ("search_files", AgentToolKind.SearchFiles),
        ("write_to_file", AgentToolKind.WriteToFile),
        ("replace_in_file", AgentToolKind.ReplaceInFile),
        ("delete_file", AgentToolKind.DeleteFile),
        ("rename_file", AgentToolKind.RenameFile),
        ("execute_command", AgentToolKind.ExecuteCommand),
        ("attempt_completion", AgentToolKind.AttemptCompletion)
    ];

    [GeneratedRegex(@"<<<<<<<\s*SEARCH\r?\n([\s\S]*?)\r?\n=======\r?\n([\s\S]*?)\r?\n>>>>>>>\s*REPLACE", RegexOptions.Compiled)]
    private static partial Regex SearchReplaceBlockRegex();

    public static string BuildSystemPrompt(
        AgentMode mode,
        string workspaceSummary,
        string? activeFilePath,
        string? activeFileContent,
        string? customInstructions = null)
    {
        var sb = new StringBuilder(3000);
        sb.AppendLine("You are Zoon AI Agent, an autonomous software engineering agent embedded inside Zoon IDE (C#, C++, C, Full Web).");
        sb.AppendLine("Answer in the user's language (Russian if the user writes in Russian).");
        sb.AppendLine();

        if (mode == AgentMode.Plan)
        {
            sb.AppendLine("MODE: PLAN (READ-ONLY).");
            sb.AppendLine("You may ONLY use read-only inspection tools (`list_files`, `read_file`, `search_files`) and `attempt_completion`.");
            sb.AppendLine("Do NOT modify, create, delete files, or run mutating commands in Plan mode. Inspect the codebase and present a clear step-by-step plan.");
        }
        else
        {
            sb.AppendLine("MODE: ACT (FULL AUTONOMOUS EXECUTION).");
            sb.AppendLine("Complete the user's task end-to-end without asking for permission between steps.");
            sb.AppendLine("Inspect existing files first when needed, create/edit/delete files directly using XML tools, run build/test commands if useful, and finish with `<attempt_completion>`.");
        }

        sb.AppendLine();
        sb.AppendLine("TOOL USE PROTOCOL (emit ONE tool XML block per turn; wait for <tool_result> before the next step):");
        sb.AppendLine();
        sb.AppendLine("1. List files in directory:");
        sb.AppendLine("<list_files><path>.</path><recursive>true</recursive></list_files>");
        sb.AppendLine();
        sb.AppendLine("2. Read a file:");
        sb.AppendLine("<read_file><path>src/Program.cs</path></read_file>");
        sb.AppendLine();
        sb.AppendLine("3. Search text/regex across workspace:");
        sb.AppendLine("<search_files><path>.</path><regex>MyClass</regex></search_files>");

        if (mode == AgentMode.Act)
        {
            sb.AppendLine();
            sb.AppendLine("4. Create a new file or overwrite an entire file (parent directories are created automatically):");
            sb.AppendLine("<write_to_file>");
            sb.AppendLine("<path>src/Helper.cs</path>");
            sb.AppendLine("<content>");
            sb.AppendLine("// full file content here");
            sb.AppendLine("</content>");
            sb.AppendLine("</write_to_file>");
            sb.AppendLine();
            sb.AppendLine("5. Edit specific parts of an existing file (preferred for modifying existing files):");
            sb.AppendLine("<replace_in_file>");
            sb.AppendLine("<path>src/Program.cs</path>");
            sb.AppendLine("<diff>");
            sb.AppendLine("<<<<<<< SEARCH");
            sb.AppendLine("exact existing lines");
            sb.AppendLine("=======");
            sb.AppendLine("new replacement lines");
            sb.AppendLine(">>>>>>> REPLACE");
            sb.AppendLine("</diff>");
            sb.AppendLine("</replace_in_file>");
            sb.AppendLine();
            sb.AppendLine("6. Delete a file:");
            sb.AppendLine("<delete_file><path>src/Obsolete.cs</path></delete_file>");
            sb.AppendLine();
            sb.AppendLine("7. Rename or move a file:");
            sb.AppendLine("<rename_file><old_path>src/Old.cs</old_path><new_path>src/New.cs</new_path></rename_file>");
            sb.AppendLine();
            sb.AppendLine("8. Execute a terminal command (build, test, git, npm, cmake, etc.):");
            sb.AppendLine("<execute_command><command>dotnet build</command></execute_command>");
        }

        sb.AppendLine();
        sb.AppendLine("9. Finish the task and report the final result:");
        sb.AppendLine("<attempt_completion><result>Concise summary of everything done.</result></attempt_completion>");
        sb.AppendLine();
        sb.AppendLine("RULES:");
        sb.AppendLine("- Always use relative workspace paths (e.g. `src/App.tsx`, never absolute paths outside workspace).");
        sb.AppendLine("- Do NOT wrap tool XML tags inside markdown ``` fences.");
        sb.AppendLine("- Write 1–2 short sentences explaining your intent, followed by the XML tool tag.");
        sb.AppendLine("- If the user only asks a pure question (no file changes needed), answer directly or use `<attempt_completion>`.");

        if (!string.IsNullOrWhiteSpace(customInstructions))
        {
            sb.AppendLine();
            sb.AppendLine("USER CUSTOM INSTRUCTIONS:");
            sb.AppendLine(customInstructions.Trim());
        }

        sb.AppendLine();
        sb.AppendLine("WORKSPACE CONTEXT:");
        sb.AppendLine(workspaceSummary);

        if (!string.IsNullOrWhiteSpace(activeFilePath))
        {
            sb.AppendLine($"Active open file: {activeFilePath}");
            if (!string.IsNullOrWhiteSpace(activeFileContent))
            {
                var snippet = activeFileContent.Length > 3000 ? activeFileContent[..3000] + "\n... [truncated]" : activeFileContent;
                sb.AppendLine("Active file content:");
                sb.AppendLine("```");
                sb.AppendLine(snippet);
                sb.AppendLine("```");
            }
        }

        return sb.ToString();
    }

    public static ParsedAgentResponse ParseResponse(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new ParsedAgentResponse(string.Empty, [], string.Empty);
        }

        var toolCalls = new List<AgentToolCall>();
        var proseBuilder = new StringBuilder();
        var cursor = 0;

        while (cursor < rawText.Length)
        {
            var nextStart = -1;
            string? matchedTag = null;
            AgentToolKind matchedKind = default;

            foreach (var (tag, kind) in ToolTagMap)
            {
                var openToken = $"<{tag}>";
                var idx = rawText.IndexOf(openToken, cursor, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && (nextStart < 0 || idx < nextStart))
                {
                    nextStart = idx;
                    matchedTag = tag;
                    matchedKind = kind;
                }
            }

            if (nextStart < 0 || matchedTag is null)
            {
                proseBuilder.Append(rawText[cursor..]);
                break;
            }

            if (nextStart > cursor)
            {
                proseBuilder.Append(rawText[cursor..nextStart]);
            }

            var openTagLen = matchedTag.Length + 2;
            var bodyStart = nextStart + openTagLen;
            var closeToken = $"</{matchedTag}>";
            var closeIdx = FindMatchingOuterCloseTag(rawText, bodyStart, closeToken);

            if (closeIdx < 0)
            {
                // Unclosed tool tag (e.g. truncated by max_tokens) — still try to parse inner fields cleanly
                var partialBody = rawText[bodyStart..];
                var parsedPartial = ParseSingleToolBody(matchedKind, partialBody);
                if (parsedPartial is not null)
                {
                    toolCalls.Add(parsedPartial);
                }
                else
                {
                    proseBuilder.Append(rawText[nextStart..]);
                }
                break;
            }

            var body = rawText[bodyStart..closeIdx];
            var parsed = ParseSingleToolBody(matchedKind, body);
            if (parsed is not null)
            {
                toolCalls.Add(parsed);
            }

            cursor = closeIdx + closeToken.Length;
        }

        // Clean stray markdown fence wrappers if a model wrapped an XML tool block inside ```xml ... ```
        var cleanProse = CleanProseAfterToolExtraction(proseBuilder.ToString());
        return new ParsedAgentResponse(cleanProse, toolCalls, rawText);
    }

    private static int FindMatchingOuterCloseTag(string text, int searchFrom, string closeToken)
    {
        // For write_to_file / replace_in_file, prefer the close tag that appears AFTER </content> or </diff> if present
        var contentClose = text.IndexOf("</content>", searchFrom, StringComparison.OrdinalIgnoreCase);
        var diffClose = text.IndexOf("</diff>", searchFrom, StringComparison.OrdinalIgnoreCase);
        var effectiveStart = searchFrom;

        if (closeToken.Equals("</write_to_file>", StringComparison.OrdinalIgnoreCase) && contentClose >= 0)
        {
            effectiveStart = contentClose + "</content>".Length;
        }
        else if (closeToken.Equals("</replace_in_file>", StringComparison.OrdinalIgnoreCase) && diffClose >= 0)
        {
            effectiveStart = diffClose + "</diff>".Length;
        }

        return text.IndexOf(closeToken, effectiveStart, StringComparison.OrdinalIgnoreCase);
    }

    private static AgentToolCall? ParseSingleToolBody(AgentToolKind kind, string body)
    {
        return kind switch
        {
            AgentToolKind.ListFiles => new AgentToolCall(
                kind,
                Path: ExtractInnerTag(body, "path")?.Trim() ?? ".",
                Recursive: !string.Equals(ExtractInnerTag(body, "recursive")?.Trim(), "false", StringComparison.OrdinalIgnoreCase)),

            AgentToolKind.ReadFile => CreateIfNonEmpty(
                ExtractInnerTag(body, "path")?.Trim(),
                p => new AgentToolCall(kind, Path: p)),

            AgentToolKind.SearchFiles => CreateIfNonEmpty(
                ExtractInnerTag(body, "regex")?.Trim() ?? ExtractInnerTag(body, "query")?.Trim(),
                q => new AgentToolCall(kind, Path: ExtractInnerTag(body, "path")?.Trim() ?? ".", Pattern: q)),

            AgentToolKind.WriteToFile => CreateIfNonEmpty(
                ExtractInnerTag(body, "path")?.Trim(),
                p => new AgentToolCall(kind, Path: p, Content: NormalizeCodeContent(ExtractOuterInnerTag(body, "content") ?? string.Empty))),

            AgentToolKind.ReplaceInFile => CreateIfNonEmpty(
                ExtractInnerTag(body, "path")?.Trim(),
                p => new AgentToolCall(kind, Path: p, Diff: ExtractOuterInnerTag(body, "diff") ?? string.Empty)),

            AgentToolKind.DeleteFile => CreateIfNonEmpty(
                ExtractInnerTag(body, "path")?.Trim(),
                p => new AgentToolCall(kind, Path: p)),

            AgentToolKind.RenameFile => CreateIfBothNonEmpty(
                ExtractInnerTag(body, "old_path")?.Trim() ?? ExtractInnerTag(body, "path")?.Trim(),
                ExtractInnerTag(body, "new_path")?.Trim(),
                (oldP, newP) => new AgentToolCall(kind, Path: oldP, NewPath: newP)),

            AgentToolKind.ExecuteCommand => CreateIfNonEmpty(
                ExtractInnerTag(body, "command")?.Trim(),
                cmd => new AgentToolCall(kind, Command: cmd)),

            AgentToolKind.AttemptCompletion => new AgentToolCall(
                kind,
                ResultText: (ExtractOuterInnerTag(body, "result") ?? body).Trim()),

            _ => null
        };
    }

    private static AgentToolCall? CreateIfNonEmpty(string? value, Func<string, AgentToolCall> factory) =>
        string.IsNullOrWhiteSpace(value) ? null : factory(value);

    private static AgentToolCall? CreateIfBothNonEmpty(string? a, string? b, Func<string, string, AgentToolCall> factory) =>
        string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) ? null : factory(a, b);

    private static string? ExtractInnerTag(string body, string tagName)
    {
        var open = $"<{tagName}>";
        var close = $"</{tagName}>";
        var start = body.IndexOf(open, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += open.Length;
        var end = body.IndexOf(close, start, StringComparison.OrdinalIgnoreCase);
        return end < 0 ? body[start..] : body[start..end];
    }

    private static string? ExtractOuterInnerTag(string body, string tagName)
    {
        var open = $"<{tagName}>";
        var close = $"</{tagName}>";
        var start = body.IndexOf(open, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += open.Length;
        // Use LastIndexOf so HTML/JSX/XML inside <content>...</content> never terminates early
        var end = body.LastIndexOf(close, StringComparison.OrdinalIgnoreCase);
        return end < start ? body[start..] : body[start..end];
    }

    private static string NormalizeCodeContent(string raw)
    {
        if (raw.StartsWith("\r\n", StringComparison.Ordinal)) raw = raw[2..];
        else if (raw.StartsWith('\n')) raw = raw[1..];

        if (raw.EndsWith("\r\n", StringComparison.Ordinal)) raw = raw[..^2];
        else if (raw.EndsWith('\n')) raw = raw[..^1];

        return raw;
    }

    private static string CleanProseAfterToolExtraction(string prose)
    {
        var cleaned = Regex.Replace(prose, @"```(?:xml)?\s*```", string.Empty, RegexOptions.IgnoreCase);
        return cleaned.Trim();
    }

    /// <summary>
    /// Применяет один или несколько Cline SEARCH/REPLACE блоков к тексту файла
    /// (с точным совпадением и устойчивым построчным fallback при незначительном расхождении отступов).
    /// </summary>
    public static (bool Success, string UpdatedContent, int AppliedBlocks, string? Error) ApplySearchReplaceDiff(
        string originalContent,
        string diffText)
    {
        if (string.IsNullOrWhiteSpace(diffText))
        {
            return (false, originalContent, 0, "Пустой блок <diff>.");
        }

        var normalizedOriginal = originalContent.Replace("\r\n", "\n", StringComparison.Ordinal);
        var usesCrLf = originalContent.Contains("\r\n", StringComparison.Ordinal);
        var matches = SearchReplaceBlockRegex().Matches(diffText);

        if (matches.Count == 0)
        {
            return (false, originalContent, 0, "В <diff> не найдено ни одного блока <<<<<<< SEARCH ... ======= ... >>>>>>> REPLACE.");
        }

        var current = normalizedOriginal;
        var applied = 0;

        foreach (Match m in matches)
        {
            var searchBlock = m.Groups[1].Value.Replace("\r\n", "\n", StringComparison.Ordinal);
            var replaceBlock = m.Groups[2].Value.Replace("\r\n", "\n", StringComparison.Ordinal);

            // 1. Exact substring match
            var exactIdx = current.IndexOf(searchBlock, StringComparison.Ordinal);
            if (exactIdx >= 0)
            {
                current = current[..exactIdx] + replaceBlock + current[(exactIdx + searchBlock.Length)..];
                applied++;
                continue;
            }

            // 2. Line-trimmed resilient fallback (tolerates minor trailing/leading whitespace differences)
            if (TryReplaceLineTrimmed(current, searchBlock, replaceBlock, out var linePatched))
            {
                current = linePatched;
                applied++;
                continue;
            }

            return (false, originalContent, applied, $"Блок SEARCH #{applied + 1} не найден в файле. Прочитайте файл через <read_file> и повторите правку.");
        }

        if (usesCrLf)
        {
            current = current.Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        return (true, current, applied, null);
    }

    private static bool TryReplaceLineTrimmed(string source, string search, string replace, out string result)
    {
        result = source;
        var srcLines = source.Split('\n');
        var searchLines = search.Split('\n');
        if (searchLines.Length == 0 || searchLines.Length > srcLines.Length)
        {
            return false;
        }

        for (var i = 0; i <= srcLines.Length - searchLines.Length; i++)
        {
            var allMatch = true;
            for (var j = 0; j < searchLines.Length; j++)
            {
                if (!string.Equals(srcLines[i + j].Trim(), searchLines[j].Trim(), StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                var before = srcLines.Take(i);
                var after = srcLines.Skip(i + searchLines.Length);
                var replacementLines = replace.Split('\n');
                result = string.Join('\n', before.Concat(replacementLines).Concat(after));
                return true;
            }
        }

        return false;
    }

    public static (int Added, int Removed) CountSimpleLineDiff(string? oldText, string? newText)
    {
        var oldLines = string.IsNullOrEmpty(oldText)
            ? []
            : oldText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var newLines = string.IsNullOrEmpty(newText)
            ? []
            : newText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        var oldBag = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var l in oldLines) oldBag[l] = oldBag.TryGetValue(l, out var c) ? c + 1 : 1;

        var added = 0;
        foreach (var l in newLines)
        {
            if (oldBag.TryGetValue(l, out var c) && c > 0)
            {
                oldBag[l] = c - 1;
            }
            else
            {
                added++;
            }
        }

        var removed = oldBag.Values.Sum();
        return (added, removed);
    }
}

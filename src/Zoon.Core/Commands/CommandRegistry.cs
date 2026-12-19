using Zoon.Sdk.Models;

namespace Zoon.Core.Commands;

public sealed class CommandRegistry
{
    private readonly Dictionary<string, ZoonCommand> _commands = new(StringComparer.OrdinalIgnoreCase);

    public void Register(ZoonCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _commands[command.Id] = command;
    }

    public IReadOnlyList<ZoonCommand> Search(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return _commands.Values
                .OrderBy(c => c.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var trimmed = query.Trim();
        return _commands.Values
            .Select(cmd => (Command: cmd, Score: ScoreFuzzy($"{cmd.Category}: {cmd.Title}", trimmed)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Command.Title, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Command)
            .ToList();
    }

    public static int ScoreFuzzy(string candidate, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return 1;
        }

        var exactIdx = candidate.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (exactIdx >= 0)
        {
            return 200 - exactIdx;
        }

        var score = 0;
        var qIdx = 0;
        var consecutive = 0;

        for (var i = 0; i < candidate.Length && qIdx < query.Length; i++)
        {
            if (char.ToLowerInvariant(candidate[i]) == char.ToLowerInvariant(query[qIdx]))
            {
                consecutive++;
                score += 10 + consecutive * 4;
                if (i == 0 || candidate[i - 1] is ' ' or ':' or '/' or '.')
                {
                    score += 8;
                }
                qIdx++;
            }
            else
            {
                consecutive = 0;
            }
        }

        return qIdx == query.Length ? score : 0;
    }
}

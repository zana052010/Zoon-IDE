using System.Text;

namespace Zoon.Terminal.Ansi;

public enum AnsiTone
{
    Normal = 0,
    Bright = 1,
    Dim = 2,
    Accent = 3,
    Error = 4
}

public sealed record ParsedTerminalLine(string Text, AnsiTone Tone);

/// <summary>
/// Потоковый парсер VT100/ANSI escape-последовательностей (CSI SGR, OSC заголовки, \r, \b, очистка экрана).
/// Переводит ANSI-атрибуты в строгие монохромные градации яркости (Dark Monochrome Liquid Glass).
/// </summary>
public sealed class AnsiTextParser
{
    private readonly StringBuilder _currentLine = new();
    private AnsiTone _currentTone = AnsiTone.Normal;

    public event Action<ParsedTerminalLine>? LineCompleted;
    public event Action<string>? TitleChanged;
    public event Action? ScreenCleared;

    public string CurrentPartialLine => _currentLine.ToString();

    public void Feed(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return;
        }

        var i = 0;
        var len = chunk.Length;

        while (i < len)
        {
            var c = chunk[i];

            // ESC sequence
            if (c == '\x1b')
            {
                if (i + 1 >= len)
                {
                    break;
                }

                var next = chunk[i + 1];
                if (next == '[')
                {
                    // CSI sequence: ESC [ params finalByte (0x40..0x7E)
                    i += 2;
                    var paramStart = i;
                    while (i < len && (chunk[i] < 0x40 || chunk[i] > 0x7E))
                    {
                        i++;
                    }

                    if (i < len)
                    {
                        var paramsStr = chunk[paramStart..i];
                        var finalByte = chunk[i];
                        HandleCsi(paramsStr, finalByte);
                        i++;
                    }
                    continue;
                }

                if (next == ']')
                {
                    // OSC sequence: ESC ] ... (BEL or ESC \)
                    i += 2;
                    var oscStart = i;
                    while (i < len && chunk[i] != '\x07')
                    {
                        if (chunk[i] == '\x1b' && i + 1 < len && chunk[i + 1] == '\\')
                        {
                            break;
                        }
                        i++;
                    }

                    var oscContent = chunk[oscStart..Math.Min(i, len)];
                    HandleOsc(oscContent);

                    if (i < len && chunk[i] == '\x07') i++;
                    else if (i + 1 < len && chunk[i] == '\x1b' && chunk[i + 1] == '\\') i += 2;
                    continue;
                }

                // Other 2-char ESC sequences (e.g. ESC ( B)
                i += 2;
                if (next is '(' or ')' && i < len) i++;
                continue;
            }

            if (c == '\r')
            {
                if (i + 1 < len && chunk[i + 1] == '\n')
                {
                    FlushCurrentLine();
                    i += 2;
                }
                else
                {
                    // Standalone CR rewinds current line (progress bars / prompt redraw)
                    _currentLine.Clear();
                    i++;
                }
                continue;
            }

            if (c == '\n')
            {
                FlushCurrentLine();
                i++;
                continue;
            }

            if (c == '\b')
            {
                if (_currentLine.Length > 0)
                {
                    _currentLine.Length--;
                }
                i++;
                continue;
            }

            if (c == '\t')
            {
                _currentLine.Append("    ");
                i++;
                continue;
            }

            if (c >= 0x20)
            {
                _currentLine.Append(c);
            }

            i++;
        }
    }

    public void FlushPartial()
    {
        if (_currentLine.Length > 0)
        {
            FlushCurrentLine();
        }
    }

    public static string StripAnsi(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var parser = new AnsiTextParser();
        var sb = new StringBuilder();
        parser.LineCompleted += line => sb.AppendLine(line.Text);
        parser.Feed(input);
        if (parser.CurrentPartialLine.Length > 0)
        {
            sb.Append(parser.CurrentPartialLine);
        }
        return sb.ToString().TrimEnd('\r', '\n');
    }

    private void FlushCurrentLine()
    {
        var text = _currentLine.ToString();
        _currentLine.Clear();
        LineCompleted?.Invoke(new ParsedTerminalLine(text, _currentTone));
    }

    private void HandleCsi(string parameters, char finalByte)
    {
        if (finalByte == 'J' && (parameters == "2" || parameters == "3"))
        {
            _currentLine.Clear();
            ScreenCleared?.Invoke();
            return;
        }

        if (finalByte != 'm')
        {
            return;
        }

        if (string.IsNullOrEmpty(parameters) || parameters == "0")
        {
            _currentTone = AnsiTone.Normal;
            return;
        }

        var parts = parameters.Split(';');
        for (var idx = 0; idx < parts.Length; idx++)
        {
            if (!int.TryParse(parts[idx], out var code))
            {
                continue;
            }

            switch (code)
            {
                case 0:
                    _currentTone = AnsiTone.Normal;
                    break;
                case 1:
                    _currentTone = AnsiTone.Bright;
                    break;
                case 2 or 90:
                    _currentTone = AnsiTone.Dim;
                    break;
                case 31 or 91:
                    _currentTone = AnsiTone.Error;
                    break;
                case 32 or 36 or 92 or 96 or 34 or 94 or 33 or 93:
                    _currentTone = AnsiTone.Accent;
                    break;
                case 37 or 97:
                    _currentTone = AnsiTone.Bright;
                    break;
                case 38 or 48:
                    // Skip extended 256/TrueColor sub-parameters (38;5;n or 38;2;r;g;b)
                    if (idx + 1 < parts.Length && parts[idx + 1] == "5") idx += 2;
                    else if (idx + 1 < parts.Length && parts[idx + 1] == "2") idx += 4;
                    _currentTone = AnsiTone.Accent;
                    break;
            }
        }
    }

    private void HandleOsc(string content)
    {
        // Format: "0;window title" or "2;window title"
        var sep = content.IndexOf(';');
        if (sep > 0 && (content[..sep] is "0" or "2"))
        {
            var title = content[(sep + 1)..].Trim();
            if (!string.IsNullOrEmpty(title))
            {
                TitleChanged?.Invoke(title);
            }
        }
    }
}

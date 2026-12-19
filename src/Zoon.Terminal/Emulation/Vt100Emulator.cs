using System.Text;

namespace Zoon.Terminal.Emulation;

/// <summary>
/// Полноценный потоковый эмулятор VT100 / xterm-256color, разбирающий байтовый поток PTY
/// с поддержкой частичных escape-последовательностей на границах чанков, SGR 16/256/24-bit,
/// OSC-заголовков, альтернативного буфера (?1049h/l) и DEC-режимов.
/// </summary>
public sealed class Vt100Emulator
{
    private enum ParseState
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiParams,
        OscString,
        OscEscape
    }

    private ParseState _state = ParseState.Ground;
    private readonly StringBuilder _paramBuf = new(64);
    private readonly StringBuilder _oscBuf = new(128);

    public TerminalBuffer Buffer { get; }
    public event Action<string>? TitleChanged;
    public event Action? BellRang;

    public Vt100Emulator(TerminalBuffer? buffer = null)
    {
        Buffer = buffer ?? new TerminalBuffer();
    }

    public void Feed(string data)
    {
        if (string.IsNullOrEmpty(data))
        {
            return;
        }

        string? pendingTitle = null;
        var rangBell = false;

        lock (Buffer.SyncRoot)
        {
            for (var i = 0; i < data.Length; i++)
            {
                var c = data[i];
                switch (_state)
                {
                    case ParseState.Ground:
                        HandleGroundLocked(c, ref rangBell);
                        break;

                    case ParseState.Escape:
                        HandleEscapeLocked(c);
                        break;

                    case ParseState.EscapeIntermediate:
                        // Charset designation ESC ( B etc. consumes 1 final byte
                        if (c >= 0x30 && c <= 0x7E)
                        {
                            _state = ParseState.Ground;
                        }
                        break;

                    case ParseState.CsiParams:
                        if (c >= 0x40 && c <= 0x7E)
                        {
                            DispatchCsiLocked(_paramBuf.ToString(), c);
                            _paramBuf.Clear();
                            _state = ParseState.Ground;
                        }
                        else if (c == '\x1b')
                        {
                            _paramBuf.Clear();
                            _state = ParseState.Escape;
                        }
                        else if (c >= 0x20)
                        {
                            if (_paramBuf.Length < 128)
                            {
                                _paramBuf.Append(c);
                            }
                        }
                        break;

                    case ParseState.OscString:
                        if (c == '\x07')
                        {
                            pendingTitle = HandleOsc(_oscBuf.ToString()) ?? pendingTitle;
                            _oscBuf.Clear();
                            _state = ParseState.Ground;
                        }
                        else if (c == '\x1b')
                        {
                            _state = ParseState.OscEscape;
                        }
                        else if (_oscBuf.Length < 512)
                        {
                            _oscBuf.Append(c);
                        }
                        break;

                    case ParseState.OscEscape:
                        if (c == '\\')
                        {
                            pendingTitle = HandleOsc(_oscBuf.ToString()) ?? pendingTitle;
                        }
                        _oscBuf.Clear();
                        _state = ParseState.Ground;
                        break;
                }
            }
        }

        Buffer.NotifyChanged();

        if (!string.IsNullOrEmpty(pendingTitle))
        {
            TitleChanged?.Invoke(pendingTitle);
        }

        if (rangBell)
        {
            BellRang?.Invoke();
        }
    }

    private void HandleGroundLocked(char c, ref bool rangBell)
    {
        switch (c)
        {
            case '\x1b':
                _state = ParseState.Escape;
                break;
            case '\r':
                Buffer.CarriageReturnLocked();
                break;
            case '\n':
            case '\v':
            case '\f':
                Buffer.LineFeedLocked();
                break;
            case '\b':
                Buffer.BackspaceLocked();
                break;
            case '\t':
                Buffer.TabLocked();
                break;
            case '\x07':
                rangBell = true;
                break;
            default:
                if (c >= 0x20 && c != 0x7F)
                {
                    Buffer.WriteCharLocked(c);
                }
                break;
        }
    }

    private void HandleEscapeLocked(char c)
    {
        switch (c)
        {
            case '[':
                _paramBuf.Clear();
                _state = ParseState.CsiParams;
                break;
            case ']':
                _oscBuf.Clear();
                _state = ParseState.OscString;
                break;
            case '(' or ')' or '*' or '+':
                _state = ParseState.EscapeIntermediate;
                break;
            case '7':
                Buffer.SaveCursorLocked();
                _state = ParseState.Ground;
                break;
            case '8':
                Buffer.RestoreCursorLocked();
                _state = ParseState.Ground;
                break;
            case 'D': // IND
                Buffer.LineFeedLocked();
                _state = ParseState.Ground;
                break;
            case 'E': // NEL
                Buffer.CarriageReturnLocked();
                Buffer.LineFeedLocked();
                _state = ParseState.Ground;
                break;
            case 'M': // RI (Reverse Index)
                Buffer.ReverseIndexLocked();
                _state = ParseState.Ground;
                break;
            case 'c': // RIS (Full Reset)
                Buffer.ResetAttributesLocked();
                Buffer.ExitAlternateScreenLocked();
                Buffer.EraseInDisplayLocked(2);
                Buffer.SetCursorPositionLocked(1, 1);
                _state = ParseState.Ground;
                break;
            default:
                _state = ParseState.Ground;
                break;
        }
    }

    private void DispatchCsiLocked(string rawParams, char finalByte)
    {
        var isPrivate = rawParams.StartsWith('?');
        var paramText = isPrivate ? rawParams[1..] : rawParams;

        // Ignore secondary '>' / '!' prefixes cleanly
        if (paramText.Length > 0 && (paramText[0] is '>' or '!' or '='))
        {
            return;
        }

        if (isPrivate)
        {
            HandleDecPrivateModeLocked(paramText, finalByte);
            return;
        }

        var parts = string.IsNullOrEmpty(paramText) ? [] : paramText.Split(';');
        int Param(int idx, int defVal) =>
            idx < parts.Length && int.TryParse(parts[idx], out var v) && v > 0 ? v : defVal;
        int ParamAllowZero(int idx, int defVal) =>
            idx < parts.Length && int.TryParse(parts[idx], out var v) ? v : defVal;

        switch (finalByte)
        {
            case 'A': // CUU
                Buffer.MoveCursorLocked(-Param(0, 1), 0);
                break;
            case 'B': // CUD
                Buffer.MoveCursorLocked(Param(0, 1), 0);
                break;
            case 'C': // CUF
                Buffer.MoveCursorLocked(0, Param(0, 1));
                break;
            case 'D': // CUB
                Buffer.MoveCursorLocked(0, -Param(0, 1));
                break;
            case 'E': // CNL
                Buffer.CarriageReturnLocked();
                Buffer.MoveCursorLocked(Param(0, 1), 0);
                break;
            case 'F': // CPL
                Buffer.CarriageReturnLocked();
                Buffer.MoveCursorLocked(-Param(0, 1), 0);
                break;
            case 'G': // CHA
                Buffer.SetCursorPositionLocked(Buffer.CursorRow + 1, Param(0, 1));
                break;
            case 'd': // VPA
                Buffer.SetCursorPositionLocked(Param(0, 1), Buffer.CursorCol + 1);
                break;
            case 'H':
            case 'f': // CUP
                Buffer.SetCursorPositionLocked(Param(0, 1), Param(1, 1));
                break;
            case 'J': // ED
                Buffer.EraseInDisplayLocked(ParamAllowZero(0, 0));
                break;
            case 'K': // EL
                Buffer.EraseInLineLocked(ParamAllowZero(0, 0));
                break;
            case 'X': // ECH
                Buffer.EraseCharsLocked(Param(0, 1));
                break;
            case '@': // ICH
                Buffer.InsertCharsLocked(Param(0, 1));
                break;
            case 'P': // DCH
                Buffer.DeleteCharsLocked(Param(0, 1));
                break;
            case 'L': // IL
                Buffer.InsertLinesLocked(Param(0, 1));
                break;
            case 'M': // DL
                Buffer.DeleteLinesLocked(Param(0, 1));
                break;
            case 'S': // SU
                Buffer.ScrollUpLocked(Param(0, 1));
                break;
            case 'T': // SD
                Buffer.ScrollDownLocked(Param(0, 1));
                break;
            case 'r': // DECSTBM
                Buffer.SetScrollRegionLocked(Param(0, 1), Param(1, Buffer.Rows));
                break;
            case 's': // SCOSC
                Buffer.SaveCursorLocked();
                break;
            case 'u': // SCORC
                Buffer.RestoreCursorLocked();
                break;
            case 'm': // SGR
                ApplySgrLocked(parts);
                break;
        }
    }

    private void HandleDecPrivateModeLocked(string paramText, char finalByte)
    {
        if (finalByte is not ('h' or 'l'))
        {
            return;
        }

        var enable = finalByte == 'h';
        foreach (var token in paramText.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(token, out var mode)) continue;
            switch (mode)
            {
                case 1: // DECCKM — Application Cursor Keys
                    Buffer.ApplicationCursorKeys = enable;
                    break;
                case 25: // DECTCEM — Cursor visibility
                    Buffer.CursorVisible = enable;
                    break;
                case 47:
                case 1047:
                case 1049: // Alternate Screen Buffer
                    if (enable) Buffer.EnterAlternateScreenLocked();
                    else Buffer.ExitAlternateScreenLocked();
                    break;
                case 2004: // Bracketed Paste Mode
                    Buffer.BracketedPasteMode = enable;
                    break;
            }
        }
    }

    private void ApplySgrLocked(string[] parts)
    {
        if (parts.Length == 0)
        {
            Buffer.ResetAttributesLocked();
            return;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            var code = int.TryParse(parts[i], out var parsed) ? parsed : 0;
            switch (code)
            {
                case 0:
                    Buffer.ResetAttributesLocked();
                    break;
                case 1:
                    Buffer.CurrentFlags |= TerminalCellFlags.Bold;
                    break;
                case 2:
                    Buffer.CurrentFlags |= TerminalCellFlags.Dim;
                    break;
                case 3:
                    Buffer.CurrentFlags |= TerminalCellFlags.Italic;
                    break;
                case 4:
                    Buffer.CurrentFlags |= TerminalCellFlags.Underline;
                    break;
                case 7:
                    Buffer.CurrentFlags |= TerminalCellFlags.Inverse;
                    break;
                case 22:
                    Buffer.CurrentFlags &= ~(TerminalCellFlags.Bold | TerminalCellFlags.Dim);
                    break;
                case 23:
                    Buffer.CurrentFlags &= ~TerminalCellFlags.Italic;
                    break;
                case 24:
                    Buffer.CurrentFlags &= ~TerminalCellFlags.Underline;
                    break;
                case 27:
                    Buffer.CurrentFlags &= ~TerminalCellFlags.Inverse;
                    break;
                case >= 30 and <= 37:
                    Buffer.CurrentForeground = TerminalColor.FromAnsi16((byte)(code - 30));
                    break;
                case 39:
                    Buffer.CurrentForeground = TerminalColor.Default;
                    break;
                case >= 40 and <= 47:
                    Buffer.CurrentBackground = TerminalColor.FromAnsi16((byte)(code - 40));
                    break;
                case 49:
                    Buffer.CurrentBackground = TerminalColor.Default;
                    break;
                case >= 90 and <= 97:
                    Buffer.CurrentForeground = TerminalColor.FromAnsi16((byte)(code - 90 + 8));
                    break;
                case >= 100 and <= 107:
                    Buffer.CurrentBackground = TerminalColor.FromAnsi16((byte)(code - 100 + 8));
                    break;
                case 38 or 48:
                {
                    var isFg = code == 38;
                    if (i + 2 < parts.Length && parts[i + 1] == "5" && int.TryParse(parts[i + 2], out var idx256))
                    {
                        var col = TerminalColor.FromAnsi256((byte)Math.Clamp(idx256, 0, 255));
                        if (isFg) Buffer.CurrentForeground = col;
                        else Buffer.CurrentBackground = col;
                        i += 2;
                    }
                    else if (i + 4 < parts.Length && parts[i + 1] == "2" &&
                             int.TryParse(parts[i + 2], out var r) &&
                             int.TryParse(parts[i + 3], out var g) &&
                             int.TryParse(parts[i + 4], out var b))
                    {
                        var col = TerminalColor.FromRgb((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255));
                        if (isFg) Buffer.CurrentForeground = col;
                        else Buffer.CurrentBackground = col;
                        i += 4;
                    }
                    break;
                }
            }
        }
    }

    private static string? HandleOsc(string content)
    {
        var sep = content.IndexOf(';');
        if (sep > 0 && (content[..sep] is "0" or "2"))
        {
            var title = content[(sep + 1)..].Trim();
            return string.IsNullOrEmpty(title) ? null : title;
        }
        return null;
    }
}

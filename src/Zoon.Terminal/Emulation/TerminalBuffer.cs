using System.Text;
using System.Text.RegularExpressions;

namespace Zoon.Terminal.Emulation;

public enum TerminalLinkKind
{
    Url = 0,
    FilePath = 1
}

public sealed record TerminalLinkHit(
    int BufferRow,
    int StartCol,
    int Length,
    string DisplayText,
    TerminalLinkKind Kind,
    string Target,
    int? Line = null,
    int? Column = null);

public sealed record TerminalSearchMatch(int BufferRow, int StartCol, int Length);

public readonly record struct TerminalCellPosition(int BufferRow, int Col) : IComparable<TerminalCellPosition>
{
    public int CompareTo(TerminalCellPosition other)
    {
        var rowCmp = BufferRow.CompareTo(other.BufferRow);
        return rowCmp != 0 ? rowCmp : Col.CompareTo(other.Col);
    }
}

/// <summary>
/// Полноценный потокобезопасный 2D-экранный буфер VT100/xterm (cols × rows) с историей прокрутки (scrollback),
/// альтернативным буфером (?1049h/l для TUI вроде vim/htop), поиском по выводу и детектором ссылок.
/// </summary>
public sealed partial class TerminalBuffer
{
    public const int MaxScrollbackLines = 2000;

    private readonly Lock _sync = new();
    private readonly List<TerminalCell[]> _scrollback = [];

    private TerminalCell[][] _screen;
    private TerminalCell[][]? _savedMainScreen;
    private int _savedMainCursorRow;
    private int _savedMainCursorCol;

    private int _savedCursorRow;
    private int _savedCursorCol;
    private bool _pendingWrap;

    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public int CursorRow { get; private set; }
    public int CursorCol { get; private set; }
    public bool CursorVisible { get; set; } = true;
    public bool IsAlternateScreen { get; private set; }
    public bool ApplicationCursorKeys { get; set; }
    public bool BracketedPasteMode { get; set; }
    public int ScrollTop { get; private set; }
    public int ScrollBottom { get; private set; }

    public TerminalColor CurrentForeground { get; set; } = TerminalColor.Default;
    public TerminalColor CurrentBackground { get; set; } = TerminalColor.Default;
    public TerminalCellFlags CurrentFlags { get; set; } = TerminalCellFlags.None;

    public long Version { get; private set; }

    public int ScrollbackCount
    {
        get { lock (_sync) return IsAlternateScreen ? 0 : _scrollback.Count; }
    }

    public int TotalLineCount
    {
        get { lock (_sync) return (IsAlternateScreen ? 0 : _scrollback.Count) + Rows; }
    }

    public event Action? BufferChanged;

    [GeneratedRegex(@"https?://[^\s<>""'()\[\]{}]+", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?:(?:/|[A-Za-z]:\\|\.{1,2}/)?(?:[A-Za-z0-9_.\-]+/)*[A-Za-z0-9_.\-]+\.(?:csproj|slnx|cs|cpp|cxx|cc|hpp|c|h|tsx|ts|jsx|js|mjs|cjs|json|html|htm|scss|css|axaml|xaml|xml|md|txt|sh|py|cmake|yaml|yml))(?![A-Za-z0-9_])(?:\((\d+)(?:,(\d+))?\)|:(\d+)(?::(\d+))?)?", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex FilePathRegex();

    public TerminalBuffer(int columns = 100, int rows = 24)
    {
        Columns = Math.Clamp(columns, 10, 400);
        Rows = Math.Clamp(rows, 3, 200);
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
        _screen = CreateEmptyGrid(Columns, Rows);
    }

    public Lock SyncRoot => _sync;

    public void NotifyChanged()
    {
        lock (_sync)
        {
            Version++;
        }
        BufferChanged?.Invoke();
    }

    public void Resize(int newCols, int newRows)
    {
        newCols = Math.Clamp(newCols, 10, 400);
        newRows = Math.Clamp(newRows, 3, 200);

        lock (_sync)
        {
            if (newCols == Columns && newRows == Rows)
            {
                return;
            }

            var next = CreateEmptyGrid(newCols, newRows);
            var copyRows = Math.Min(Rows, newRows);
            var copyCols = Math.Min(Columns, newCols);

            // Keep bottom rows anchored if shrinking vertically
            var srcRowOffset = Rows > newRows && CursorRow >= newRows
                ? Math.Min(Rows - newRows, CursorRow - newRows + 1)
                : 0;

            if (!IsAlternateScreen && srcRowOffset > 0)
            {
                for (var r = 0; r < srcRowOffset; r++)
                {
                    PushScrollbackLocked(_screen[r]);
                }
            }

            for (var r = 0; r < copyRows; r++)
            {
                var srcRow = _screen[r + srcRowOffset];
                Array.Copy(srcRow, 0, next[r], 0, Math.Min(srcRow.Length, copyCols));
            }

            _screen = next;
            Columns = newCols;
            Rows = newRows;
            CursorRow = Math.Clamp(CursorRow - srcRowOffset, 0, Rows - 1);
            CursorCol = Math.Clamp(CursorCol, 0, Columns - 1);
            ScrollTop = 0;
            ScrollBottom = Rows - 1;
            _pendingWrap = false;
            Version++;
        }

        BufferChanged?.Invoke();
    }

    public void WriteCharLocked(char ch)
    {
        if (_pendingWrap)
        {
            _pendingWrap = false;
            CursorCol = 0;
            LineFeedLocked();
        }

        if (CursorRow >= 0 && CursorRow < Rows && CursorCol >= 0 && CursorCol < Columns)
        {
            _screen[CursorRow][CursorCol] = new TerminalCell
            {
                Character = ch,
                Foreground = CurrentForeground,
                Background = CurrentBackground,
                Flags = CurrentFlags
            };
        }

        if (CursorCol >= Columns - 1)
        {
            _pendingWrap = true;
        }
        else
        {
            CursorCol++;
        }
    }

    public void CarriageReturnLocked()
    {
        CursorCol = 0;
        _pendingWrap = false;
    }

    public void BackspaceLocked()
    {
        _pendingWrap = false;
        if (CursorCol > 0)
        {
            CursorCol--;
        }
    }

    public void TabLocked()
    {
        _pendingWrap = false;
        var nextStop = ((CursorCol / 8) + 1) * 8;
        CursorCol = Math.Min(Columns - 1, nextStop);
    }

    public void LineFeedLocked()
    {
        _pendingWrap = false;
        if (CursorRow == ScrollBottom)
        {
            ScrollUpLocked(1);
        }
        else if (CursorRow < Rows - 1)
        {
            CursorRow++;
        }
    }

    public void ReverseIndexLocked()
    {
        _pendingWrap = false;
        if (CursorRow == ScrollTop)
        {
            ScrollDownLocked(1);
        }
        else if (CursorRow > 0)
        {
            CursorRow--;
        }
    }

    public void SetCursorPositionLocked(int row1Based, int col1Based)
    {
        _pendingWrap = false;
        CursorRow = Math.Clamp(row1Based - 1, 0, Rows - 1);
        CursorCol = Math.Clamp(col1Based - 1, 0, Columns - 1);
    }

    public void MoveCursorLocked(int deltaRow, int deltaCol)
    {
        _pendingWrap = false;
        CursorRow = Math.Clamp(CursorRow + deltaRow, 0, Rows - 1);
        CursorCol = Math.Clamp(CursorCol + deltaCol, 0, Columns - 1);
    }

    public void SaveCursorLocked()
    {
        _savedCursorRow = CursorRow;
        _savedCursorCol = CursorCol;
    }

    public void RestoreCursorLocked()
    {
        _pendingWrap = false;
        CursorRow = Math.Clamp(_savedCursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(_savedCursorCol, 0, Columns - 1);
    }

    public void SetScrollRegionLocked(int top1Based, int bottom1Based)
    {
        var top = Math.Clamp(top1Based - 1, 0, Rows - 1);
        var bottom = Math.Clamp(bottom1Based - 1, 0, Rows - 1);
        if (top < bottom)
        {
            ScrollTop = top;
            ScrollBottom = bottom;
        }
        else
        {
            ScrollTop = 0;
            ScrollBottom = Rows - 1;
        }
        SetCursorPositionLocked(1, 1);
    }

    public void ScrollUpLocked(int count)
    {
        count = Math.Clamp(count, 1, Rows);
        for (var n = 0; n < count; n++)
        {
            if (!IsAlternateScreen && ScrollTop == 0 && ScrollBottom == Rows - 1)
            {
                PushScrollbackLocked(_screen[0]);
            }

            for (var r = ScrollTop; r < ScrollBottom; r++)
            {
                _screen[r] = _screen[r + 1];
            }

            _screen[ScrollBottom] = CreateBlankRow(Columns, CurrentBackground);
        }
    }

    public void ScrollDownLocked(int count)
    {
        count = Math.Clamp(count, 1, Rows);
        for (var n = 0; n < count; n++)
        {
            for (var r = ScrollBottom; r > ScrollTop; r--)
            {
                _screen[r] = _screen[r - 1];
            }

            _screen[ScrollTop] = CreateBlankRow(Columns, CurrentBackground);
        }
    }

    public void EraseInDisplayLocked(int mode)
    {
        _pendingWrap = false;
        switch (mode)
        {
            case 0: // Cursor to end
                EraseInLineLocked(0);
                for (var r = CursorRow + 1; r < Rows; r++)
                {
                    _screen[r] = CreateBlankRow(Columns, CurrentBackground);
                }
                break;
            case 1: // Start to cursor
                for (var r = 0; r < CursorRow; r++)
                {
                    _screen[r] = CreateBlankRow(Columns, CurrentBackground);
                }
                EraseInLineLocked(1);
                break;
            case 2: // Entire screen
                if (!IsAlternateScreen)
                {
                    // Push non-empty top rows into scrollback like xterm/VS Code
                    for (var r = 0; r < Rows; r++)
                    {
                        if (!IsRowBlank(_screen[r]))
                        {
                            PushScrollbackLocked(_screen[r]);
                        }
                    }
                }
                for (var r = 0; r < Rows; r++)
                {
                    _screen[r] = CreateBlankRow(Columns, CurrentBackground);
                }
                break;
            case 3: // Entire screen + scrollback
                _scrollback.Clear();
                for (var r = 0; r < Rows; r++)
                {
                    _screen[r] = CreateBlankRow(Columns, CurrentBackground);
                }
                break;
        }
    }

    public void EraseInLineLocked(int mode)
    {
        _pendingWrap = false;
        var row = _screen[CursorRow];
        var blank = TerminalCell.BlankWithBg(CurrentBackground);

        switch (mode)
        {
            case 0: // Cursor to end of line
                for (var c = CursorCol; c < Columns; c++) row[c] = blank;
                break;
            case 1: // Start of line to cursor
                for (var c = 0; c <= CursorCol && c < Columns; c++) row[c] = blank;
                break;
            case 2: // Entire line
                for (var c = 0; c < Columns; c++) row[c] = blank;
                break;
        }
    }

    public void EraseCharsLocked(int count)
    {
        var row = _screen[CursorRow];
        var blank = TerminalCell.BlankWithBg(CurrentBackground);
        var end = Math.Min(Columns, CursorCol + Math.Max(1, count));
        for (var c = CursorCol; c < end; c++)
        {
            row[c] = blank;
        }
    }

    public void InsertCharsLocked(int count)
    {
        count = Math.Clamp(count, 1, Columns);
        var row = _screen[CursorRow];
        var blank = TerminalCell.BlankWithBg(CurrentBackground);

        for (var c = Columns - 1; c >= CursorCol + count; c--)
        {
            row[c] = row[c - count];
        }

        for (var c = CursorCol; c < Math.Min(Columns, CursorCol + count); c++)
        {
            row[c] = blank;
        }
    }

    public void DeleteCharsLocked(int count)
    {
        count = Math.Clamp(count, 1, Columns);
        var row = _screen[CursorRow];
        var blank = TerminalCell.BlankWithBg(CurrentBackground);

        for (var c = CursorCol; c < Columns - count; c++)
        {
            row[c] = row[c + count];
        }

        for (var c = Math.Max(CursorCol, Columns - count); c < Columns; c++)
        {
            row[c] = blank;
        }
    }

    public void InsertLinesLocked(int count)
    {
        if (CursorRow < ScrollTop || CursorRow > ScrollBottom) return;
        count = Math.Clamp(count, 1, ScrollBottom - CursorRow + 1);
        for (var n = 0; n < count; n++)
        {
            for (var r = ScrollBottom; r > CursorRow; r--)
            {
                _screen[r] = _screen[r - 1];
            }
            _screen[CursorRow] = CreateBlankRow(Columns, CurrentBackground);
        }
    }

    public void DeleteLinesLocked(int count)
    {
        if (CursorRow < ScrollTop || CursorRow > ScrollBottom) return;
        count = Math.Clamp(count, 1, ScrollBottom - CursorRow + 1);
        for (var n = 0; n < count; n++)
        {
            for (var r = CursorRow; r < ScrollBottom; r++)
            {
                _screen[r] = _screen[r + 1];
            }
            _screen[ScrollBottom] = CreateBlankRow(Columns, CurrentBackground);
        }
    }

    public void EnterAlternateScreenLocked()
    {
        if (IsAlternateScreen) return;
        _savedMainScreen = _screen;
        _savedMainCursorRow = CursorRow;
        _savedMainCursorCol = CursorCol;
        _screen = CreateEmptyGrid(Columns, Rows);
        IsAlternateScreen = true;
        CursorRow = 0;
        CursorCol = 0;
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
        _pendingWrap = false;
    }

    public void ExitAlternateScreenLocked()
    {
        if (!IsAlternateScreen) return;
        if (_savedMainScreen is not null)
        {
            if (_savedMainScreen.Length == Rows && _savedMainScreen[0].Length == Columns)
            {
                _screen = _savedMainScreen;
            }
            else
            {
                _screen = CreateEmptyGrid(Columns, Rows);
                var copyR = Math.Min(Rows, _savedMainScreen.Length);
                for (var r = 0; r < copyR; r++)
                {
                    Array.Copy(_savedMainScreen[r], 0, _screen[r], 0, Math.Min(Columns, _savedMainScreen[r].Length));
                }
            }
            _savedMainScreen = null;
        }

        IsAlternateScreen = false;
        CursorRow = Math.Clamp(_savedMainCursorRow, 0, Rows - 1);
        CursorCol = Math.Clamp(_savedMainCursorCol, 0, Columns - 1);
        ScrollTop = 0;
        ScrollBottom = Rows - 1;
        _pendingWrap = false;
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _scrollback.Clear();
            _screen = CreateEmptyGrid(Columns, Rows);
            CursorRow = 0;
            CursorCol = 0;
            _pendingWrap = false;
            Version++;
        }
        BufferChanged?.Invoke();
    }

    public void ResetAttributesLocked()
    {
        CurrentForeground = TerminalColor.Default;
        CurrentBackground = TerminalColor.Default;
        CurrentFlags = TerminalCellFlags.None;
    }

    /// <summary>
    /// Возвращает снимок видимых строк для потокобезопасного рендеринга в Avalonia (scrollOffsetLines = 0 — самый низ).
    /// </summary>
    public (TerminalCell[][] VisibleRows, int TopBufferRow, int CursorBufferRow, int CursorCol, bool CursorVisible, int MaxScrollOffset) CaptureSnapshot(int scrollOffsetLines)
    {
        lock (_sync)
        {
            var sbCount = IsAlternateScreen ? 0 : _scrollback.Count;
            var total = sbCount + Rows;
            var clampedOffset = Math.Clamp(scrollOffsetLines, 0, sbCount);
            var topBufferRow = Math.Max(0, total - Rows - clampedOffset);

            var snapshot = new TerminalCell[Rows][];
            for (var r = 0; r < Rows; r++)
            {
                var bufRow = topBufferRow + r;
                var src = GetRowLocked(bufRow, sbCount);
                var copy = new TerminalCell[Columns];
                if (src is not null)
                {
                    Array.Copy(src, 0, copy, 0, Math.Min(src.Length, Columns));
                    for (var c = src.Length; c < Columns; c++)
                    {
                        copy[c] = TerminalCell.Empty;
                    }
                }
                else
                {
                    Array.Fill(copy, TerminalCell.Empty);
                }
                snapshot[r] = copy;
            }

            return (snapshot, topBufferRow, sbCount + CursorRow, CursorCol, CursorVisible, sbCount);
        }
    }

    public string ExtractText(TerminalCellPosition start, TerminalCellPosition end)
    {
        if (start.CompareTo(end) > 0)
        {
            (start, end) = (end, start);
        }

        lock (_sync)
        {
            var sbCount = IsAlternateScreen ? 0 : _scrollback.Count;
            var total = sbCount + Rows;
            var sb = new StringBuilder();

            var fromRow = Math.Clamp(start.BufferRow, 0, total - 1);
            var toRow = Math.Clamp(end.BufferRow, 0, total - 1);

            for (var r = fromRow; r <= toRow; r++)
            {
                var row = GetRowLocked(r, sbCount);
                if (row is null) continue;

                var cStart = r == fromRow ? Math.Clamp(start.Col, 0, row.Length - 1) : 0;
                var cEnd = r == toRow ? Math.Clamp(end.Col, 0, row.Length - 1) : row.Length - 1;

                var lineSb = new StringBuilder();
                for (var c = cStart; c <= cEnd; c++)
                {
                    lineSb.Append(row[c].Character == '\0' ? ' ' : row[c].Character);
                }

                sb.Append(lineSb.ToString().TrimEnd());
                if (r < toRow)
                {
                    sb.AppendLine();
                }
            }

            return sb.ToString();
        }
    }

    public string GetAllText()
    {
        lock (_sync)
        {
            var sbCount = IsAlternateScreen ? 0 : _scrollback.Count;
            var total = sbCount + Rows;
            var lines = new List<string>(total);

            for (var r = 0; r < total; r++)
            {
                var row = GetRowLocked(r, sbCount);
                lines.Add(row is null ? string.Empty : RowToString(row));
            }

            // Trim trailing empty rows
            while (lines.Count > 0 && string.IsNullOrEmpty(lines[^1]))
            {
                lines.RemoveAt(lines.Count - 1);
            }

            return string.Join('\n', lines);
        }
    }

    public IReadOnlyList<TerminalSearchMatch> Search(string query, bool matchCase = false)
    {
        if (string.IsNullOrEmpty(query))
        {
            return [];
        }

        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matches = new List<TerminalSearchMatch>();

        lock (_sync)
        {
            var sbCount = IsAlternateScreen ? 0 : _scrollback.Count;
            var total = sbCount + Rows;

            for (var r = 0; r < total; r++)
            {
                var row = GetRowLocked(r, sbCount);
                if (row is null) continue;

                var text = RowToString(row);
                if (text.Length < query.Length) continue;

                var idx = 0;
                while ((idx = text.IndexOf(query, idx, comparison)) >= 0)
                {
                    matches.Add(new TerminalSearchMatch(r, idx, query.Length));
                    idx += Math.Max(1, query.Length);
                }
            }
        }

        return matches;
    }

    public TerminalLinkHit? DetectLinkAt(int bufferRow, int col)
    {
        string text;
        lock (_sync)
        {
            var sbCount = IsAlternateScreen ? 0 : _scrollback.Count;
            var row = GetRowLocked(bufferRow, sbCount);
            if (row is null) return null;
            text = RowToString(row);
        }

        if (string.IsNullOrWhiteSpace(text) || col < 0 || col >= text.Length)
        {
            return null;
        }

        // 1. Check URLs first
        foreach (Match m in UrlRegex().Matches(text))
        {
            var trimmed = m.Value.TrimEnd('.', ',', ';', ':');
            if (col >= m.Index && col < m.Index + trimmed.Length)
            {
                return new TerminalLinkHit(bufferRow, m.Index, trimmed.Length, trimmed, TerminalLinkKind.Url, trimmed);
            }
        }

        // 2. Check File paths (with optional :line:col or (line,col))
        foreach (Match m in FilePathRegex().Matches(text))
        {
            if (col >= m.Index && col < m.Index + m.Length)
            {
                var raw = m.Value;
                int? line = null;
                int? colNum = null;
                var target = raw;

                if (m.Groups[1].Success && int.TryParse(m.Groups[1].Value, out var pLine))
                {
                    line = pLine;
                    if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var pCol)) colNum = pCol;
                    var parenIdx = raw.IndexOf('(');
                    if (parenIdx > 0) target = raw[..parenIdx];
                }
                else if (m.Groups[3].Success && int.TryParse(m.Groups[3].Value, out var cLine))
                {
                    line = cLine;
                    if (m.Groups[4].Success && int.TryParse(m.Groups[4].Value, out var cCol)) colNum = cCol;
                    var colonIdx = raw.LastIndexOf($":{cLine}", StringComparison.Ordinal);
                    if (colonIdx > 0) target = raw[..colonIdx];
                }

                return new TerminalLinkHit(bufferRow, m.Index, m.Length, raw, TerminalLinkKind.FilePath, target, line, colNum);
            }
        }

        return null;
    }

    public (int StartCol, int EndCol) GetWordBoundsAt(int bufferRow, int col)
    {
        string text;
        lock (_sync)
        {
            var sbCount = IsAlternateScreen ? 0 : _scrollback.Count;
            var row = GetRowLocked(bufferRow, sbCount);
            if (row is null) return (col, col);
            text = RowToString(row);
        }

        if (text.Length == 0 || col < 0 || col >= text.Length)
        {
            return (col, col);
        }

        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or ':';

        var start = col;
        var end = col;
        while (start > 0 && IsWordChar(text[start - 1])) start--;
        while (end < text.Length - 1 && IsWordChar(text[end + 1])) end++;
        return (start, end);
    }

    private TerminalCell[]? GetRowLocked(int bufferRow, int sbCount)
    {
        if (bufferRow < 0) return null;
        if (!IsAlternateScreen && bufferRow < sbCount)
        {
            return _scrollback[bufferRow];
        }

        var screenRow = bufferRow - sbCount;
        return screenRow >= 0 && screenRow < Rows ? _screen[screenRow] : null;
    }

    private void PushScrollbackLocked(TerminalCell[] row)
    {
        var clone = new TerminalCell[row.Length];
        Array.Copy(row, clone, row.Length);
        _scrollback.Add(clone);
        if (_scrollback.Count > MaxScrollbackLines)
        {
            _scrollback.RemoveAt(0);
        }
    }

    private static TerminalCell[][] CreateEmptyGrid(int cols, int rows)
    {
        var grid = new TerminalCell[rows][];
        for (var r = 0; r < rows; r++)
        {
            grid[r] = CreateBlankRow(cols, TerminalColor.Default);
        }
        return grid;
    }

    private static TerminalCell[] CreateBlankRow(int cols, TerminalColor bg)
    {
        var row = new TerminalCell[cols];
        var cell = TerminalCell.BlankWithBg(bg);
        Array.Fill(row, cell);
        return row;
    }

    private static bool IsRowBlank(TerminalCell[] row)
    {
        for (var i = 0; i < row.Length; i++)
        {
            if (row[i].Character != ' ' && row[i].Character != '\0')
            {
                return false;
            }
        }
        return true;
    }

    private static string RowToString(TerminalCell[] row)
    {
        var end = row.Length;
        while (end > 0 && (row[end - 1].Character == ' ' || row[end - 1].Character == '\0'))
        {
            end--;
        }

        if (end == 0) return string.Empty;
        var chars = new char[end];
        for (var i = 0; i < end; i++)
        {
            chars[i] = row[i].Character == '\0' ? ' ' : row[i].Character;
        }
        return new string(chars);
    }
}

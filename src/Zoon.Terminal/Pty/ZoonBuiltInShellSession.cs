using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Zoon.Core.Toolchains;

namespace Zoon.Terminal.Pty;

/// <summary>
/// Полностью встроенная кроссплатформенная оболочка Zoon Shell (zoon-sh) на .NET 10.
/// Работает одинаково на Windows, Linux и macOS без зависимости от bash/PowerShell:
/// интерактивное редактирование строки, история команд (↑/↓), автодополнение (Tab),
/// базовые UNIX-команды, запуск внешних бинарников и интеграция с компиляторами Zoon (run/build/toolchains).
/// </summary>
public sealed class ZoonBuiltInShellSession(ToolchainManager? toolchainManager = null) : IPtySession
{
    private static readonly string[] BuiltInCommands =
    [
        "help", "pwd", "cd", "ls", "dir", "cat", "echo", "mkdir", "touch",
        "rm", "cp", "mv", "grep", "env", "export", "unset", "which",
        "clear", "cls", "history", "uname", "whoami", "toolchains", "run", "build", "exit"
    ];

    private readonly Lock _inputLock = new();
    private readonly Queue<string> _commandQueue = new();
    private bool _isDrainingQueue;
    private readonly StringBuilder _lineBuf = new();
    private readonly List<string> _history = [];
    private readonly Dictionary<string, string> _env = new(StringComparer.OrdinalIgnoreCase);

    private string _cwd = Environment.CurrentDirectory;
    private int _cursorPos;
    private int _historyIndex = -1;
    private Process? _runningChild;
    private bool _running;
    private bool _disposed;

    // Escape sequence parser for incoming VT100 keyboard chords (arrows, Home/End, Delete)
    private bool _inEsc;
    private bool _inCsi;
    private readonly StringBuilder _escSeq = new();

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string ShellName => "zoon-sh";
    public TerminalShellKind ShellKind => TerminalShellKind.ZoonBuiltIn;
    public bool IsRunning => _running && !_disposed;
    public bool IsNativePty => false;

    public event Action<string>? OutputReceived;
    public event Action<int>? Exited;
    public event Action<string>? IdeCommandRequested;

    public void Start(PtyStartOptions options)
    {
        _cwd = Directory.Exists(options.WorkingDirectory)
            ? Path.GetFullPath(options.WorkingDirectory)
            : Environment.CurrentDirectory;

        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v)
            {
                _env[k] = v;
            }
        }

        _running = true;
        Emit($"\x1b]0;zoon-sh — {FormatShortPath(_cwd)}\x07");
        Emit("\x1b[1mZoon Shell\x1b[0m \x1b[90m(built-in .NET 10 · help / toolchains / run / build)\x1b[0m\r\n");
        EmitPrompt();
    }

    public void Write(string text)
    {
        if (!IsRunning || string.IsNullOrEmpty(text))
        {
            return;
        }

        // If a child executable is running, forward raw input or handle Ctrl+C
        var activeChild = _runningChild;
        if (activeChild is { HasExited: false })
        {
            if (text.Contains('\x03'))
            {
                SendInterrupt();
                return;
            }

            try
            {
                activeChild.StandardInput.Write(text);
                activeChild.StandardInput.Flush();
            }
            catch
            {
                // Ignore if child closed stdin
            }
            return;
        }

        var shouldStartDrain = false;

        lock (_inputLock)
        {
            // Strip bracketed paste wrappers cleanly if present
            text = text.Replace("\x1b[200~", string.Empty, StringComparison.Ordinal)
                       .Replace("\x1b[201~", string.Empty, StringComparison.Ordinal);

            foreach (var ch in text)
            {
                if (_inEsc)
                {
                    if (!_inCsi)
                    {
                        if (ch is '[' or 'O')
                        {
                            _inCsi = true;
                            _escSeq.Clear();
                            continue;
                        }
                        _inEsc = false;
                        continue;
                    }

                    if (ch >= 0x40 && ch <= 0x7E)
                    {
                        HandleEscapeKeyLocked(_escSeq.ToString(), ch);
                        _inEsc = false;
                        _inCsi = false;
                        _escSeq.Clear();
                    }
                    else
                    {
                        _escSeq.Append(ch);
                    }
                    continue;
                }

                switch (ch)
                {
                    case '\x1b':
                        _inEsc = true;
                        _inCsi = false;
                        break;

                    case '\x03': // Ctrl+C
                        Emit("^C\r\n");
                        _lineBuf.Clear();
                        _cursorPos = 0;
                        _historyIndex = -1;
                        EmitPrompt();
                        break;

                    case '\x0c': // Ctrl+L
                        Emit("\x1b[2J\x1b[H");
                        EmitPrompt();
                        RedrawLineFromStartLocked();
                        break;

                    case '\x01': // Ctrl+A (Home)
                        MoveLineCursorLocked(0);
                        break;

                    case '\x05': // Ctrl+E (End)
                        MoveLineCursorLocked(_lineBuf.Length);
                        break;

                    case '\x15': // Ctrl+U (Kill line)
                        ReplaceCurrentInputLocked(string.Empty);
                        break;

                    case '\r':
                    case '\n':
                        Emit("\r\n");
                        var cmd = _lineBuf.ToString().Trim();
                        _lineBuf.Clear();
                        _cursorPos = 0;
                        _historyIndex = -1;
                        if (!string.IsNullOrEmpty(cmd))
                        {
                            _history.Add(cmd);
                            _commandQueue.Enqueue(cmd);
                            if (!_isDrainingQueue)
                            {
                                _isDrainingQueue = true;
                                shouldStartDrain = true;
                            }
                        }
                        else
                        {
                            EmitPrompt();
                        }
                        break;

                    case '\x7f':
                    case '\b':
                        HandleBackspaceLocked();
                        break;

                    case '\t':
                        HandleTabCompleteLocked();
                        break;

                    default:
                        if (ch >= 0x20)
                        {
                            InsertCharLocked(ch);
                        }
                        break;
                }
            }
        }

        if (shouldStartDrain)
        {
            _ = Task.Run(DrainCommandQueueAsync);
        }
    }

    private async Task DrainCommandQueueAsync()
    {
        while (true)
        {
            string nextCmd;
            lock (_inputLock)
            {
                if (!IsRunning || _commandQueue.Count == 0)
                {
                    _isDrainingQueue = false;
                    return;
                }

                nextCmd = _commandQueue.Dequeue();
            }

            await ExecuteCommandAsync(nextCmd);
        }
    }

    public void WriteLine(string command) => Write(command + "\r");

    public void SendInterrupt()
    {
        var child = _runningChild;
        if (child is { HasExited: false })
        {
            try
            {
                child.Kill(entireProcessTree: true);
                Emit("^C\r\n");
            }
            catch
            {
                // Already exited
            }
        }
        else if (IsRunning)
        {
            Write("\x03");
        }
    }

    public void Resize(int columns, int rows) { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        var child = _runningChild;
        if (child is { HasExited: false })
        {
            try { child.Kill(entireProcessTree: true); } catch { }
        }
        child?.Dispose();
    }

    private void InsertCharLocked(char ch)
    {
        if (_cursorPos == _lineBuf.Length)
        {
            _lineBuf.Append(ch);
            _cursorPos++;
            Emit(ch.ToString());
            return;
        }

        _lineBuf.Insert(_cursorPos, ch);
        var tail = _lineBuf.ToString(_cursorPos, _lineBuf.Length - _cursorPos);
        _cursorPos++;
        var back = tail.Length - 1;
        Emit(back > 0 ? $"{tail}\x1b[{back}D" : tail);
    }

    private void HandleBackspaceLocked()
    {
        if (_cursorPos <= 0) return;

        _cursorPos--;
        _lineBuf.Remove(_cursorPos, 1);

        var tail = _lineBuf.ToString(_cursorPos, _lineBuf.Length - _cursorPos);
        var back = tail.Length;
        Emit(back > 0 ? $"\b{tail} \x1b[{back + 1}D" : "\b \b");
    }

    private void HandleDeleteLocked()
    {
        if (_cursorPos >= _lineBuf.Length) return;

        _lineBuf.Remove(_cursorPos, 1);
        var tail = _lineBuf.ToString(_cursorPos, _lineBuf.Length - _cursorPos);
        Emit($"{tail} \x1b[{tail.Length + 1}D");
    }

    private void MoveLineCursorLocked(int targetPos)
    {
        targetPos = Math.Clamp(targetPos, 0, _lineBuf.Length);
        var delta = targetPos - _cursorPos;
        if (delta == 0) return;

        _cursorPos = targetPos;
        Emit(delta > 0 ? $"\x1b[{delta}C" : $"\x1b[{-delta}D");
    }

    private void ReplaceCurrentInputLocked(string next)
    {
        if (_cursorPos > 0)
        {
            Emit($"\x1b[{_cursorPos}D");
        }
        Emit("\x1b[K");
        _lineBuf.Clear();
        _lineBuf.Append(next);
        _cursorPos = _lineBuf.Length;
        if (next.Length > 0)
        {
            Emit(next);
        }
    }

    private void RedrawLineFromStartLocked()
    {
        if (_lineBuf.Length > 0)
        {
            Emit(_lineBuf.ToString());
            var back = _lineBuf.Length - _cursorPos;
            if (back > 0) Emit($"\x1b[{back}D");
        }
    }

    private void HandleEscapeKeyLocked(string param, char finalByte)
    {
        switch (finalByte)
        {
            case 'A': // Up (history prev)
                if (_history.Count == 0) break;
                _historyIndex = _historyIndex < 0 ? _history.Count - 1 : Math.Max(0, _historyIndex - 1);
                ReplaceCurrentInputLocked(_history[_historyIndex]);
                break;
            case 'B': // Down (history next)
                if (_historyIndex < 0) break;
                if (_historyIndex >= _history.Count - 1)
                {
                    _historyIndex = -1;
                    ReplaceCurrentInputLocked(string.Empty);
                }
                else
                {
                    _historyIndex++;
                    ReplaceCurrentInputLocked(_history[_historyIndex]);
                }
                break;
            case 'C': // Right
                MoveLineCursorLocked(_cursorPos + 1);
                break;
            case 'D': // Left
                MoveLineCursorLocked(_cursorPos - 1);
                break;
            case 'H': // Home
                MoveLineCursorLocked(0);
                break;
            case 'F': // End
                MoveLineCursorLocked(_lineBuf.Length);
                break;
            case '~' when param == "3": // Delete
                HandleDeleteLocked();
                break;
            case '~' when param is "1" or "7":
                MoveLineCursorLocked(0);
                break;
            case '~' when param is "4" or "8":
                MoveLineCursorLocked(_lineBuf.Length);
                break;
        }
    }

    private void HandleTabCompleteLocked()
    {
        var current = _lineBuf.ToString();
        var lastSpace = current.LastIndexOf(' ');
        var token = lastSpace < 0 ? current : current[(lastSpace + 1)..];
        var prefix = lastSpace < 0 ? string.Empty : current[..(lastSpace + 1)];

        var matches = new List<string>();
        if (lastSpace < 0)
        {
            matches.AddRange(BuiltInCommands.Where(c => c.StartsWith(token, StringComparison.OrdinalIgnoreCase)));
        }

        try
        {
            var dirPart = Path.GetDirectoryName(token);
            var namePart = Path.GetFileName(token);
            var searchDir = string.IsNullOrEmpty(dirPart) ? _cwd : Path.GetFullPath(Path.Combine(_cwd, dirPart));
            if (Directory.Exists(searchDir))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(searchDir))
                {
                    var name = Path.GetFileName(entry);
                    if (name.StartsWith(namePart, StringComparison.OrdinalIgnoreCase))
                    {
                        var rel = string.IsNullOrEmpty(dirPart) ? name : Path.Combine(dirPart, name);
                        if (Directory.Exists(entry)) rel += "/";
                        matches.Add(rel);
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable directories
        }

        if (matches.Count == 1)
        {
            ReplaceCurrentInputLocked(prefix + matches[0]);
        }
        else if (matches.Count > 1)
        {
            var common = LongestCommonPrefix(matches);
            if (common.Length > token.Length)
            {
                ReplaceCurrentInputLocked(prefix + common);
            }
            else
            {
                Emit("\r\n\x1b[90m" + string.Join("  ", matches.Take(16)) + "\x1b[0m\r\n");
                EmitPrompt();
                RedrawLineFromStartLocked();
            }
        }
    }

    private async Task ExecuteCommandAsync(string rawCommand)
    {
        var tokens = TokenizeArguments(ExpandVariables(rawCommand));
        if (tokens.Count == 0)
        {
            EmitPrompt();
            return;
        }

        var cmd = tokens[0];
        var args = tokens.Skip(1).ToList();

        try
        {
            switch (cmd.ToLowerInvariant())
            {
                case "help":
                    Emit("\x1b[1mZoon Shell — встроенные команды:\x1b[0m\r\n");
                    Emit("  \x1b[36mФайлы:\x1b[0m       ls [-a|-l], cd, pwd, cat, mkdir, touch, rm [-r], cp, mv, grep\r\n");
                    Emit("  \x1b[36mСистема:\x1b[0m     echo, env, export K=V, unset K, which, uname, whoami, history, clear, exit\r\n");
                    Emit("  \x1b[36mZoon IDE:\x1b[0m    run (F5), build (Ctrl+Shift+B), toolchains\r\n");
                    Emit("  \x1b[90mТакже напрямую запускаются любые внешние утилиты (dotnet, git, clang++, gcc, node...)\x1b[0m\r\n");
                    break;

                case "clear":
                case "cls":
                    Emit("\x1b[2J\x1b[H");
                    break;

                case "pwd":
                    Emit($"{_cwd}\r\n");
                    break;

                case "cd":
                    ExecuteCd(args);
                    break;

                case "ls":
                case "dir":
                    ExecuteLs(args);
                    break;

                case "cat":
                    ExecuteCat(args);
                    break;

                case "echo":
                    Emit(string.Join(' ', args) + "\r\n");
                    break;

                case "mkdir":
                    foreach (var d in args.Where(a => !a.StartsWith('-')))
                    {
                        Directory.CreateDirectory(ResolvePath(d));
                    }
                    break;

                case "touch":
                    foreach (var f in args)
                    {
                        var p = ResolvePath(f);
                        if (!File.Exists(p)) File.WriteAllText(p, string.Empty);
                        else File.SetLastWriteTimeUtc(p, DateTime.UtcNow);
                    }
                    break;

                case "rm":
                    ExecuteRm(args);
                    break;

                case "cp":
                    if (args.Count >= 2)
                    {
                        File.Copy(ResolvePath(args[0]), ResolvePath(args[1]), overwrite: true);
                    }
                    else Emit("\x1b[31musage: cp <src> <dst>\x1b[0m\r\n");
                    break;

                case "mv":
                    if (args.Count >= 2)
                    {
                        var src = ResolvePath(args[0]);
                        var dst = ResolvePath(args[1]);
                        if (Directory.Exists(src)) Directory.Move(src, dst);
                        else File.Move(src, dst, overwrite: true);
                    }
                    else Emit("\x1b[31musage: mv <src> <dst>\x1b[0m\r\n");
                    break;

                case "grep":
                    ExecuteGrep(args);
                    break;

                case "env":
                    foreach (var kv in _env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        Emit($"\x1b[36m{kv.Key}\x1b[0m={kv.Value}\r\n");
                    }
                    break;

                case "export":
                    foreach (var arg in args)
                    {
                        var eq = arg.IndexOf('=');
                        if (eq > 0) _env[arg[..eq]] = arg[(eq + 1)..];
                    }
                    break;

                case "unset":
                    foreach (var arg in args) _env.Remove(arg);
                    break;

                case "which":
                    foreach (var name in args)
                    {
                        var found = BuiltInCommands.Contains(name, StringComparer.OrdinalIgnoreCase)
                            ? $"{name}: zoon-sh built-in"
                            : (FindInPath(name) ?? $"{name}: not found");
                        Emit($"{found}\r\n");
                    }
                    break;

                case "history":
                    for (var i = 0; i < _history.Count; i++)
                    {
                        Emit($"  \x1b[90m{i + 1,4}\x1b[0m  {_history[i]}\r\n");
                    }
                    break;

                case "uname":
                    Emit($"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})\r\n");
                    break;

                case "whoami":
                    Emit($"{Environment.UserName}\r\n");
                    break;

                case "toolchains":
                    if (toolchainManager is not null)
                    {
                        foreach (var c in toolchainManager.DiscoverAll())
                        {
                            var color = c.IsReady ? "32" : "33";
                            Emit($"  \x1b[{color}m●\x1b[0m \x1b[1m{c.DisplayName}\x1b[0m \x1b[90m[{c.Origin}]\x1b[0m — {c.Notes}\r\n");
                        }
                    }
                    else
                    {
                        IdeCommandRequested?.Invoke("toolchains");
                    }
                    break;

                case "run":
                case "build":
                    IdeCommandRequested?.Invoke(cmd.ToLowerInvariant());
                    break;

                case "exit":
                    _running = false;
                    Emit("\x1b[90m[zoon-sh closed]\x1b[0m\r\n");
                    Exited?.Invoke(0);
                    return;

                default:
                    await RunExternalProcessAsync(cmd, args);
                    break;
            }
        }
        catch (Exception ex)
        {
            Emit($"\x1b[31mzoon-sh: {ex.Message}\x1b[0m\r\n");
        }

        if (IsRunning)
        {
            EmitPrompt();
        }
    }

    private void ExecuteCd(List<string> args)
    {
        var target = args.Count == 0 || args[0] == "~"
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : ResolvePath(args[0]);

        if (!Directory.Exists(target))
        {
            Emit($"\x1b[31mcd: нет такого каталога: {target}\x1b[0m\r\n");
            return;
        }

        _cwd = Path.GetFullPath(target);
        Emit($"\x1b]0;zoon-sh — {FormatShortPath(_cwd)}\x07");
    }

    private void ExecuteLs(List<string> args)
    {
        var showAll = args.Any(a => a.StartsWith('-') && a.Contains('a'));
        var longFmt = args.Any(a => a.StartsWith('-') && a.Contains('l'));
        var pathArg = args.FirstOrDefault(a => !a.StartsWith('-'));
        var dir = string.IsNullOrEmpty(pathArg) ? _cwd : ResolvePath(pathArg);

        if (!Directory.Exists(dir))
        {
            Emit($"\x1b[31mls: путь не найден: {dir}\x1b[0m\r\n");
            return;
        }

        var entries = Directory.EnumerateFileSystemEntries(dir)
            .Select(p => new { Full = p, Name = Path.GetFileName(p), IsDir = Directory.Exists(p) })
            .Where(e => showAll || !e.Name.StartsWith('.'))
            .OrderByDescending(e => e.IsDir)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (longFmt)
        {
            foreach (var e in entries)
            {
                var info = e.IsDir ? (FileSystemInfo)new DirectoryInfo(e.Full) : new FileInfo(e.Full);
                var size = e.IsDir ? "   <DIR>" : $"{((FileInfo)info).Length,8}";
                var nameStr = e.IsDir ? $"\x1b[34m{e.Name}/\x1b[0m" : e.Name;
                Emit($"\x1b[90m{info.LastWriteTime:yyyy-MM-dd HH:mm}\x1b[0m  {size}  {nameStr}\r\n");
            }
        }
        else
        {
            var formatted = entries.Select(e => e.IsDir ? $"\x1b[34m{e.Name}/\x1b[0m" : e.Name);
            Emit(string.Join("   ", formatted) + "\r\n");
        }
    }

    private void ExecuteCat(List<string> args)
    {
        if (args.Count == 0)
        {
            Emit("\x1b[31musage: cat <file>\x1b[0m\r\n");
            return;
        }

        foreach (var file in args)
        {
            var path = ResolvePath(file);
            if (!File.Exists(path))
            {
                Emit($"\x1b[31mcat: файл не найден: {file}\x1b[0m\r\n");
                continue;
            }

            var content = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
            Emit(content);
            if (!content.EndsWith('\n')) Emit("\r\n");
        }
    }

    private void ExecuteRm(List<string> args)
    {
        var recursive = args.Any(a => a.StartsWith('-') && (a.Contains('r') || a.Contains('R')));
        foreach (var item in args.Where(a => !a.StartsWith('-')))
        {
            var path = ResolvePath(item);
            if (File.Exists(path)) File.Delete(path);
            else if (Directory.Exists(path)) Directory.Delete(path, recursive);
            else Emit($"\x1b[31mrm: не найдено: {item}\x1b[0m\r\n");
        }
    }

    private void ExecuteGrep(List<string> args)
    {
        if (args.Count < 2)
        {
            Emit("\x1b[31musage: grep <pattern> <file>\x1b[0m\r\n");
            return;
        }

        var pattern = args[0];
        foreach (var file in args.Skip(1))
        {
            var path = ResolvePath(file);
            if (!File.Exists(path)) continue;
            var lines = File.ReadAllLines(path);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    Emit($"\x1b[36m{file}:{i + 1}\x1b[0m: {lines[i]}\r\n");
                }
            }
        }
    }

    private async Task RunExternalProcessAsync(string fileName, List<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = _cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var kv in _env)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) Emit(e.Data + "\r\n"); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) Emit($"\x1b[31m{e.Data}\x1b[0m\r\n"); };

        try
        {
            proc.Start();
            _runningChild = proc;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync();
        }
        catch (Exception)
        {
            Emit($"\x1b[31mzoon-sh: команда не найдена: {fileName}\x1b[0m\r\n");
        }
        finally
        {
            _runningChild = null;
        }
    }

    private string ResolvePath(string input)
    {
        if (input.StartsWith("~/", StringComparison.Ordinal) || input == "~")
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            input = input == "~" ? home : Path.Combine(home, input[2..]);
        }

        return Path.IsPathRooted(input) ? Path.GetFullPath(input) : Path.GetFullPath(Path.Combine(_cwd, input));
    }

    private string ExpandVariables(string text)
    {
        if (!text.Contains('$')) return text;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '$' && i + 1 < text.Length && (char.IsLetter(text[i + 1]) || text[i + 1] == '_'))
            {
                var start = i + 1;
                var end = start;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
                var key = text[start..end];
                if (_env.TryGetValue(key, out var val)) sb.Append(val);
                i = end - 1;
            }
            else
            {
                sb.Append(text[i]);
            }
        }
        return sb.ToString();
    }

    private static List<string> TokenizeArguments(string line)
    {
        var list = new List<string>();
        var current = new StringBuilder();
        var inSingle = false;
        var inDouble = false;

        foreach (var ch in line)
        {
            if (ch == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (ch == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (char.IsWhiteSpace(ch) && !inSingle && !inDouble)
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }

        if (current.Length > 0) list.Add(current.ToString());
        return list;
    }

    private string? FindInPath(string command)
    {
        if (!_env.TryGetValue("PATH", out var pathVar)) return null;
        var exts = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, command + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static string LongestCommonPrefix(List<string> items)
    {
        var prefix = items[0];
        for (var i = 1; i < items.Count; i++)
        {
            var len = 0;
            while (len < prefix.Length && len < items[i].Length &&
                   char.ToLowerInvariant(prefix[len]) == char.ToLowerInvariant(items[i][len]))
            {
                len++;
            }
            prefix = prefix[..len];
            if (prefix.Length == 0) break;
        }
        return prefix;
    }

    private void EmitPrompt()
    {
        Emit($"\x1b[36mzoon\x1b[0m \x1b[90m{FormatShortPath(_cwd)}\x1b[0m \x1b[1m$\x1b[0m ");
    }

    private static string FormatShortPath(string fullPath)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && fullPath.StartsWith(home, StringComparison.OrdinalIgnoreCase))
        {
            var rel = fullPath[home.Length..].Replace('\\', '/');
            return string.IsNullOrEmpty(rel) ? "~" : "~" + rel;
        }
        return fullPath.Replace('\\', '/');
    }

    private void Emit(string text) => OutputReceived?.Invoke(text);
}

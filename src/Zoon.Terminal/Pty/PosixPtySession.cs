using System.Runtime.InteropServices;
using System.Text;

namespace Zoon.Terminal.Pty;

/// <summary>
/// Нативный POSIX PTY-терминал для Linux и macOS на базе openpty + ioctl(TIOCSWINSZ) + posix_spawn.
/// Полностью потокобезопасен внутри .NET 10 CoreCLR (не вызывает fork() напрямую в многопоточном процессе).
/// </summary>
public sealed class PosixPtySession : IPtySession
{
    private const ushort LinuxTiocSwinsz = 0x5414;
    private const ulong MacTiocSwinsz = 0x80087467;
    private const short LinuxPosixSpawnSetSid = 0x80;
    private const int PosixOpenRdWr = 2; // O_RDWR without O_NOCTTY -> acquires ctty after setsid
    private const int SigInt = 2;
    private const int SigTerm = 15;
    private const short PollIn = 0x0001;
    private const short PollHup = 0x0010;
    private const short PollErr = 0x0008;

    private int _masterFd = -1;
    private int _childPid = -1;
    private CancellationTokenSource? _readCts;
    private Task? _readTask;
    private bool _disposed;

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string ShellName { get; private set; } = "bash";
    public TerminalShellKind ShellKind => TerminalShellKind.SystemPty;
    public bool IsRunning => _childPid > 0 && !_disposed;
    public bool IsNativePty => true;

    public event Action<string>? OutputReceived;
    public event Action<int>? Exited;

    public void Start(PtyStartOptions options)
    {
        var shell = ResolveShell(options.ShellPath);
        ShellName = Path.GetFileName(shell);

        var winSize = new WinSize
        {
            Row = (ushort)Math.Clamp(options.Rows, 5, 500),
            Col = (ushort)Math.Clamp(options.Columns, 20, 500),
            XPixel = 0,
            YPixel = 0
        };

        var opened = TryOpenPty(out var masterFd, out var slaveFd, ref winSize);
        if (!opened || masterFd < 0 || slaveFd < 0)
        {
            throw new InvalidOperationException("Не удалось открыть POSIX PTY через openpty.");
        }

        _masterFd = masterFd;

        var fileActions = Marshal.AllocHGlobal(512);
        var spawnAttr = Marshal.AllocHGlobal(512);
        var zeroBuf = new byte[512];
        Marshal.Copy(zeroBuf, 0, fileActions, 512);
        Marshal.Copy(zeroBuf, 0, spawnAttr, 512);

        try
        {
            var isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
            var slavePath = GetSlavePath(masterFd);

            if (posix_spawn_file_actions_init(fileActions) != 0)
            {
                throw new InvalidOperationException("posix_spawn_file_actions_init failed.");
            }

            posix_spawn_file_actions_addclose(fileActions, masterFd);

            if (isLinux && !string.IsNullOrEmpty(slavePath))
            {
                // Opening slavePath WITHOUT O_NOCTTY after POSIX_SPAWN_SETSID automatically
                // assigns the PTY as the controlling terminal (ctty) for full job control & Ctrl+C!
                posix_spawn_file_actions_addclose(fileActions, slaveFd);
                posix_spawn_file_actions_addopen(fileActions, 0, slavePath, PosixOpenRdWr, 0);
                posix_spawn_file_actions_adddup2(fileActions, 0, 1);
                posix_spawn_file_actions_adddup2(fileActions, 0, 2);
            }
            else
            {
                posix_spawn_file_actions_adddup2(fileActions, slaveFd, 0);
                posix_spawn_file_actions_adddup2(fileActions, slaveFd, 1);
                posix_spawn_file_actions_adddup2(fileActions, slaveFd, 2);
                if (slaveFd > 2)
                {
                    posix_spawn_file_actions_addclose(fileActions, slaveFd);
                }
            }

            if (isLinux && Directory.Exists(options.WorkingDirectory))
            {
                // glibc 2.29+ supports changing child cwd atomically inside posix_spawn
                _ = posix_spawn_file_actions_addchdir_np(fileActions, options.WorkingDirectory);
            }

            posix_spawnattr_init(spawnAttr);
            if (isLinux)
            {
                posix_spawnattr_setflags(spawnAttr, LinuxPosixSpawnSetSid);
            }

            var argv = BuildNullTerminatedStringArray([shell, "-i"]);
            var envList = BuildEnvironmentList();
            var envp = BuildNullTerminatedStringArray(envList);

            try
            {
                var rc = posix_spawn(out var pid, shell, fileActions, spawnAttr, argv, envp);
                if (rc != 0 || pid <= 0)
                {
                    throw new InvalidOperationException($"posix_spawn завершился с ошибкой {rc}.");
                }

                _childPid = pid;
            }
            finally
            {
                FreeNullTerminatedStringArray(argv);
                FreeNullTerminatedStringArray(envp);
                posix_spawn_file_actions_destroy(fileActions);
                posix_spawnattr_destroy(spawnAttr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(fileActions);
            Marshal.FreeHGlobal(spawnAttr);
            close(slaveFd);
        }

        _readCts = new CancellationTokenSource();
        _readTask = Task.Run(() => ReadLoop(_readCts.Token));
    }

    public void Write(string text)
    {
        if (_masterFd < 0 || _disposed || string.IsNullOrEmpty(text))
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        unsafe
        {
            fixed (byte* ptr = bytes)
            {
                _ = write(_masterFd, (IntPtr)ptr, (nuint)bytes.Length);
            }
        }
    }

    public void WriteLine(string command) => Write(command + "\n");

    public void SendInterrupt()
    {
        if (_masterFd >= 0 && !_disposed)
        {
            Write("\x03");
        }
        else if (_childPid > 0)
        {
            _ = kill(_childPid, SigInt);
        }
    }

    public void Resize(int columns, int rows)
    {
        if (_masterFd < 0 || _disposed)
        {
            return;
        }

        var winSize = new WinSize
        {
            Row = (ushort)Math.Clamp(rows, 5, 500),
            Col = (ushort)Math.Clamp(columns, 20, 500),
            XPixel = 0,
            YPixel = 0
        };

        var req = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? MacTiocSwinsz : LinuxTiocSwinsz;
        _ = ioctl(_masterFd, req, ref winSize);
    }

    private void ReadLoop(CancellationToken ct)
    {
        var buffer = new byte[4096];
        var decoder = Encoding.UTF8.GetDecoder();
        var charBuf = new char[4096];

        try
        {
            while (!ct.IsCancellationRequested && _masterFd >= 0)
            {
                var pfd = new PollFd { Fd = _masterFd, Events = PollIn, Revents = 0 };
                var pollRc = poll(ref pfd, 1, 80);
                if (pollRc == 0)
                {
                    continue;
                }

                if (pollRc < 0)
                {
                    break;
                }

                if ((pfd.Revents & (PollErr | PollHup)) != 0 && (pfd.Revents & PollIn) == 0)
                {
                    break;
                }

                nint bytesRead;
                unsafe
                {
                    fixed (byte* ptr = buffer)
                    {
                        bytesRead = read(_masterFd, (IntPtr)ptr, (nuint)buffer.Length);
                    }
                }

                if (bytesRead <= 0)
                {
                    break;
                }

                var charCount = decoder.GetChars(buffer, 0, (int)bytesRead, charBuf, 0, flush: false);
                if (charCount > 0)
                {
                    OutputReceived?.Invoke(new string(charBuf, 0, charCount));
                }
            }
        }
        catch
        {
            // Master FD closed during shutdown
        }
        finally
        {
            var exitCode = 0;
            if (_childPid > 0)
            {
                _ = waitpid(_childPid, out var status, 1); // WNOHANG
                exitCode = (status >> 8) & 0xFF;
                _childPid = -1;
            }
            Exited?.Invoke(exitCode);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _readCts?.Cancel();

        if (_childPid > 0)
        {
            _ = kill(_childPid, SigTerm);
            _ = waitpid(_childPid, out _, 1);
            _childPid = -1;
        }

        if (_masterFd >= 0)
        {
            _ = close(_masterFd);
            _masterFd = -1;
        }

        try { _readTask?.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        _readCts?.Dispose();
    }

    private static string? GetSlavePath(int masterFd)
    {
        try
        {
            var ptr = ptsname(masterFd);
            return ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(ptr);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryOpenPty(out int masterFd, out int slaveFd, ref WinSize winSize)
    {
        masterFd = -1;
        slaveFd = -1;

        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return openpty_macos(out masterFd, out slaveFd, IntPtr.Zero, IntPtr.Zero, ref winSize) == 0;
            }

            return openpty_linux(out masterFd, out slaveFd, IntPtr.Zero, IntPtr.Zero, ref winSize) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveShell(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred))
        {
            return preferred;
        }

        var envShell = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrWhiteSpace(envShell) && File.Exists(envShell))
        {
            return envShell;
        }

        foreach (var candidate in new[] { "/bin/bash", "/usr/bin/bash", "/bin/zsh", "/bin/sh" })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "/bin/sh";
    }

    private static List<string> BuildEnvironmentList()
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string k && entry.Value is string v)
            {
                dict[k] = v;
            }
        }

        dict["TERM"] = "xterm-256color";
        dict["COLORTERM"] = "truecolor";
        dict["ZOON_TERMINAL"] = "1";

        return dict.Select(kv => $"{kv.Key}={kv.Value}").ToList();
    }

    private static IntPtr[] BuildNullTerminatedStringArray(IReadOnlyList<string> items)
    {
        var arr = new IntPtr[items.Count + 1];
        for (var i = 0; i < items.Count; i++)
        {
            arr[i] = Marshal.StringToCoTaskMemUTF8(items[i]);
        }
        arr[items.Count] = IntPtr.Zero;
        return arr;
    }

    private static void FreeNullTerminatedStringArray(IntPtr[] arr)
    {
        foreach (var ptr in arr)
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Row;
        public ushort Col;
        public ushort XPixel;
        public ushort YPixel;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int poll(ref PollFd fds, nuint nfds, int timeout);

    [DllImport("libc", EntryPoint = "openpty", SetLastError = true)]
    private static extern int openpty_linux(out int amaster, out int aslave, IntPtr name, IntPtr termp, ref WinSize winp);

    [DllImport("libSystem.dylib", EntryPoint = "openpty", SetLastError = true)]
    private static extern int openpty_macos(out int amaster, out int aslave, IntPtr name, IntPtr termp, ref WinSize winp);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, ref WinSize winSize);

    [DllImport("libc", SetLastError = true)]
    private static extern nint read(int fd, IntPtr buf, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int fd, IntPtr buf, nuint count);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn_file_actions_init(IntPtr fileActions);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn_file_actions_destroy(IntPtr fileActions);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr ptsname(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn_file_actions_addopen(
        IntPtr fileActions,
        int fd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int oflag,
        uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn_file_actions_adddup2(IntPtr fileActions, int fd, int newfd);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn_file_actions_addclose(IntPtr fileActions, int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn_file_actions_addchdir_np(
        IntPtr fileActions,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawnattr_init(IntPtr attr);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawnattr_destroy(IntPtr attr);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawnattr_setflags(IntPtr attr, short flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn(
        out int pid,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        IntPtr fileActions,
        IntPtr attrp,
        IntPtr[] argv,
        IntPtr[] envp);
}

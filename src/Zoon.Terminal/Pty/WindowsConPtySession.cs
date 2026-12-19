using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Zoon.Terminal.Pty;

/// <summary>
/// Нативный Windows ConPTY-терминал (CreatePseudoConsole / ResizePseudoConsole / CreateProcessW)
/// для Windows 10/11 с поддержкой pwsh.exe / powershell.exe / cmd.exe.
/// </summary>
public sealed class WindowsConPtySession : IPtySession
{
    private const uint ExtendedStartupinfoPresent = 0x00080000;
    private static readonly IntPtr ProcThreadAttributePseudoConsole = new(0x00020016);

    private IntPtr _hpc = IntPtr.Zero;
    private IntPtr _processHandle = IntPtr.Zero;
    private SafeFileHandle? _inputWriteSide;
    private SafeFileHandle? _outputReadSide;
    private FileStream? _writerStream;
    private FileStream? _readerStream;
    private CancellationTokenSource? _readCts;
    private bool _disposed;

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string ShellName { get; private set; } = "powershell";
    public TerminalShellKind ShellKind => TerminalShellKind.SystemPty;
    public bool IsRunning => _processHandle != IntPtr.Zero && !_disposed;
    public bool IsNativePty => true;

    public event Action<string>? OutputReceived;
    public event Action<int>? Exited;

    public void Start(PtyStartOptions options)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            throw new PlatformNotSupportedException("WindowsConPtySession поддерживается только в Windows.");
        }

        var shell = ResolveWindowsShell(options.ShellPath);
        ShellName = Path.GetFileNameWithoutExtension(shell);

        if (!CreatePipe(out var inputReadSide, out _inputWriteSide, IntPtr.Zero, 0) ||
            !CreatePipe(out _outputReadSide, out var outputWriteSide, IntPtr.Zero, 0))
        {
            throw new InvalidOperationException("Не удалось создать каналы для Windows ConPTY.");
        }

        var size = new Coord { X = (short)Math.Clamp(options.Columns, 20, 500), Y = (short)Math.Clamp(options.Rows, 5, 500) };
        var hr = CreatePseudoConsole(size, inputReadSide, outputWriteSide, 0, out _hpc);
        if (hr != 0)
        {
            inputReadSide.Dispose();
            outputWriteSide.Dispose();
            throw new InvalidOperationException($"CreatePseudoConsole failed with HRESULT 0x{hr:X8}.");
        }

        var lpSize = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
        var attrList = Marshal.AllocHGlobal(lpSize);

        try
        {
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize) ||
                !UpdateProcThreadAttribute(attrList, 0, ProcThreadAttributePseudoConsole, _hpc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new InvalidOperationException("Не удалось привязать PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE.");
            }

            var startupInfo = new StartupInfoEx
            {
                StartupInfo = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() },
                lpAttributeList = attrList
            };

            var cwd = Directory.Exists(options.WorkingDirectory) ? options.WorkingDirectory : Environment.CurrentDirectory;
            if (!CreateProcessW(null, shell, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupinfoPresent, IntPtr.Zero, cwd, ref startupInfo, out var procInfo))
            {
                throw new InvalidOperationException($"CreateProcessW failed ({Marshal.GetLastWin32Error()}).");
            }

            _processHandle = procInfo.hProcess;
            CloseHandle(procInfo.hThread);
        }
        finally
        {
            DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal(attrList);
            inputReadSide.Dispose();
            outputWriteSide.Dispose();
        }

        _writerStream = new FileStream(_inputWriteSide, FileAccess.Write);
        _readerStream = new FileStream(_outputReadSide, FileAccess.Read);

        _readCts = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoopAsync(_readCts.Token));
    }

    public void Write(string text)
    {
        if (_writerStream is null || _disposed || string.IsNullOrEmpty(text)) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        _writerStream.Write(bytes, 0, bytes.Length);
        _writerStream.Flush();
    }

    public void WriteLine(string command) => Write(command + "\r\n");

    public void SendInterrupt() => Write("\x03");

    public void Resize(int columns, int rows)
    {
        if (_hpc == IntPtr.Zero || _disposed) return;
        var size = new Coord { X = (short)Math.Clamp(columns, 20, 500), Y = (short)Math.Clamp(rows, 5, 500) };
        _ = ResizePseudoConsole(_hpc, size);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested && _readerStream is not null)
            {
                var read = await _readerStream.ReadAsync(buffer, ct);
                if (read <= 0) break;
                OutputReceived?.Invoke(Encoding.UTF8.GetString(buffer, 0, read));
            }
        }
        catch
        {
            // Closed on shutdown
        }
        finally
        {
            Exited?.Invoke(0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _readCts?.Cancel();

        if (_hpc != IntPtr.Zero)
        {
            ClosePseudoConsole(_hpc);
            _hpc = IntPtr.Zero;
        }

        if (_processHandle != IntPtr.Zero)
        {
            TerminateProcess(_processHandle, 0);
            CloseHandle(_processHandle);
            _processHandle = IntPtr.Zero;
        }

        _writerStream?.Dispose();
        _readerStream?.Dispose();
        _inputWriteSide?.Dispose();
        _outputReadSide?.Dispose();
        _readCts?.Dispose();
    }

    private static string ResolveWindowsShell(string? preferred)
    {
        if (!string.IsNullOrWhiteSpace(preferred)) return preferred;
        return "powershell.exe";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, string lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory, ref StartupInfoEx lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);
}

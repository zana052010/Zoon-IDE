using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Zoon.Terminal.Pty;

/// <summary>
/// Резервный кроссплатформенный интерактивный shell на перенаправленных потоках,
/// если системный PTY недоступен в ограниченном окружении.
/// </summary>
public sealed class RedirectedProcessPtySession : IPtySession
{
    private Process? _process;
    private bool _disposed;

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string ShellName { get; private set; } = "shell";
    public TerminalShellKind ShellKind => TerminalShellKind.SystemPty;
    public bool IsRunning => _process is { HasExited: false } && !_disposed;
    public bool IsNativePty => false;

    public event Action<string>? OutputReceived;
    public event Action<int>? Exited;

    public void Start(PtyStartOptions options)
    {
        var isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var fileName = options.ShellPath ?? (isWin ? "cmd.exe" : "/bin/bash");
        ShellName = Path.GetFileNameWithoutExtension(fileName);

        var cwd = Directory.Exists(options.WorkingDirectory) ? options.WorkingDirectory : Environment.CurrentDirectory;
        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = cwd,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };

        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) OutputReceived?.Invoke(e.Data + "\n"); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) OutputReceived?.Invoke(e.Data + "\n"); };
        _process.Exited += (_, _) => Exited?.Invoke(_process.ExitCode);

        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public void Write(string text)
    {
        if (!IsRunning || _process is null) return;
        _process.StandardInput.Write(text);
        _process.StandardInput.Flush();
    }

    public void WriteLine(string command)
    {
        if (!IsRunning || _process is null) return;
        _process.StandardInput.WriteLine(command);
        _process.StandardInput.Flush();
    }

    public void SendInterrupt()
    {
        if (!IsRunning || _process is null) return;
        try { _process.Kill(entireProcessTree: true); } catch { }
    }

    public void Resize(int columns, int rows) { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_process is { HasExited: false })
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
        }
        _process?.Dispose();
    }
}

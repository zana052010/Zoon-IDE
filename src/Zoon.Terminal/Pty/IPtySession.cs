namespace Zoon.Terminal.Pty;

public enum TerminalShellKind
{
    SystemPty = 0,
    ZoonBuiltIn = 1
}

public sealed record PtyStartOptions(
    string WorkingDirectory,
    string? ShellPath = null,
    int Columns = 100,
    int Rows = 24,
    TerminalShellKind ShellKind = TerminalShellKind.SystemPty);

public interface IPtySession : IDisposable
{
    string Id { get; }
    string ShellName { get; }
    TerminalShellKind ShellKind { get; }
    bool IsRunning { get; }
    bool IsNativePty { get; }

    event Action<string>? OutputReceived;
    event Action<int>? Exited;

    void Start(PtyStartOptions options);
    void Write(string text);
    void WriteLine(string command);
    void SendInterrupt();
    void Resize(int columns, int rows);
}

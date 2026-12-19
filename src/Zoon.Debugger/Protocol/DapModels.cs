using Zoon.Sdk.Models;

namespace Zoon.Debugger.Protocol;

public enum DebugAdapterKind
{
    NetCoreDbg = 0,
    GdbDap = 1,
    LldbDap = 2,
    JsDebug = 3,
    BuiltInInspector = 4
}

public enum DebugState
{
    Stopped = 0,
    Running = 1,
    Paused = 2
}

public sealed record BreakpointItem(string FilePath, int Line, bool Enabled = true, string? Condition = null);

public sealed record StackFrameItem(int Id, string Name, string FilePath, int Line, int Column);

public sealed record DebugVariableItem(string Name, string Value, string TypeName, string Scope = "Locals");

public sealed record WatchItem(string Expression, string Result);

public sealed record MemoryDumpLine(string AddressHex, string BytesHex, string AsciiPreview);

public sealed record DebugAdapterDiscovery(
    DebugAdapterKind Kind,
    string DisplayName,
    string? ExecutablePath,
    string Arguments,
    bool IsInstalled,
    IReadOnlyList<LanguageId> Languages);

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Zoon.Core.Execution;

public sealed class ProcessRunnerService
{
    public async Task<int> RunShellCommandAsync(
        string commandLine,
        string workingDirectory,
        Action<string> onOutputLine,
        Action<string>? onErrorLine = null,
        CancellationToken cancellationToken = default)
    {
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var fileName = isWindows ? "cmd.exe" : "/bin/bash";
        var arguments = isWindows ? $"/c {commandLine}" : $"-lc \"{commandLine.Replace("\"", "\\\"")}\"";

        var effectiveDir = Directory.Exists(workingDirectory)
            ? workingDirectory
            : Environment.CurrentDirectory;

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = effectiveDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            },
            EnableRaisingEvents = true
        };

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                onOutputLine(e.Data);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                (onErrorLine ?? onOutputLine)(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }
}

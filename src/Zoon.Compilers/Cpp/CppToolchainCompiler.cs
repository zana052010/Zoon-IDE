using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Zoon.Compilers.Diagnostics;
using Zoon.Core.Toolchains;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Compilers.Cpp;

/// <summary>
/// Компилятор C и C++ для Zoon IDE:
/// приоритет 1 — встроенный портативный zig cc / zig c++ / tcc / llvm;
/// приоритет 2 — системные clang / clang++ / gcc / g++ и CMake (с генерацией compile_commands.json).
/// </summary>
public sealed class CppToolchainCompiler(ToolchainManager toolchainManager) : IEmbeddedCompiler
{
    public string Id => "zoon-cpp-toolchain";
    public string DisplayName => "Zoon C / C++ Compiler";
    public IReadOnlyList<LanguageId> SupportedLanguages { get; } = [LanguageId.C, LanguageId.Cpp];

    public CompilerInfo Inspect() => toolchainManager.DiscoverCppCompiler();

    public async Task<CompilationResult> CompileAsync(CompilationRequest request, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var isC = request.Language == LanguageId.C;
        var compilerInfo = isC ? toolchainManager.DiscoverCCompiler() : toolchainManager.DiscoverCppCompiler();

        if (!compilerInfo.IsReady || string.IsNullOrWhiteSpace(compilerInfo.ExecutablePath))
        {
            var missingMsg = $"Компилятор {(isC ? "C" : "C++")} не найден. {compilerInfo.Notes}";
            return new CompilationResult(
                false,
                1,
                null,
                string.Empty,
                missingMsg,
                [new DiagnosticItem(request.SourcePath, 1, 1, DiagnosticSeverity.Error, "CC001", missingMsg, "C/C++")],
                sw.Elapsed);
        }

        Directory.CreateDirectory(request.OutputDirectory);

        // Materialize virtual/unsaved source into output build directory so compilers can read it cleanly
        var ext = isC ? ".c" : ".cpp";
        var baseName = Path.GetFileNameWithoutExtension(request.SourcePath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "main";
        }

        string effectiveSourcePath;
        if (request.SourceCode is not null || request.SourcePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase))
        {
            effectiveSourcePath = Path.Combine(request.OutputDirectory, $"{baseName}{ext}");
            await File.WriteAllTextAsync(effectiveSourcePath, request.SourceCode ?? string.Empty, Encoding.UTF8, cancellationToken);
        }
        else
        {
            effectiveSourcePath = request.SourcePath;
        }

        var exeExt = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : string.Empty;
        var outputBinary = Path.Combine(request.OutputDirectory, $"{baseName}{exeExt}");

        var exeName = Path.GetFileNameWithoutExtension(compilerInfo.ExecutablePath).ToLowerInvariant();
        var args = BuildCompilerArgs(exeName, isC, effectiveSourcePath, outputBinary, request.ExtraArguments);

        var (compileExit, compileOut, compileErr) = await RunProcessAsync(
            compilerInfo.ExecutablePath,
            args,
            request.OutputDirectory,
            cancellationToken);

        var combinedOutput = string.IsNullOrWhiteSpace(compileErr) ? compileOut : $"{compileOut}\n{compileErr}".Trim();
        var rawDiags = CompilerDiagnosticParser.Parse(combinedOutput, compilerInfo.DisplayName, request.SourcePath);

        // Normalize temp file path back to user's logical SourcePath so Problems panel jumps directly to open tab
        var normalizedDiags = rawDiags
            .Select(d => d.FilePath.Equals(effectiveSourcePath, StringComparison.OrdinalIgnoreCase)
                ? d with { FilePath = request.SourcePath }
                : d)
            .ToList();

        if (compileExit != 0)
        {
            return new CompilationResult(
                false,
                compileExit,
                null,
                compileOut,
                compileErr,
                normalizedDiags,
                sw.Elapsed);
        }

        if (!request.RunAfterCompile)
        {
            return new CompilationResult(
                true,
                0,
                outputBinary,
                $"[{exeName}] compiled {Path.GetFileName(request.SourcePath)} -> {outputBinary} ({sw.ElapsedMilliseconds} ms)",
                compileErr,
                normalizedDiags,
                sw.Elapsed);
        }

        var (runExit, runOut, runErr) = await RunProcessAsync(outputBinary, string.Empty, request.OutputDirectory, cancellationToken);
        return new CompilationResult(
            runExit == 0,
            runExit,
            outputBinary,
            runOut,
            string.IsNullOrWhiteSpace(runErr) ? compileErr : runErr,
            normalizedDiags,
            sw.Elapsed);
    }

    public async Task<CompilationResult> BuildCMakeProjectAsync(string workspaceRoot, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var buildDir = Path.Combine(workspaceRoot, "build");

        var (cfgExit, cfgOut, cfgErr) = await RunProcessAsync(
            "cmake",
            $"-S \"{workspaceRoot}\" -B \"{buildDir}\" -DCMAKE_EXPORT_COMPILE_COMMANDS=ON",
            workspaceRoot,
            cancellationToken);

        if (cfgExit != 0)
        {
            var diags = CompilerDiagnosticParser.Parse($"{cfgOut}\n{cfgErr}", "CMake", Path.Combine(workspaceRoot, "CMakeLists.txt"));
            return new CompilationResult(false, cfgExit, null, cfgOut, cfgErr, diags, sw.Elapsed);
        }

        var (bldExit, bldOut, bldErr) = await RunProcessAsync(
            "cmake",
            $"--build \"{buildDir}\"",
            workspaceRoot,
            cancellationToken);

        var combined = $"{bldOut}\n{bldErr}";
        var buildDiags = CompilerDiagnosticParser.Parse(combined, "CMake");
        return new CompilationResult(
            bldExit == 0,
            bldExit,
            buildDir,
            $"{cfgOut}\n{bldOut}".Trim(),
            bldErr,
            buildDiags,
            sw.Elapsed);
    }

    private static string BuildCompilerArgs(string exeName, bool isC, string sourcePath, string outputBinary, string[]? extra)
    {
        var extraStr = extra is { Length: > 0 } ? " " + string.Join(" ", extra) : string.Empty;

        if (exeName == "zig")
        {
            var subCmd = isC ? "cc -std=c17" : "c++ -std=c++20";
            return $"{subCmd} \"{sourcePath}\" -O2 -Wall -o \"{outputBinary}\"{extraStr}";
        }

        if (exeName == "tcc")
        {
            return $"\"{sourcePath}\" -o \"{outputBinary}\"{extraStr}";
        }

        var stdFlag = isC ? "-std=c17" : "-std=c++20";
        return $"{stdFlag} -Wall \"{sourcePath}\" -O2 -o \"{outputBinary}\"{extraStr}";
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return (1, string.Empty, $"Не удалось запустить '{fileName}': {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, stdout.ToString().TrimEnd(), stderr.ToString().TrimEnd());
    }
}

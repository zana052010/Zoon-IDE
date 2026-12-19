using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Zoon.Compilers.Diagnostics;
using Zoon.Core.Toolchains;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Compilers.Web;

/// <summary>
/// Web-компилятор и валидатор (TS/TSX/JS/JSX/HTML/CSS/JSON):
/// - Приоритет 1: встроенный портативный Bun или esbuild (toolchains/&lt;rid&gt;/);
/// - Приоритет 2: системный Node.js (включая --experimental-strip-types для TypeScript);
/// - Приоритет 3: встроенный нулезависимый валидатор/транспилятор на .NET 10 (работает даже без Bun/Node!).
/// </summary>
public sealed partial class WebToolchainCompiler(ToolchainManager toolchainManager) : IEmbeddedCompiler
{
    public string Id => "zoon-web-toolchain";
    public string DisplayName => "Zoon Web Compiler (Bun / esbuild / Built-in)";

    public IReadOnlyList<LanguageId> SupportedLanguages { get; } =
    [
        LanguageId.TypeScript,
        LanguageId.TypeScriptReact,
        LanguageId.JavaScript,
        LanguageId.JavaScriptReact,
        LanguageId.Html,
        LanguageId.Css,
        LanguageId.Scss,
        LanguageId.Json
    ];

    public CompilerInfo Inspect() => toolchainManager.DiscoverWebCompiler();

    [GeneratedRegex(@":\s*(?:string|number|boolean|any|unknown|void|never)\b", RegexOptions.Compiled)]
    private static partial Regex SimpleTypeAnnotationRegex();

    public async Task<CompilationResult> CompileAsync(CompilationRequest request, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var code = request.SourceCode;
        if (code is null && File.Exists(request.SourcePath))
        {
            code = await File.ReadAllTextAsync(request.SourcePath, Encoding.UTF8, cancellationToken);
        }
        code ??= string.Empty;

        Directory.CreateDirectory(request.OutputDirectory);

        // JSON validation directly in-process with exact line/col diagnostics
        if (request.Language == LanguageId.Json)
        {
            return ValidateJsonInProcess(request.SourcePath, code, sw);
        }

        // HTML / CSS / SCSS in-process validation + emit
        if (request.Language is LanguageId.Html or LanguageId.Css or LanguageId.Scss)
        {
            return await ValidateAndEmitMarkupOrStyleAsync(request, code, sw, cancellationToken);
        }

        var fileName = Path.GetFileName(request.SourcePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "index.ts";
        }

        var effectiveSourcePath = request.SourcePath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase) || request.SourceCode is not null
            ? Path.Combine(request.OutputDirectory, fileName)
            : request.SourcePath;

        if (effectiveSourcePath != request.SourcePath)
        {
            await File.WriteAllTextAsync(effectiveSourcePath, code, Encoding.UTF8, cancellationToken);
        }

        var compilerInfo = toolchainManager.DiscoverWebCompiler();
        var exeName = compilerInfo.ExecutablePath is not null
            ? Path.GetFileNameWithoutExtension(compilerInfo.ExecutablePath).ToLowerInvariant()
            : string.Empty;

        // 1. Bundled or system Bun
        if (compilerInfo.IsReady && exeName == "bun" && compilerInfo.ExecutablePath is not null)
        {
            return await RunBunAsync(compilerInfo.ExecutablePath, request, effectiveSourcePath, sw, cancellationToken);
        }

        // 2. Bundled or system esbuild
        if (compilerInfo.IsReady && exeName == "esbuild" && compilerInfo.ExecutablePath is not null)
        {
            return await RunEsbuildAsync(compilerInfo.ExecutablePath, request, effectiveSourcePath, sw, cancellationToken);
        }

        // 3. System Node.js for direct JS/TS execution (or syntax check)
        if (compilerInfo.IsReady && exeName == "node" && compilerInfo.ExecutablePath is not null &&
            request.Language is LanguageId.JavaScript or LanguageId.TypeScript)
        {
            return await RunNodeAsync(compilerInfo.ExecutablePath, request, effectiveSourcePath, code, sw, cancellationToken);
        }

        // 4. Built-in .NET 10 fallback bundler & syntax checker (zero external tools required!)
        return await RunEmbeddedFallbackTranspileAsync(request, code, sw, cancellationToken);
    }

    private static CompilationResult ValidateJsonInProcess(string sourcePath, string code, Stopwatch sw)
    {
        try
        {
            using var _ = JsonDocument.Parse(code);
            return new CompilationResult(
                true,
                0,
                sourcePath,
                $"[zoon-web] JSON валиден ({Path.GetFileName(sourcePath)}, {sw.ElapsedMilliseconds} ms)",
                string.Empty,
                [],
                sw.Elapsed);
        }
        catch (JsonException ex)
        {
            var line = (int)(ex.LineNumber ?? 0) + 1;
            var col = (int)(ex.BytePositionInLine ?? 0) + 1;
            var diag = new DiagnosticItem(sourcePath, Math.Max(1, line), Math.Max(1, col), DiagnosticSeverity.Error, "JSON001", ex.Message, "Zoon Web");
            return new CompilationResult(false, 1, null, string.Empty, ex.Message, [diag], sw.Elapsed);
        }
    }

    private static async Task<CompilationResult> ValidateAndEmitMarkupOrStyleAsync(
        CompilationRequest request,
        string code,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var diags = ValidateBalancedBraces(request.SourcePath, code);
        var outFile = Path.Combine(request.OutputDirectory, Path.GetFileName(request.SourcePath));
        await File.WriteAllTextAsync(outFile, code, Encoding.UTF8, cancellationToken);

        var ok = diags.All(d => d.Severity != DiagnosticSeverity.Error);
        return new CompilationResult(
            ok,
            ok ? 0 : 1,
            ok ? outFile : null,
            ok ? $"[zoon-web] {request.Language} проверен и собран -> {outFile} ({sw.ElapsedMilliseconds} ms)" : string.Empty,
            ok ? string.Empty : string.Join('\n', diags.Select(d => $"{d.FilePath}:{d.Line}:{d.Column}: {d.Message}")),
            diags,
            sw.Elapsed);
    }

    private static async Task<CompilationResult> RunBunAsync(
        string bunPath,
        CompilationRequest request,
        string effectiveSourcePath,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var distDir = Path.Combine(request.OutputDirectory, "dist");
        Directory.CreateDirectory(distDir);

        var (exit, stdout, stderr) = await RunProcessAsync(
            bunPath,
            $"build \"{effectiveSourcePath}\" --outdir \"{distDir}\"",
            request.OutputDirectory,
            cancellationToken);

        var diags = CompilerDiagnosticParser.Parse($"{stdout}\n{stderr}", "Bun", request.SourcePath);
        if (exit != 0)
        {
            return new CompilationResult(false, exit, null, stdout, stderr, diags, sw.Elapsed);
        }

        if (request.RunAfterCompile && request.Language is LanguageId.JavaScript or LanguageId.TypeScript)
        {
            var (runExit, runOut, runErr) = await RunProcessAsync(bunPath, $"run \"{effectiveSourcePath}\"", request.OutputDirectory, cancellationToken);
            return new CompilationResult(runExit == 0, runExit, distDir, runOut, runErr, diags, sw.Elapsed);
        }

        return new CompilationResult(true, 0, distDir, stdout, stderr, diags, sw.Elapsed);
    }

    private static async Task<CompilationResult> RunEsbuildAsync(
        string esbuildPath,
        CompilationRequest request,
        string effectiveSourcePath,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var outFile = Path.Combine(request.OutputDirectory, Path.GetFileNameWithoutExtension(effectiveSourcePath) + ".bundle.js");
        var (exit, stdout, stderr) = await RunProcessAsync(
            esbuildPath,
            $"\"{effectiveSourcePath}\" --bundle --outfile=\"{outFile}\"",
            request.OutputDirectory,
            cancellationToken);

        var diags = CompilerDiagnosticParser.Parse($"{stdout}\n{stderr}", "esbuild", request.SourcePath);
        return new CompilationResult(exit == 0, exit, exit == 0 ? outFile : null, stdout, stderr, diags, sw.Elapsed);
    }

    private static async Task<CompilationResult> RunNodeAsync(
        string nodePath,
        CompilationRequest request,
        string effectiveSourcePath,
        string code,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var isTs = request.Language == LanguageId.TypeScript;
        var outFile = Path.Combine(request.OutputDirectory, Path.GetFileNameWithoutExtension(effectiveSourcePath) + ".mjs");

        if (request.RunAfterCompile)
        {
            // Node 22+ supports TypeScript directly via --experimental-strip-types; fallback to stripped JS
            var args = isTs ? $"--experimental-strip-types \"{effectiveSourcePath}\"" : $"\"{effectiveSourcePath}\"";
            var (exit, stdout, stderr) = await RunProcessAsync(nodePath, args, request.OutputDirectory, cancellationToken);

            if (exit != 0 && isTs && stderr.Contains("bad option", StringComparison.OrdinalIgnoreCase))
            {
                var stripped = StripSimpleTypeAnnotations(code);
                await File.WriteAllTextAsync(outFile, stripped, Encoding.UTF8, cancellationToken);
                (exit, stdout, stderr) = await RunProcessAsync(nodePath, $"\"{outFile}\"", request.OutputDirectory, cancellationToken);
            }

            var diags = CompilerDiagnosticParser.Parse($"{stdout}\n{stderr}", "Node.js", request.SourcePath);
            if (exit != 0 && diags.Count == 0 && !string.IsNullOrWhiteSpace(stderr))
            {
                diags = [new DiagnosticItem(request.SourcePath, 1, 1, DiagnosticSeverity.Error, "JS001", stderr.Split('\n')[0].Trim(), "Node.js")];
            }

            return new CompilationResult(exit == 0, exit, effectiveSourcePath, stdout, stderr, diags, sw.Elapsed);
        }

        var checkArgs = isTs ? $"--experimental-strip-types --check \"{effectiveSourcePath}\"" : $"--check \"{effectiveSourcePath}\"";
        var (chkExit, chkOut, chkErr) = await RunProcessAsync(nodePath, checkArgs, request.OutputDirectory, cancellationToken);

        if (chkExit != 0 && isTs && chkErr.Contains("bad option", StringComparison.OrdinalIgnoreCase))
        {
            var stripped = StripSimpleTypeAnnotations(code);
            await File.WriteAllTextAsync(outFile, stripped, Encoding.UTF8, cancellationToken);
            (chkExit, chkOut, chkErr) = await RunProcessAsync(nodePath, $"--check \"{outFile}\"", request.OutputDirectory, cancellationToken);
        }

        var chkDiags = CompilerDiagnosticParser.Parse($"{chkOut}\n{chkErr}", "Node.js", request.SourcePath);
        return new CompilationResult(
            chkExit == 0,
            chkExit,
            chkExit == 0 ? effectiveSourcePath : null,
            chkExit == 0 ? $"[node] syntax check OK: {Path.GetFileName(request.SourcePath)} ({sw.ElapsedMilliseconds} ms)" : chkOut,
            chkErr,
            chkDiags,
            sw.Elapsed);
    }

    private static async Task<CompilationResult> RunEmbeddedFallbackTranspileAsync(
        CompilationRequest request,
        string code,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var diags = ValidateBalancedBraces(request.SourcePath, code);
        var hasErrors = diags.Any(d => d.Severity == DiagnosticSeverity.Error);
        var stripped = StripSimpleTypeAnnotations(code);
        var outFile = Path.Combine(request.OutputDirectory, Path.GetFileNameWithoutExtension(request.SourcePath) + ".js");
        await File.WriteAllTextAsync(outFile, stripped, Encoding.UTF8, cancellationToken);

        return new CompilationResult(
            !hasErrors,
            hasErrors ? 1 : 0,
            !hasErrors ? outFile : null,
            !hasErrors ? $"[zoon-web] встроенная транспиляция завершена -> {outFile} ({sw.ElapsedMilliseconds} ms)" : string.Empty,
            hasErrors ? string.Join('\n', diags.Select(d => $"{d.FilePath}:{d.Line}:{d.Column}: {d.Message}")) : string.Empty,
            diags,
            sw.Elapsed);
    }

    private static string StripSimpleTypeAnnotations(string code) =>
        SimpleTypeAnnotationRegex().Replace(code, string.Empty);

    private static List<DiagnosticItem> ValidateBalancedBraces(string sourcePath, string code)
    {
        var diags = new List<DiagnosticItem>();
        var stack = new Stack<(char Ch, int Line, int Col)>();
        var line = 1;
        var col = 1;
        var inSingle = false;
        var inDouble = false;

        for (var i = 0; i < code.Length; i++)
        {
            var c = code[i];
            if (c == '\n') { line++; col = 1; continue; }
            if (inSingle) { if (c == '\\') { i++; col += 2; continue; } if (c == '\'') inSingle = false; col++; continue; }
            if (inDouble) { if (c == '\\') { i++; col += 2; continue; } if (c == '"') inDouble = false; col++; continue; }

            if (c == '\'') { inSingle = true; col++; continue; }
            if (c == '"') { inDouble = true; col++; continue; }

            if (c is '{' or '(' or '[')
            {
                stack.Push((c, line, col));
            }
            else if (c is '}' or ')' or ']')
            {
                var expectedOpen = c switch { '}' => '{', ')' => '(', _ => '[' };
                if (stack.Count == 0 || stack.Peek().Ch != expectedOpen)
                {
                    diags.Add(new DiagnosticItem(sourcePath, line, col, DiagnosticSeverity.Error, "WEB002", $"Неожиданная закрывающая скобка '{c}'", "Zoon Web"));
                }
                else
                {
                    stack.Pop();
                }
            }

            col++;
        }

        while (stack.Count > 0)
        {
            var (ch, l, c) = stack.Pop();
            diags.Add(new DiagnosticItem(sourcePath, l, c, DiagnosticSeverity.Error, "WEB001", $"Незакрытая скобка '{ch}'", "Zoon Web"));
        }

        return diags;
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
            return (1, string.Empty, ex.Message);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, stdout.ToString().TrimEnd(), stderr.ToString().TrimEnd());
    }
}

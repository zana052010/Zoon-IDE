using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zoon.Core.Toolchains;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Compilers.CSharp;

/// <summary>
/// Настоящий встроенный внутрипроцессный компилятор C# (.NET 10 / C# 14) на базе Microsoft.CodeAnalysis.CSharp (Roslyn).
/// Компилирует C#-код в реальную IL-сборку и выполняет её внутри изолированного выгружаемого AssemblyLoadContext
/// без необходимости установки внешнего dotnet SDK.
/// </summary>
public sealed class InProcessRoslynCompiler(ToolchainManager toolchainManager) : IEmbeddedCompiler
{
    private static readonly Lock ConsoleCaptureLock = new();

    private static readonly Lazy<IReadOnlyList<MetadataReference>> PlatformReferences = new(LoadPlatformReferences);

    public string Id => "zoon-csharp-roslyn";
    public string DisplayName => "Embedded Roslyn C# (.NET 10)";
    public IReadOnlyList<LanguageId> SupportedLanguages { get; } = [LanguageId.CSharp];

    public CompilerInfo Inspect() => toolchainManager.DiscoverCSharpCompiler();

    public async Task<CompilationResult> CompileAsync(CompilationRequest request, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var code = request.SourceCode;
        if (code is null)
        {
            if (!File.Exists(request.SourcePath))
            {
                return new CompilationResult(
                    false,
                    1,
                    null,
                    string.Empty,
                    $"Исходный файл не найден: {request.SourcePath}",
                    [new DiagnosticItem(request.SourcePath, 1, 1, Zoon.Sdk.Models.DiagnosticSeverity.Error, "CS2001", "Файл не найден", "Roslyn")],
                    sw.Elapsed);
            }

            code = await File.ReadAllTextAsync(request.SourcePath, Encoding.UTF8, cancellationToken);
        }

        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(code, parseOptions, path: request.SourcePath, cancellationToken: cancellationToken);

        var assemblyName = $"ZoonUser_{Path.GetFileNameWithoutExtension(request.SourcePath)}_{Guid.NewGuid():N}";
        var compilationOptions = new CSharpCompilationOptions(
            outputKind: OutputKind.ConsoleApplication,
            optimizationLevel: OptimizationLevel.Debug,
            nullableContextOptions: NullableContextOptions.Enable);

        var compilation = CSharpCompilation.Create(
            assemblyName,
            [syntaxTree],
            PlatformReferences.Value,
            compilationOptions);

        Directory.CreateDirectory(request.OutputDirectory);
        var artifactPath = Path.Combine(request.OutputDirectory, $"{Path.GetFileNameWithoutExtension(request.SourcePath)}.dll");

        using var peStream = new MemoryStream();
        var emitResult = compilation.Emit(peStream, cancellationToken: cancellationToken);

        // If building (not running) a library file without Main/top-level statements, retry as DLL
        if (!emitResult.Success && !request.RunAfterCompile &&
            emitResult.Diagnostics.Any(d => d.Id == "CS5001") &&
            emitResult.Diagnostics.All(d => d.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error || d.Id == "CS5001"))
        {
            peStream.SetLength(0);
            compilation = compilation.WithOptions(compilationOptions.WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
            emitResult = compilation.Emit(peStream, cancellationToken: cancellationToken);
        }

        var diagnostics = emitResult.Diagnostics
            .Where(d => d.Severity is Microsoft.CodeAnalysis.DiagnosticSeverity.Error or Microsoft.CodeAnalysis.DiagnosticSeverity.Warning)
            .Select(d => MapDiagnostic(d, request.SourcePath))
            .ToList();

        if (!emitResult.Success)
        {
            var errBuilder = new StringBuilder();
            foreach (var diag in diagnostics.Where(d => d.Severity == Zoon.Sdk.Models.DiagnosticSeverity.Error))
            {
                errBuilder.AppendLine($"{diag.FilePath}({diag.Line},{diag.Column}): error {diag.Code}: {diag.Message}");
            }

            return new CompilationResult(
                false,
                1,
                null,
                string.Empty,
                errBuilder.ToString().TrimEnd(),
                diagnostics,
                sw.Elapsed);
        }

        peStream.Position = 0;
        var assemblyBytes = peStream.ToArray();
        await File.WriteAllBytesAsync(artifactPath, assemblyBytes, cancellationToken);

        if (!request.RunAfterCompile)
        {
            return new CompilationResult(
                true,
                0,
                artifactPath,
                $"[roslyn] compiled {Path.GetFileName(request.SourcePath)} -> {artifactPath} ({sw.ElapsedMilliseconds} ms)",
                string.Empty,
                diagnostics,
                sw.Elapsed);
        }

        var (exitCode, stdout, stderr) = await ExecuteInCollectibleContextAsync(assemblyBytes, cancellationToken);
        return new CompilationResult(
            exitCode == 0,
            exitCode,
            artifactPath,
            stdout,
            stderr,
            diagnostics,
            sw.Elapsed);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> ExecuteInCollectibleContextAsync(
        byte[] assemblyBytes,
        CancellationToken cancellationToken)
    {
        return await Task.Run(() =>
        {
            var alc = new CollectibleUserAssemblyLoadContext();
            try
            {
                using var ms = new MemoryStream(assemblyBytes);
                var assembly = alc.LoadFromStream(ms);
                var entryPoint = assembly.EntryPoint;
                if (entryPoint is null)
                {
                    return (1, string.Empty, "[roslyn] точка входа Main не найдена в сборке.");
                }

                var outWriter = new StringWriter();
                var errWriter = new StringWriter();
                int exitCode = 0;

                lock (ConsoleCaptureLock)
                {
                    var prevOut = Console.Out;
                    var prevErr = Console.Error;
                    Console.SetOut(outWriter);
                    Console.SetError(errWriter);

                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var parameters = entryPoint.GetParameters().Length == 0
                            ? null
                            : new object?[] { Array.Empty<string>() };

                        var returnVal = entryPoint.Invoke(null, parameters);
                        if (returnVal is Task<int> taskInt)
                        {
                            exitCode = taskInt.GetAwaiter().GetResult();
                        }
                        else if (returnVal is Task task)
                        {
                            task.GetAwaiter().GetResult();
                        }
                        else if (returnVal is int code)
                        {
                            exitCode = code;
                        }
                    }
                    catch (TargetInvocationException tie) when (tie.InnerException is not null)
                    {
                        errWriter.WriteLine($"Unhandled {tie.InnerException.GetType().Name}: {tie.InnerException.Message}");
                        exitCode = 1;
                    }
                    catch (Exception ex)
                    {
                        errWriter.WriteLine($"Execution error: {ex.Message}");
                        exitCode = 1;
                    }
                    finally
                    {
                        Console.SetOut(prevOut);
                        Console.SetError(prevErr);
                    }
                }

                return (exitCode, outWriter.ToString().TrimEnd(), errWriter.ToString().TrimEnd());
            }
            finally
            {
                alc.Unload();
            }
        }, cancellationToken);
    }

    private static DiagnosticItem MapDiagnostic(Diagnostic d, string fallbackFile)
    {
        var span = d.Location.GetLineSpan();
        var file = string.IsNullOrWhiteSpace(span.Path) ? fallbackFile : span.Path;
        var line = span.StartLinePosition.Line + 1;
        var col = span.StartLinePosition.Character + 1;
        var severity = d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error
            ? Zoon.Sdk.Models.DiagnosticSeverity.Error
            : Zoon.Sdk.Models.DiagnosticSeverity.Warning;

        return new DiagnosticItem(file, Math.Max(1, line), Math.Max(1, col), severity, d.Id, d.GetMessage(), "Roslyn");
    }

    private static IReadOnlyList<MetadataReference> LoadPlatformReferences()
    {
        var refs = new List<MetadataReference>();
        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;

        if (!string.IsNullOrWhiteSpace(tpa))
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Microsoft.CSharp.dll", StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(path))
                    {
                        refs.Add(MetadataReference.CreateFromFile(path));
                    }
                }
            }
        }

        if (refs.Count == 0)
        {
            refs.Add(MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
            refs.Add(MetadataReference.CreateFromFile(typeof(Console).Assembly.Location));
            refs.Add(MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location));
        }

        return refs;
    }

    private sealed class CollectibleUserAssemblyLoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }
}

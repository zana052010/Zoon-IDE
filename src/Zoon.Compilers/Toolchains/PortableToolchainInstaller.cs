using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Zoon.Core.Toolchains;

namespace Zoon.Compilers.Toolchains;

public enum PortableToolchainPackage
{
    ZigCpp = 0,
    BunWeb = 1
}

public sealed record ToolchainPackageSpec(
    PortableToolchainPackage Package,
    string DisplayName,
    string SubFolder,
    string ExecutableName,
    string DownloadUrl,
    string ArchiveExtension);

/// <summary>
/// Установщик портативных автономных компиляторов (Zig CC для C/C++, Bun для Web)
/// в локальную папку toolchains/&lt;rid&gt;/ без прав администратора на Windows, Linux и macOS.
/// </summary>
public sealed class PortableToolchainInstaller(ToolchainManager toolchainManager)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public ToolchainPackageSpec GetPackageSpec(PortableToolchainPackage package)
    {
        var rid = toolchainManager.RuntimeIdentifier;
        var isWin = rid.StartsWith("win-", StringComparison.Ordinal);

        return package switch
        {
            PortableToolchainPackage.ZigCpp => BuildZigSpec(rid, isWin),
            PortableToolchainPackage.BunWeb => BuildBunSpec(rid, isWin),
            _ => throw new ArgumentOutOfRangeException(nameof(package))
        };
    }

    public async Task<string> InstallAsync(
        PortableToolchainPackage package,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var spec = GetPackageSpec(package);
        var targetRoot = Path.Combine(toolchainManager.UserToolchainsPath, spec.SubFolder);
        Directory.CreateDirectory(targetRoot);

        var tempArchive = Path.Combine(Path.GetTempPath(), $"zoon_{spec.SubFolder}_{Guid.NewGuid():N}{spec.ArchiveExtension}");
        try
        {
            progress?.Report($"[toolchain] загрузка {spec.DisplayName} ({toolchainManager.RuntimeIdentifier})...");
            using (var resp = await Http.GetAsync(spec.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                resp.EnsureSuccessStatusCode();
                await using var netStream = await resp.Content.ReadAsStreamAsync(cancellationToken);
                await using var fs = File.Create(tempArchive);
                await netStream.CopyToAsync(fs, cancellationToken);
            }

            progress?.Report($"[toolchain] распаковка в {targetRoot}...");
            await ExtractArchiveAsync(tempArchive, targetRoot, spec.ArchiveExtension, cancellationToken);

            // Flatten single top-level extracted directory if present
            var exePath = FindExecutableRecursive(targetRoot, spec.ExecutableName)
                ?? throw new FileNotFoundException($"Исполняемый файл '{spec.ExecutableName}' не найден после распаковки.");

            var flatTarget = Path.Combine(targetRoot, spec.ExecutableName);
            if (!exePath.Equals(flatTarget, StringComparison.OrdinalIgnoreCase))
            {
                var sourceDir = Path.GetDirectoryName(exePath)!;
                foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDir))
                {
                    var dest = Path.Combine(targetRoot, Path.GetFileName(entry));
                    if (File.Exists(entry) && !File.Exists(dest))
                    {
                        File.Move(entry, dest);
                    }
                    else if (Directory.Exists(entry) && !Directory.Exists(dest))
                    {
                        Directory.Move(entry, dest);
                    }
                }
                exePath = flatTarget;
            }

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                File.SetUnixFileMode(exePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            progress?.Report($"[toolchain] {spec.DisplayName} успешно установлен: {exePath}");
            return exePath;
        }
        finally
        {
            if (File.Exists(tempArchive))
            {
                try { File.Delete(tempArchive); } catch { }
            }
        }
    }

    private static ToolchainPackageSpec BuildZigSpec(string rid, bool isWin)
    {
        const string ver = "0.14.0";
        var (platform, ext) = rid switch
        {
            "win-x64" => ("windows-x86_64", ".zip"),
            "win-arm64" => ("windows-aarch64", ".zip"),
            "osx-arm64" => ("macos-aarch64", ".tar.xz"),
            "osx-x64" => ("macos-x86_64", ".tar.xz"),
            "linux-arm64" => ("linux-aarch64", ".tar.xz"),
            _ => ("linux-x86_64", ".tar.xz")
        };

        return new ToolchainPackageSpec(
            PortableToolchainPackage.ZigCpp,
            $"Zig CC/C++ {ver} (Portable Clang)",
            "zig",
            isWin ? "zig.exe" : "zig",
            $"https://ziglang.org/download/{ver}/zig-{platform}-{ver}{ext}",
            ext);
    }

    private static ToolchainPackageSpec BuildBunSpec(string rid, bool isWin)
    {
        var asset = rid switch
        {
            "win-x64" => "bun-windows-x64.zip",
            "win-arm64" => "bun-windows-aarch64.zip",
            "osx-arm64" => "bun-darwin-aarch64.zip",
            "osx-x64" => "bun-darwin-x64.zip",
            "linux-arm64" => "bun-linux-aarch64.zip",
            _ => "bun-linux-x64.zip"
        };

        return new ToolchainPackageSpec(
            PortableToolchainPackage.BunWeb,
            "Bun Portable (TS/JS/Web Compiler)",
            "bun",
            isWin ? "bun.exe" : "bun",
            $"https://github.com/oven-sh/bun/releases/latest/download/{asset}",
            ".zip");
    }

    private static async Task ExtractArchiveAsync(string archivePath, string destinationDir, string ext, CancellationToken ct)
    {
        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, destinationDir, overwriteFiles: true);
            return;
        }

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "tar",
            Arguments = $"-xf \"{archivePath}\" -C \"{destinationDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Не удалось запустить tar для распаковки архива.");

        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            throw new IOException($"tar завершился с кодом {proc.ExitCode}.");
        }
    }

    private static string? FindExecutableRecursive(string root, string exeName)
    {
        try
        {
            var safeOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 5
            };
            return Directory.EnumerateFiles(root, exeName, safeOpts).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }
}

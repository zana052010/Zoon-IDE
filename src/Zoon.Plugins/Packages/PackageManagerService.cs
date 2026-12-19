using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Zoon.Plugins.Packages;

public enum PackageEcosystem
{
    NuGet = 0,
    Npm = 1
}

public sealed record PackageReferenceItem(
    string Name,
    string Version,
    PackageEcosystem Ecosystem,
    string ManifestPath);

/// <summary>
/// Менеджер пакетов NuGet (.csproj / Directory.Packages.props) и npm (package.json) для Zoon IDE.
/// </summary>
public sealed class PackageManagerService
{
    private static readonly EnumerationOptions SafeRecursiveOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MaxRecursionDepth = 5,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    private static readonly EnumerationOptions SafeTopOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true
    };

    public IReadOnlyList<PackageReferenceItem> InspectWorkspacePackages(string? workspaceRoot)
    {
        var list = new List<PackageReferenceItem>();
        if (string.IsNullOrWhiteSpace(workspaceRoot) ||
            workspaceRoot.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(workspaceRoot))
        {
            return list;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(workspaceRoot);
        }
        catch
        {
            return list;
        }

        // Never recursively crawl OS root or raw $HOME unless $HOME itself directly contains a project manifest
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var pathRoot = Path.GetPathRoot(fullRoot);
        if (string.Equals(fullRoot, pathRoot, StringComparison.OrdinalIgnoreCase))
        {
            return list;
        }

        var useTopOnly = !string.IsNullOrWhiteSpace(homeDir) &&
                         string.Equals(
                             fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                             homeDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                             StringComparison.OrdinalIgnoreCase);

        // 1. NuGet packages from *.csproj and Directory.Packages.props
        var nugetFiles = new List<string>();
        try
        {
            var csprojEnum = Directory.EnumerateFiles(fullRoot, "*.csproj", useTopOnly ? SafeTopOptions : SafeRecursiveOptions);
            foreach (var path in csprojEnum)
            {
                if (path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                nugetFiles.Add(path);
                if (nugetFiles.Count >= 20)
                {
                    break;
                }
            }

            foreach (var props in Directory.EnumerateFiles(fullRoot, "Directory.Packages.props", SafeTopOptions))
            {
                nugetFiles.Add(props);
            }
        }
        catch
        {
            // Ignore inaccessible directories or transient FS errors
        }

        foreach (var file in nugetFiles)
        {
            try
            {
                var doc = XDocument.Load(file);
                foreach (var el in doc.Descendants().Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion"))
                {
                    var name = el.Attribute("Include")?.Value;
                    var ver = el.Attribute("Version")?.Value ?? el.Element("Version")?.Value ?? "central";
                    if (!string.IsNullOrWhiteSpace(name) && list.All(x => !(x.Name == name && x.Ecosystem == PackageEcosystem.NuGet)))
                    {
                        list.Add(new PackageReferenceItem(name, ver, PackageEcosystem.NuGet, file));
                    }
                }
            }
            catch
            {
                // Skip malformed XML
            }
        }

        // 2. npm packages from package.json
        var pkgJson = Path.Combine(workspaceRoot, "package.json");
        if (File.Exists(pkgJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pkgJson));
                foreach (var section in new[] { "dependencies", "devDependencies" })
                {
                    if (doc.RootElement.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in deps.EnumerateObject())
                        {
                            list.Add(new PackageReferenceItem(prop.Name, prop.Value.GetString() ?? "*", PackageEcosystem.Npm, pkgJson));
                        }
                    }
                }
            }
            catch
            {
                // Skip malformed JSON
            }
        }

        return list.OrderBy(p => p.Ecosystem).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<(bool Success, string Message)> AddPackageAsync(
        string workspaceRoot,
        PackageEcosystem ecosystem,
        string packageName,
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packageName))
        {
            return (false, "Укажите имя пакета.");
        }

        if (string.IsNullOrWhiteSpace(workspaceRoot) ||
            workspaceRoot.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(workspaceRoot))
        {
            return (false, "Сначала откройте папку проекта.");
        }

        if (ecosystem == PackageEcosystem.NuGet)
        {
            string? csproj = null;
            try
            {
                csproj = Directory.EnumerateFiles(workspaceRoot, "*.csproj", SafeRecursiveOptions).FirstOrDefault();
            }
            catch
            {
                // Ignore permission errors during enumeration
            }
            if (csproj is null)
            {
                return (false, "Файл .csproj не найден в корне проекта.");
            }

            var verArg = string.IsNullOrWhiteSpace(version) ? string.Empty : $" --version {version}";
            var (code, output) = await RunCliAsync("dotnet", $"add \"{csproj}\" package {packageName}{verArg}", workspaceRoot, cancellationToken);
            if (code == 0) return (true, $"NuGet пакет '{packageName}' установлен.");

            // Offline fallback: write directly to .csproj XML
            AddNuGetReferenceToCsproj(csproj, packageName, version ?? "*");
            return (true, $"NuGet ссылка '{packageName}' добавлена в {Path.GetFileName(csproj)} (офлайн-режим).");
        }

        var pkgJson = Path.Combine(workspaceRoot, "package.json");
        if (!File.Exists(pkgJson))
        {
            return (false, "Файл package.json не найден.");
        }

        var spec = string.IsNullOrWhiteSpace(version) ? packageName : $"{packageName}@{version}";
        var (npmCode, _) = await RunCliAsync("npm", $"install {spec}", workspaceRoot, cancellationToken);
        if (npmCode == 0) return (true, $"npm пакет '{packageName}' установлен.");

        AddNpmDependencyToJson(pkgJson, packageName, version ?? "latest");
        return (true, $"npm зависимость '{packageName}' добавлена в package.json.");
    }

    public bool RemovePackageFromManifest(PackageReferenceItem item)
    {
        if (!File.Exists(item.ManifestPath)) return false;

        if (item.Ecosystem == PackageEcosystem.NuGet)
        {
            var doc = XDocument.Load(item.ManifestPath);
            var targets = doc.Descendants()
                .Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion" &&
                            string.Equals(e.Attribute("Include")?.Value, item.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (targets.Count == 0) return false;
            foreach (var t in targets) t.Remove();
            doc.Save(item.ManifestPath);
            return true;
        }

        var root = JsonNode.Parse(File.ReadAllText(item.ManifestPath)) as JsonObject;
        if (root is null) return false;
        var removed = false;
        foreach (var sec in new[] { "dependencies", "devDependencies" })
        {
            if (root[sec] is JsonObject deps && deps.Remove(item.Name))
            {
                removed = true;
            }
        }
        if (removed)
        {
            File.WriteAllText(item.ManifestPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        return removed;
    }

    private static void AddNuGetReferenceToCsproj(string csprojPath, string packageName, string version)
    {
        var doc = XDocument.Load(csprojPath);
        var root = doc.Root!;
        var itemGroup = root.Elements("ItemGroup").FirstOrDefault(g => g.Elements("PackageReference").Any())
                        ?? new XElement("ItemGroup");
        if (itemGroup.Parent is null) root.Add(itemGroup);

        var existing = itemGroup.Elements("PackageReference")
            .FirstOrDefault(e => string.Equals(e.Attribute("Include")?.Value, packageName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.SetAttributeValue("Version", version);
        }
        else
        {
            itemGroup.Add(new XElement("PackageReference", new XAttribute("Include", packageName), new XAttribute("Version", version)));
        }

        doc.Save(csprojPath);
    }

    private static void AddNpmDependencyToJson(string pkgJsonPath, string packageName, string version)
    {
        var root = JsonNode.Parse(File.ReadAllText(pkgJsonPath)) as JsonObject ?? new JsonObject();
        var deps = root["dependencies"] as JsonObject ?? new JsonObject();
        deps[packageName] = version;
        root["dependencies"] = deps;
        File.WriteAllText(pkgJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<(int ExitCode, string Output)> RunCliAsync(string exe, string args, string cwd, CancellationToken ct)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (proc is null) return (1, string.Empty);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            await proc.WaitForExitAsync(cts.Token);
            var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            return (proc.ExitCode, stdout);
        }
        catch
        {
            return (1, string.Empty);
        }
    }
}

using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Plugins.Loader;

public sealed record LoadedPluginRecord(
    string Id,
    string Name,
    string Version,
    string Description,
    string SourcePath,
    bool IsBuiltIn,
    bool IsEnabled);

public sealed record CodeSnippetDefinition(
    string Prefix,
    string Language,
    string Description,
    string Body);

/// <summary>
/// Изолированный загрузчик C#-плагинов на базе выгружаемого AssemblyLoadContext + реестр декларативных JSON-сниппетов и тем.
/// </summary>
public sealed class PluginManager : IDisposable
{
    private readonly List<LoadedPluginEntry> _entries = [];
    private readonly List<CodeSnippetDefinition> _snippets = [];

    public string PluginsDirectory { get; }

    public IReadOnlyList<LoadedPluginRecord> Plugins => _entries
        .Select(e => new LoadedPluginRecord(e.Id, e.Name, e.Version, e.Description, e.SourcePath, e.IsBuiltIn, e.IsEnabled))
        .ToList();

    public IReadOnlyList<CodeSnippetDefinition> Snippets => _snippets;

    public PluginManager(string? customPluginsDir = null)
    {
        PluginsDirectory = customPluginsDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Zoon",
            "plugins");

        SeedBuiltInEntries();
    }

    public async Task<LoadedPluginRecord?> LoadPluginAssemblyAsync(
        string dllPath,
        IServiceProvider services,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(dllPath))
        {
            throw new FileNotFoundException("Файл плагина не найден.", dllPath);
        }

        var fullPath = Path.GetFullPath(dllPath);
        var alc = new CollectiblePluginLoadContext(fullPath);

        try
        {
            var assembly = alc.LoadFromAssemblyPath(fullPath);
            var pluginType = assembly.GetTypes()
                .FirstOrDefault(t => typeof(IZoonPlugin).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);

            if (pluginType is null)
            {
                alc.Unload();
                return null;
            }

            if (Activator.CreateInstance(pluginType) is not IZoonPlugin instance)
            {
                alc.Unload();
                return null;
            }

            await instance.InitializeAsync(services, cancellationToken);

            var entry = new LoadedPluginEntry(
                instance.Id,
                instance.Name,
                instance.Version,
                instance.Description,
                fullPath,
                IsBuiltIn: false,
                IsEnabled: true,
                LoadContext: alc);

            _entries.RemoveAll(e => e.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase));
            _entries.Add(entry);

            return new LoadedPluginRecord(entry.Id, entry.Name, entry.Version, entry.Description, entry.SourcePath, false, true);
        }
        catch
        {
            alc.Unload();
            throw;
        }
    }

    public bool UnloadPlugin(string pluginId)
    {
        var idx = _entries.FindIndex(e => e.Id.Equals(pluginId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 || _entries[idx].IsBuiltIn)
        {
            return false;
        }

        var entry = _entries[idx];
        _entries.RemoveAt(idx);
        entry.LoadContext?.Unload();
        return true;
    }

    public int LoadDeclarativeSnippetsFromFile(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return 0;

        var json = File.ReadAllText(jsonPath);
        var loaded = JsonSerializer.Deserialize<List<CodeSnippetDefinition>>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        if (loaded is null) return 0;

        var count = 0;
        foreach (var s in loaded)
        {
            if (string.IsNullOrWhiteSpace(s.Prefix) || string.IsNullOrWhiteSpace(s.Body)) continue;
            _snippets.RemoveAll(x => x.Prefix.Equals(s.Prefix, StringComparison.OrdinalIgnoreCase) &&
                                     x.Language.Equals(s.Language, StringComparison.OrdinalIgnoreCase));
            _snippets.Add(s);
            count++;
        }

        return count;
    }

    private static readonly EnumerationOptions SafePluginScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MaxRecursionDepth = 4,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    };

    public void EnsurePluginsDirectoryExists()
    {
        try
        {
            Directory.CreateDirectory(PluginsDirectory);
        }
        catch
        {
            // Ignore read-only environment errors
        }
    }

    public async Task ScanPluginsDirectoryAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(PluginsDirectory))
        {
            return;
        }

        List<string> dllFiles = [];
        try
        {
            dllFiles.AddRange(Directory.EnumerateFiles(PluginsDirectory, "*.dll", SafePluginScanOptions));
        }
        catch
        {
            // Ignore inaccessible plugin subfolders
        }

        foreach (var dll in dllFiles)
        {
            try
            {
                await LoadPluginAssemblyAsync(dll, services, cancellationToken);
            }
            catch
            {
                // Skip incompatible DLLs gracefully
            }
        }

        List<string> snippetFiles = [];
        try
        {
            snippetFiles.AddRange(Directory.EnumerateFiles(PluginsDirectory, "*.snippets.json", SafePluginScanOptions));
        }
        catch
        {
            // Ignore inaccessible snippet subfolders
        }

        foreach (var json in snippetFiles)
        {
            try
            {
                LoadDeclarativeSnippetsFromFile(json);
            }
            catch
            {
                // Skip invalid snippet packs gracefully
            }
        }
    }

    public string? TryExpandSnippet(string prefix, LanguageId language)
    {
        var langKey = language.ToString();
        var hit = _snippets.FirstOrDefault(s =>
            s.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase) &&
            (s.Language.Equals(langKey, StringComparison.OrdinalIgnoreCase) || s.Language == "*"));

        return hit?.Body;
    }

    private void SeedBuiltInEntries()
    {
        _entries.Add(new LoadedPluginEntry(
            "zoon.builtin.liquid-glass",
            "Liquid Glass Design Pack",
            "1.0.0",
            "Встроенная тема Dark Monochrome Liquid Glass и монохромные иконки",
            "built-in",
            IsBuiltIn: true,
            IsEnabled: true,
            LoadContext: null));

        _entries.Add(new LoadedPluginEntry(
            "zoon.builtin.web-emmet",
            "Zoon Web Studio & Emmet",
            "1.0.0",
            "Live Server (WebSocket), Emmet, Color Picker и .http REST-клиент",
            "built-in",
            IsBuiltIn: true,
            IsEnabled: true,
            LoadContext: null));

        _entries.Add(new LoadedPluginEntry(
            "zoon.builtin.polyglot-lsp",
            "Polyglot Roslyn + LSP Pack",
            "1.0.0",
            "Встроенный Roslyn C# 14, clangd C/C++ и Web IntelliSense",
            "built-in",
            IsBuiltIn: true,
            IsEnabled: true,
            LoadContext: null));

        _snippets.AddRange(
        [
            new CodeSnippetDefinition("cw", "CSharp", "Console.WriteLine", "Console.WriteLine(\"\");"),
            new CodeSnippetDefinition("prop", "CSharp", "Auto-property", "public string Name { get; set; } = string.Empty;"),
            new CodeSnippetDefinition("cppmain", "Cpp", "C++20 main entry", "#include <iostream>\n\nint main() {\n    std::cout << \"Hello Zoon\\n\";\n    return 0;\n}"),
            new CodeSnippetDefinition("rfc", "TypeScriptReact", "React Functional Component", "export function Component() {\n  return (\n    <section className=\"glass-card\">\n      \n    </section>\n  );\n}")
        ]);
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Where(e => !e.IsBuiltIn).ToList())
        {
            entry.LoadContext?.Unload();
        }
        _entries.Clear();
    }

    private sealed record LoadedPluginEntry(
        string Id,
        string Name,
        string Version,
        string Description,
        string SourcePath,
        bool IsBuiltIn,
        bool IsEnabled,
        CollectiblePluginLoadContext? LoadContext);

    private sealed class CollectiblePluginLoadContext(string pluginPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(pluginPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Share Zoon.Sdk / Zoon.Core host contracts with the main ALC
            if (assemblyName.Name is "Zoon.Sdk" or "Zoon.Core")
            {
                return null;
            }

            var resolved = _resolver.ResolveAssemblyToPath(assemblyName);
            return resolved is not null ? LoadFromAssemblyPath(resolved) : null;
        }
    }
}

using Zoon.Core.Events;
using Zoon.Core.Languages;
using Zoon.Sdk.Contracts;
using Zoon.Sdk.Models;

namespace Zoon.Core.Workspace;

public sealed class WorkspaceService(ProjectDetector detector, IEventBus eventBus)
{
    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", ".idea", "dist", "build", "__pycache__"
    };

    public WorkspaceAnalysis? CurrentAnalysis { get; private set; }
    public IReadOnlyList<WorkspaceNode> RootNodes { get; private set; } = [];
    public bool IsDemoWorkspace { get; private set; }
    public bool HasOpenWorkspace => CurrentAnalysis is not null;
    public bool HasRealWorkspace => CurrentAnalysis is not null && !IsDemoWorkspace;

    public void CloseWorkspace()
    {
        CurrentAnalysis = null;
        IsDemoWorkspace = false;
        RootNodes = [];
    }

    public WorkspaceAnalysis OpenDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var analysis = detector.AnalyzeDirectory(fullPath);
        CurrentAnalysis = analysis;
        IsDemoWorkspace = false;
        RootNodes = BuildDirectoryTree(fullPath, fullPath, 0, maxDepth: 4);

        eventBus.Publish(new WorkspaceOpenedEvent(fullPath, analysis.Name, analysis.PrimaryKind));
        return analysis;
    }

    public WorkspaceAnalysis LoadStarterWorkspace()
    {
        IsDemoWorkspace = true;

        var componentsDir = new WorkspaceNode
        {
            Name = "components",
            FullPath = "virtual://zoon/src/components",
            RelativePath = "src/components",
            IsDirectory = true
        };

        componentsDir.Children.Add(CreateVirtualFile(
            "ChatPanel.tsx",
            "src/components/ChatPanel.tsx",
            """
            import React, { useState } from 'react';
            import { GlassPanel, LiquidButton } from './LiquidGlass';

            export function ChatPanel() {
              const [prompt, setPrompt] = useState("");
              const [streaming, setStreaming] = useState(false);

              return (
                <GlassPanel className="ai-agent-island">
                  <LiquidButton onClick={() => setStreaming(true)}>
                    Ask AI
                  </LiquidButton>
                </GlassPanel>
              );
            }
            """));

        componentsDir.Children.Add(CreateVirtualFile(
            "CodeView.tsx",
            "src/components/CodeView.tsx",
            """
            import React from 'react';

            interface CodeViewProps {
              code: string;
              language: 'csharp' | 'cpp' | 'c' | 'typescript';
            }

            export const CodeView: React.FC<CodeViewProps> = ({ code, language }) => {
              return (
                <section className="zoon-code-viewport" data-lang={language}>
                  <pre>{code}</pre>
                </section>
              );
            };
            """));

        var srcDir = new WorkspaceNode
        {
            Name = "src",
            FullPath = "virtual://zoon/src",
            RelativePath = "src",
            IsDirectory = true
        };

        srcDir.Children.Add(componentsDir);
        srcDir.Children.Add(CreateVirtualFile(
            "App.tsx",
            "src/App.tsx",
            """
            import React, { useState, useEffect } from 'react';
            import { GlassPanel, LiquidButton } from './components';

            export function App() {
              const [loading, setLoading] = useState(false);
              const [prompt, setPrompt] = useState("");

              const handleAskAI = async (query: string) => {
                setLoading(true);
                try {
                  const res = await agent.generate({
                    prompt: query,
                    context: "liquid-glass-editor",
                    temperature: 0.2
                  });
                  updateUI(res);
                } catch (err) {
                  console.error("Agent error:", err);
                } finally {
                  setLoading(false);
                }
              };

              return (
                <GlassPanel className="main-viewport">
                  <CodeCanvas code={currentCode} />
                  <Terminal status="active" />
                </GlassPanel>
              );
            }
            """));

        srcDir.Children.Add(CreateVirtualFile(
            "theme.css",
            "src/theme.css",
            """
            /* Zoon Dark Monochrome Liquid Glass Tokens */
            :root {
              --zoon-bg-obsidian: #0a0a0a;
              --zoon-glass-tint: rgba(24, 24, 24, 0.62);
              --zoon-glass-rim: rgba(255, 255, 255, 0.22);
              --zoon-liquid-refraction: 1.42;
            }

            .liquid-pill {
              border-radius: 18px;
              backdrop-filter: blur(24px) saturate(140%);
              border: 1px solid var(--zoon-glass-rim);
            }
            """));

        srcDir.Children.Add(CreateVirtualFile(
            "agent.ts",
            "src/agent.ts",
            """
            export interface AgentRequest {
              prompt: string;
              context: string;
              temperature?: number;
            }

            export async function* streamAgentTokens(req: AgentRequest) {
              const chunks = ["Analyzing ", req.context, " → ready."];
              for (const token of chunks) {
                yield token;
              }
            }
            """));

        var nativeDir = new WorkspaceNode
        {
            Name = "native",
            FullPath = "virtual://zoon/native",
            RelativePath = "native",
            IsDirectory = true
        };

        nativeDir.Children.Add(CreateVirtualFile(
            "Program.cs",
            "native/Program.cs",
            """
            using System;

            namespace Zoon.Sample;

            public static class Program
            {
                public static void Main(string[] args)
                {
                    Console.WriteLine("Zoon IDE (.NET 10 + Roslyn ready)");
                }
            }
            """));

        nativeDir.Children.Add(CreateVirtualFile(
            "engine.cpp",
            "native/engine.cpp",
            """
            #include <iostream>
            #include <vector>

            int main() {
                std::vector<const char*> stacks = {"C#", "C++", "C", "Full Web"};
                for (const auto* s : stacks) {
                    std::cout << "[Zoon] Loaded language: " << s << '\n';
                }
                return 0;
            }
            """));

        var packageJson = CreateVirtualFile(
            "package.json",
            "package.json",
            """
            {
              "name": "zoon-liquid-workspace",
              "version": "1.0.0",
              "scripts": {
                "dev": "vite --port 5173",
                "build": "tsc && vite build"
              }
            }
            """);

        var tsconfigJson = CreateVirtualFile(
            "tsconfig.json",
            "tsconfig.json",
            """
            {
              "compilerOptions": {
                "target": "ES2023",
                "jsx": "react-jsx",
                "strict": true
              }
            }
            """);

        RootNodes = [srcDir, nativeDir, packageJson, tsconfigJson];

        var profiles = new List<RunProfile>
        {
            new("web-dev", "npm run dev", ProjectKind.WebNode, "npm", "run dev", Environment.CurrentDirectory, "Запуск Web Dev Server"),
            new("dotnet-build", "dotnet build", ProjectKind.DotNetCSharp, "dotnet", "build", Environment.CurrentDirectory, "Сборка .NET 10 / C#"),
            new("cpp-clang", "g++ engine.cpp", ProjectKind.CSingleFile, "g++", "native/engine.cpp -O2 -o engine", Environment.CurrentDirectory, "Компиляция C++")
        };

        CurrentAnalysis = new WorkspaceAnalysis(
            "virtual://zoon",
            "Zoon Workspace",
            ProjectKind.MultiStack,
            [ProjectKind.WebNode, ProjectKind.DotNetCSharp, ProjectKind.CppCMake],
            profiles,
            "main");

        eventBus.Publish(new WorkspaceOpenedEvent("virtual://zoon", "Zoon Workspace", ProjectKind.MultiStack));
        return CurrentAnalysis;
    }

    public IEnumerable<WorkspaceNode> EnumerateAllFiles()
    {
        return FlattenFiles(RootNodes);
    }

    public WorkspaceNode CreateFile(string? parentRelativePath, string fileName, string initialContent = "")
    {
        var sanitized = ValidateEntryName(fileName);
        var rel = string.IsNullOrWhiteSpace(parentRelativePath)
            ? sanitized
            : $"{parentRelativePath.Trim('/')}/{sanitized}";

        if (IsDemoWorkspace)
        {
            var created = CreateVirtualFile(sanitized, rel, initialContent);
            InsertVirtualNode(parentRelativePath, created);
            return created;
        }

        var root = CurrentAnalysis?.RootPath ?? throw new InvalidOperationException("No workspace directory is open.");
        var parentDir = string.IsNullOrWhiteSpace(parentRelativePath)
            ? root
            : Path.Combine(root, parentRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(parentDir);

        var fullPath = Path.Combine(parentDir, sanitized);
        if (File.Exists(fullPath))
        {
            throw new IOException($"Файл '{sanitized}' уже существует.");
        }

        File.WriteAllText(fullPath, initialContent);
        RefreshRealDirectoryTree();
        return FindNodeByFullPath(fullPath) ?? new WorkspaceNode
        {
            Name = sanitized,
            FullPath = fullPath,
            RelativePath = rel,
            IsDirectory = false,
            Language = FileLanguageClassifier.Classify(sanitized)
        };
    }

    public WorkspaceNode CreateFolder(string? parentRelativePath, string folderName)
    {
        var sanitized = ValidateEntryName(folderName);
        var rel = string.IsNullOrWhiteSpace(parentRelativePath)
            ? sanitized
            : $"{parentRelativePath.Trim('/')}/{sanitized}";

        if (IsDemoWorkspace)
        {
            var created = new WorkspaceNode
            {
                Name = sanitized,
                FullPath = $"virtual://zoon/{rel}",
                RelativePath = rel,
                IsDirectory = true
            };
            InsertVirtualNode(parentRelativePath, created);
            return created;
        }

        var root = CurrentAnalysis?.RootPath ?? throw new InvalidOperationException("No workspace directory is open.");
        var parentDir = string.IsNullOrWhiteSpace(parentRelativePath)
            ? root
            : Path.Combine(root, parentRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var fullPath = Path.Combine(parentDir, sanitized);
        if (Directory.Exists(fullPath))
        {
            throw new IOException($"Папка '{sanitized}' уже существует.");
        }

        Directory.CreateDirectory(fullPath);
        RefreshRealDirectoryTree();
        return FindNodeByFullPath(fullPath) ?? new WorkspaceNode
        {
            Name = sanitized,
            FullPath = fullPath,
            RelativePath = rel,
            IsDirectory = true
        };
    }

    public WorkspaceNode RenameNode(WorkspaceNode node, string newName)
    {
        ArgumentNullException.ThrowIfNull(node);
        var sanitized = ValidateEntryName(newName);

        var parentRel = GetParentRelativePath(node.RelativePath);
        var newRel = string.IsNullOrWhiteSpace(parentRel) ? sanitized : $"{parentRel}/{sanitized}";

        if (IsDemoWorkspace)
        {
            var oldRelPrefix = node.RelativePath;
            node.Name = sanitized;
            node.RelativePath = newRel;
            node.FullPath = $"virtual://zoon/{newRel}";
            if (!node.IsDirectory)
            {
                node.Language = FileLanguageClassifier.Classify(sanitized);
            }
            else
            {
                UpdateVirtualChildrenPaths(node, oldRelPrefix, newRel);
            }
            return node;
        }

        var parentDir = Path.GetDirectoryName(node.FullPath)
            ?? throw new InvalidOperationException("Cannot determine parent directory.");
        var targetPath = Path.Combine(parentDir, sanitized);

        if (node.IsDirectory)
        {
            Directory.Move(node.FullPath, targetPath);
        }
        else
        {
            File.Move(node.FullPath, targetPath);
        }

        RefreshRealDirectoryTree();
        return FindNodeByFullPath(targetPath) ?? new WorkspaceNode
        {
            Name = sanitized,
            FullPath = targetPath,
            RelativePath = newRel,
            IsDirectory = node.IsDirectory,
            Language = node.IsDirectory ? null : FileLanguageClassifier.Classify(sanitized)
        };
    }

    public void DeleteNode(WorkspaceNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (IsDemoWorkspace)
        {
            var mutableRoots = RootNodes.ToList();
            if (RemoveVirtualNode(mutableRoots, node.FullPath))
            {
                RootNodes = mutableRoots;
            }
            return;
        }

        if (node.IsDirectory)
        {
            if (Directory.Exists(node.FullPath))
            {
                Directory.Delete(node.FullPath, recursive: true);
            }
        }
        else if (File.Exists(node.FullPath))
        {
            File.Delete(node.FullPath);
        }

        RefreshRealDirectoryTree();
    }

    public void RefreshTree()
    {
        RefreshRealDirectoryTree();
    }

    public WorkspaceNode? FindNodeByRelativePath(string relativePath) =>
        FindNodeByRelativePath(RootNodes, relativePath);

    public WorkspaceNode UpsertVirtualFile(string relativePath, string content)
    {
        var normalized = relativePath.Replace('\\', '/').Trim('/');
        var existing = FindNodeByRelativePath(RootNodes, normalized);
        if (existing is not null && !existing.IsDirectory)
        {
            existing.VirtualContent = content;
            return existing;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new ArgumentException("Путь к файлу не может быть пустым.", nameof(relativePath));
        }

        string? parentRel = null;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var nextRel = parentRel is null ? segments[i] : $"{parentRel}/{segments[i]}";
            if (FindNodeByRelativePath(RootNodes, nextRel) is null)
            {
                CreateFolder(parentRel, segments[i]);
            }
            parentRel = nextRel;
        }

        return CreateFile(parentRel, segments[^1], content);
    }

    private void RefreshRealDirectoryTree()
    {
        if (CurrentAnalysis is null || IsDemoWorkspace)
        {
            return;
        }

        RootNodes = BuildDirectoryTree(CurrentAnalysis.RootPath, CurrentAnalysis.RootPath, 0, maxDepth: 4);
    }

    private void InsertVirtualNode(string? parentRelativePath, WorkspaceNode created)
    {
        if (string.IsNullOrWhiteSpace(parentRelativePath))
        {
            var roots = RootNodes.ToList();
            if (roots.Any(n => n.Name.Equals(created.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new IOException($"Элемент '{created.Name}' уже существует.");
            }
            roots.Add(created);
            SortNodes(roots);
            RootNodes = roots;
            return;
        }

        var parent = FindNodeByRelativePath(RootNodes, parentRelativePath);
        if (parent is null || !parent.IsDirectory)
        {
            throw new DirectoryNotFoundException($"Папка '{parentRelativePath}' не найдена.");
        }

        if (parent.Children.Any(n => n.Name.Equals(created.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new IOException($"Элемент '{created.Name}' уже существует.");
        }

        parent.Children.Add(created);
        SortNodes(parent.Children);
    }

    private static void SortNodes(List<WorkspaceNode> list)
    {
        list.Sort((a, b) =>
        {
            var dirCmp = b.IsDirectory.CompareTo(a.IsDirectory);
            return dirCmp != 0 ? dirCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
    }

    private static bool RemoveVirtualNode(List<WorkspaceNode> nodes, string fullPath)
    {
        var idx = nodes.FindIndex(n => n.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            nodes.RemoveAt(idx);
            return true;
        }

        foreach (var node in nodes.Where(n => n.IsDirectory))
        {
            if (RemoveVirtualNode(node.Children, fullPath))
            {
                return true;
            }
        }

        return false;
    }

    private static void UpdateVirtualChildrenPaths(WorkspaceNode dir, string oldPrefix, string newPrefix)
    {
        foreach (var child in dir.Children)
        {
            if (child.RelativePath.StartsWith(oldPrefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                child.RelativePath = newPrefix + child.RelativePath[oldPrefix.Length..];
                child.FullPath = $"virtual://zoon/{child.RelativePath}";
            }

            if (child.IsDirectory)
            {
                UpdateVirtualChildrenPaths(child, oldPrefix, newPrefix);
            }
        }
    }

    private WorkspaceNode? FindNodeByFullPath(string fullPath) => FindNodeByFullPath(RootNodes, fullPath);

    private static WorkspaceNode? FindNodeByFullPath(IEnumerable<WorkspaceNode> nodes, string fullPath)
    {
        foreach (var node in nodes)
        {
            if (node.FullPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            if (node.IsDirectory)
            {
                var found = FindNodeByFullPath(node.Children, fullPath);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static WorkspaceNode? FindNodeByRelativePath(IEnumerable<WorkspaceNode> nodes, string relativePath)
    {
        var target = relativePath.Trim('/');
        foreach (var node in nodes)
        {
            if (node.RelativePath.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            if (node.IsDirectory)
            {
                var found = FindNodeByRelativePath(node.Children, target);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static string GetParentRelativePath(string relativePath)
    {
        var trimmed = relativePath.Trim('/');
        var lastSlash = trimmed.LastIndexOf('/');
        return lastSlash > 0 ? trimmed[..lastSlash] : string.Empty;
    }

    private static string ValidateEntryName(string name)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Contains('/') ||
            trimmed.Contains('\\') ||
            trimmed is "." or "..")
        {
            throw new ArgumentException("Недопустимое имя файла или папки.", nameof(name));
        }

        return trimmed;
    }

    private static IEnumerable<WorkspaceNode> FlattenFiles(IEnumerable<WorkspaceNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.IsDirectory)
            {
                foreach (var child in FlattenFiles(node.Children))
                {
                    yield return child;
                }
            }
            else
            {
                yield return node;
            }
        }
    }

    private static WorkspaceNode CreateVirtualFile(string name, string relativePath, string content)
    {
        return new WorkspaceNode
        {
            Name = name,
            FullPath = $"virtual://zoon/{relativePath}",
            RelativePath = relativePath,
            IsDirectory = false,
            Language = FileLanguageClassifier.Classify(name),
            VirtualContent = content
        };
    }

    private static readonly EnumerationOptions SafeDirEnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private static List<WorkspaceNode> BuildDirectoryTree(string rootPath, string currentPath, int depth, int maxDepth)
    {
        var nodes = new List<WorkspaceNode>();
        if (depth > maxDepth)
        {
            return nodes;
        }

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(currentPath, "*", SafeDirEnumOptions)
                         .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || IgnoredDirectories.Contains(name))
                {
                    continue;
                }

                var node = new WorkspaceNode
                {
                    Name = name,
                    FullPath = dir,
                    RelativePath = Path.GetRelativePath(rootPath, dir).Replace('\\', '/'),
                    IsDirectory = true
                };

                node.Children.AddRange(BuildDirectoryTree(rootPath, dir, depth + 1, maxDepth));
                nodes.Add(node);
            }

            foreach (var file in Directory.EnumerateFiles(currentPath, "*", SafeDirEnumOptions)
                         .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                nodes.Add(new WorkspaceNode
                {
                    Name = name,
                    FullPath = file,
                    RelativePath = Path.GetRelativePath(rootPath, file).Replace('\\', '/'),
                    IsDirectory = false,
                    Language = FileLanguageClassifier.Classify(name)
                });
            }
        }
        catch
        {
            // Ignore permission-restricted directories
        }

        return nodes;
    }
}

using Zoon.Core.Languages;
using Zoon.Sdk.Models;

namespace Zoon.Core.Workspace;

public sealed class WorkspaceNode
{
    public required string Name { get; set; }
    public required string FullPath { get; set; }
    public required string RelativePath { get; set; }
    public required bool IsDirectory { get; init; }
    public LanguageDescriptor? Language { get; set; }
    public string? VirtualContent { get; set; }
    public List<WorkspaceNode> Children { get; } = [];
}

public sealed record WorkspaceAnalysis(
    string RootPath,
    string Name,
    ProjectKind PrimaryKind,
    IReadOnlyList<ProjectKind> DetectedStacks,
    IReadOnlyList<RunProfile> RunProfiles,
    string GitBranch);

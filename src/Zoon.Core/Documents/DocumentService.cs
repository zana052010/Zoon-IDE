using System.Text;
using Zoon.Core.Events;
using Zoon.Core.Languages;
using Zoon.Core.Workspace;
using Zoon.Sdk.Contracts;

namespace Zoon.Core.Documents;

public sealed class OpenDocument
{
    public required string Id { get; init; }
    public required string FileName { get; set; }
    public required string FullPath { get; set; }
    public required string RelativePath { get; set; }
    public required LanguageDescriptor Language { get; set; }
    public required bool IsVirtual { get; set; }
    public bool IsUntitled => FullPath.StartsWith("virtual://untitled/", StringComparison.OrdinalIgnoreCase);
    public string OriginalContent { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool IsDirty { get; set; }

    public IReadOnlyList<string> BreadcrumbSegments =>
        RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
}

public sealed class DocumentService(IEventBus eventBus)
{
    private readonly List<OpenDocument> _documents = [];
    private int _untitledCounter = 1;

    public IReadOnlyList<OpenDocument> OpenDocuments => _documents;
    public OpenDocument? ActiveDocument { get; private set; }

    public OpenDocument CreateUntitled(string? requestedFileName = null, string initialContent = "")
    {
        var name = string.IsNullOrWhiteSpace(requestedFileName)
            ? $"Untitled-{_untitledCounter++}.cs"
            : Path.GetFileName(requestedFileName.Trim());
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"Untitled-{_untitledCounter++}.cs";
        }

        var id = Guid.NewGuid().ToString("N");
        var language = Path.HasExtension(name)
            ? FileLanguageClassifier.Classify(name)
            : FileLanguageClassifier.Classify($"{name}.cs");

        var doc = new OpenDocument
        {
            Id = id,
            FileName = name,
            FullPath = $"virtual://untitled/{id[..8]}/{name}",
            RelativePath = name,
            Language = language,
            IsVirtual = true,
            OriginalContent = initialContent,
            Content = initialContent,
            IsDirty = !string.IsNullOrEmpty(initialContent)
        };

        _documents.Add(doc);
        eventBus.Publish(new DocumentOpenedEvent(doc.Id, doc.FullPath));
        SetActive(doc);
        return doc;
    }

    public async Task<OpenDocument> OpenFileFromDiskAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        var node = new WorkspaceNode
        {
            Name = Path.GetFileName(fullPath),
            FullPath = fullPath,
            RelativePath = Path.GetFileName(fullPath),
            IsDirectory = false,
            Language = FileLanguageClassifier.Classify(fullPath)
        };
        return await OpenAsync(node, cancellationToken);
    }

    public async Task SaveAsAsync(OpenDocument doc, string targetFullPath, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(targetFullPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllTextAsync(fullPath, doc.Content, Encoding.UTF8, cancellationToken);
        doc.FullPath = fullPath;
        doc.FileName = Path.GetFileName(fullPath);
        doc.RelativePath = doc.FileName;
        doc.Language = FileLanguageClassifier.Classify(doc.FileName);
        doc.IsVirtual = false;
        doc.OriginalContent = doc.Content;
        doc.IsDirty = false;
        eventBus.Publish(new DocumentSavedEvent(doc.Id, doc.FullPath));
    }

    public async Task<OpenDocument> OpenAsync(WorkspaceNode node, CancellationToken cancellationToken = default)
    {
        var existing = _documents.FirstOrDefault(d => d.FullPath.Equals(node.FullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SetActive(existing);
            return existing;
        }

        var isVirtual = node.FullPath.StartsWith("virtual://", StringComparison.OrdinalIgnoreCase);
        var content = isVirtual
            ? node.VirtualContent ?? string.Empty
            : await File.ReadAllTextAsync(node.FullPath, Encoding.UTF8, cancellationToken);

        var doc = new OpenDocument
        {
            Id = Guid.NewGuid().ToString("N"),
            FileName = node.Name,
            FullPath = node.FullPath,
            RelativePath = node.RelativePath,
            Language = node.Language ?? FileLanguageClassifier.Classify(node.Name),
            IsVirtual = isVirtual,
            OriginalContent = content,
            Content = content,
            IsDirty = false
        };

        _documents.Add(doc);
        eventBus.Publish(new DocumentOpenedEvent(doc.Id, doc.FullPath));
        SetActive(doc);
        return doc;
    }

    public void UpdateContent(OpenDocument doc, string newContent)
    {
        if (string.Equals(doc.Content, newContent, StringComparison.Ordinal))
        {
            return;
        }

        doc.Content = newContent;
        doc.IsDirty = true;
    }

    public async Task<bool> SaveAsync(OpenDocument doc, CancellationToken cancellationToken = default)
    {
        if (doc.IsVirtual)
        {
            doc.OriginalContent = doc.Content;
            doc.IsDirty = false;
            eventBus.Publish(new DocumentSavedEvent(doc.Id, doc.FullPath));
            return true;
        }

        await File.WriteAllTextAsync(doc.FullPath, doc.Content, Encoding.UTF8, cancellationToken);
        doc.OriginalContent = doc.Content;
        doc.IsDirty = false;
        eventBus.Publish(new DocumentSavedEvent(doc.Id, doc.FullPath));
        return true;
    }

    public async Task<int> SaveAllAsync(CancellationToken cancellationToken = default)
    {
        var saved = 0;
        foreach (var doc in _documents.Where(d => d.IsDirty).ToList())
        {
            if (await SaveAsync(doc, cancellationToken))
            {
                saved++;
            }
        }

        return saved;
    }

    public void UpdateDocumentPath(string oldFullPath, WorkspaceNode updatedNode)
    {
        var doc = _documents.FirstOrDefault(d => d.FullPath.Equals(oldFullPath, StringComparison.OrdinalIgnoreCase));
        if (doc is null)
        {
            return;
        }

        doc.FileName = updatedNode.Name;
        doc.FullPath = updatedNode.FullPath;
        doc.RelativePath = updatedNode.RelativePath;
        doc.Language = updatedNode.Language ?? FileLanguageClassifier.Classify(updatedNode.Name);
    }

    public void CloseByPathPrefix(string fullPathPrefix)
    {
        var matches = _documents
            .Where(d => d.FullPath.Equals(fullPathPrefix, StringComparison.OrdinalIgnoreCase) ||
                        d.FullPath.StartsWith(fullPathPrefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                        d.FullPath.StartsWith(fullPathPrefix + "/", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var doc in matches)
        {
            Close(doc);
        }
    }

    public void SetActive(OpenDocument? doc)
    {
        if (ReferenceEquals(ActiveDocument, doc))
        {
            return;
        }

        ActiveDocument = doc;
        eventBus.Publish(new ActiveDocumentChangedEvent(doc?.Id, doc?.FullPath));
    }

    public void Close(OpenDocument doc)
    {
        var index = _documents.IndexOf(doc);
        if (index < 0)
        {
            return;
        }

        _documents.RemoveAt(index);
        if (ReferenceEquals(ActiveDocument, doc))
        {
            var next = _documents.Count == 0
                ? null
                : _documents[Math.Clamp(index - 1, 0, _documents.Count - 1)];
            SetActive(next);
        }
    }

    public void ClearAll()
    {
        _documents.Clear();
        SetActive(null);
    }
}

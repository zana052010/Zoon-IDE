using Zoon.Sdk.Models;

namespace Zoon.Core.Events;

public sealed record WorkspaceOpenedEvent(string RootPath, string Name, ProjectKind ProjectKind);

public sealed record DocumentOpenedEvent(string DocumentId, string FilePath);

public sealed record DocumentSavedEvent(string DocumentId, string FilePath);

public sealed record ActiveDocumentChangedEvent(string? DocumentId, string? FilePath);

public sealed record DiagnosticsUpdatedEvent(IReadOnlyList<DiagnosticItem> Diagnostics);

public sealed record StatusMessageEvent(string Message, bool IsError = false);

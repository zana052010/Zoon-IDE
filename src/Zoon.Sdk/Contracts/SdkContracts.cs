using Zoon.Sdk.Models;

namespace Zoon.Sdk.Contracts;

public interface IEventBus
{
    IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : class;
    void Publish<TEvent>(TEvent message) where TEvent : class;
}

public interface IZoonPlugin
{
    string Id { get; }
    string Name { get; }
    string Version { get; }
    string Description { get; }
    Task InitializeAsync(IServiceProvider services, CancellationToken cancellationToken = default);
}

public interface IAiProvider
{
    string Name { get; }
    bool IsConnected { get; }
    IAsyncEnumerable<string> StreamCompletionAsync(
        IReadOnlyList<AiChatMessage> history,
        string? activeFileName,
        string? activeFileContent,
        CancellationToken cancellationToken = default);
}

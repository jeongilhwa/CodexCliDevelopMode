namespace CodexDesk.Services;

/// <summary>A selectable agent registration, including its isolated conversation state and supported app integrations.</summary>
public interface IChatProvider
{
    string Id { get; }
    string DisplayName { get; }
    string DefaultCommandPath { get; }
    bool UsesCodexCliPath { get; }
    bool SupportsAppTools { get; }
    bool SupportsCodexCliResume { get; }
    IChatBackend Chat { get; }
    CodexChatSessionState State { get; }
}

/// <inheritdoc cref="IChatProvider"/>
public sealed record ChatProvider(string Id, string DisplayName, string DefaultCommandPath,
    bool UsesCodexCliPath, bool SupportsAppTools, bool SupportsCodexCliResume,
    IChatBackend Chat, CodexChatSessionState State) : IChatProvider;

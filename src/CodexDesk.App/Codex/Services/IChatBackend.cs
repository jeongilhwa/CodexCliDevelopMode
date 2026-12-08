using CodexDesk.Models;

namespace CodexDesk.Services;

/// <summary>Conversation operations and events consumed by the chat UI, independent of the agent transport.</summary>
public interface IChatBackend
{
    /// <summary>Reports unfinished work, including turns in closed tabs.</summary>
    bool HasActiveTurns { get; }
    /// <summary>Reports transcript, progress and permission updates for a conversation.</summary>
    event EventHandler<CodexAppServerChatEvent>? EventReceived;
    /// <summary>Starts a turn and returns its conversation identifier.</summary>
    Task<string> StartTurnAsync(CodexChatRequest request, CancellationToken cancellationToken = default);
    /// <summary>Interrupts the active turn in one conversation.</summary>
    Task InterruptAsync(string threadId, CancellationToken cancellationToken = default);
    /// <summary>Answers a pending permission request.</summary>
    Task ResolveApprovalAsync(string approvalId, string decision, CancellationToken cancellationToken = default);
    /// <summary>Lists one page of stored conversations.</summary>
    Task<CodexHistoryPage> ListHistoryAsync(CodexChatRequest settings, string? cursor = null, CancellationToken cancellationToken = default);
    /// <summary>Reads a stored transcript without sending a prompt.</summary>
    Task<IReadOnlyList<ChatMessage>> ReadHistoryAsync(CodexChatRequest settings, string threadId, CancellationToken cancellationToken = default);
    /// <summary>Releases an idle connection and its writer locks. The backend can connect again on its next request.</summary>
    Task DisconnectAsync();
}

namespace CodexDesk.Models;

public sealed record CodexHistoryThread(string Id, string Title, DateTimeOffset UpdatedAt);

public sealed record CodexHistoryPage(IReadOnlyList<CodexHistoryThread> Threads, string? NextCursor);

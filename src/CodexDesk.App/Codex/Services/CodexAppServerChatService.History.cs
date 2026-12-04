using System.Text.Json;
using CodexDesk.Models;

namespace CodexDesk.Services;

public sealed partial class CodexAppServerChatService
{
    public async Task<CodexHistoryPage> ListHistoryAsync(
        CodexChatRequest settings, string? cursor = null, CancellationToken cancellationToken = default)
    {
        await EnsureHistoryConnectionAsync(settings, cancellationToken).ConfigureAwait(false);
        var page = await _client.ListThreadsAsync(settings.WorkspacePath, cursor, cancellationToken).ConfigureAwait(false);
        var summaries = new List<CodexHistoryThread>();
        foreach (var thread in page.GetProperty("data").EnumerateArray())
        {
            var id = thread.GetProperty("id").GetString()!;
            var title = ReadString(thread, "name");
            if (string.IsNullOrWhiteSpace(title)) title = ReadString(thread, "preview");
            summaries.Add(new(id, string.IsNullOrWhiteSpace(title) ? id : title.Trim(),
                DateTimeOffset.FromUnixTimeSeconds(thread.GetProperty("updatedAt").GetInt64())));
        }

        return new(summaries, ReadString(page, "nextCursor"));
    }

    public async Task<IReadOnlyList<ChatMessage>> ReadHistoryAsync(
        CodexChatRequest settings, string threadId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        await EnsureHistoryConnectionAsync(settings, cancellationToken).ConfigureAwait(false);
        var response = await _client.ReadThreadAsync(threadId, cancellationToken).ConfigureAwait(false);
        var thread = response.GetProperty("thread");
        var createdAt = thread.GetProperty("createdAt").GetInt64();
        var messages = new List<ChatMessage>();
        foreach (var turn in thread.GetProperty("turns").EnumerateArray())
        {
            var turnTime = DateTimeOffset.FromUnixTimeSeconds(ReadInteger(turn, "startedAt") ?? createdAt);
            foreach (var item in turn.GetProperty("items").EnumerateArray())
            {
                var time = ReadInteger(item, "startedAtMs") is { } milliseconds
                    ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : turnTime;
                switch (ReadString(item, "type"))
                {
                    case "userMessage":
                        var parts = item.GetProperty("content").EnumerateArray().Select(part =>
                            ReadString(part, "type") switch
                            {
                                "text" => ReadString(part, "text"),
                                "skill" or "mention" => ReadString(part, "name"),
                                "image" or "localImage" => "[이미지]",
                                "audio" or "localAudio" => "[오디오]",
                                _ => null
                            });
                        var content = string.Join(Environment.NewLine, parts.Where(part => !string.IsNullOrEmpty(part)));
                        if (content.Length > 0) messages.Add(new("user", content, time));
                        break;
                    case "agentMessage" when ReadString(item, "text") is { Length: > 0 } text:
                        messages.Add(new("assistant", text, time));
                        break;
                }
            }

            if (ReadString(turn, "status") == "interrupted")
                messages.Add(new("system", "Turn interrupted.", turnTime));
            else if (ReadString(turn, "status") == "failed")
                messages.Add(new("assistant", ReadString(ReadObject(turn, "error"), "message") ?? "Turn failed.", turnTime, true));
        }

        return messages;
    }

    private async Task EnsureHistoryConnectionAsync(CodexChatRequest settings, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(settings);
        await _turnStartLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureServerStartedAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turnStartLock.Release();
        }
    }

    private static long? ReadInteger(JsonElement element, string name) =>
        ReadObject(element, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var value)
            ? value : null;
}

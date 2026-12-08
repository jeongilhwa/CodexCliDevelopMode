using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodexDesk.AppServer;

public sealed partial class CodexAcpClient
{
    private readonly ConcurrentDictionary<string, Replay> _history = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _opened = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _directories = new(StringComparer.Ordinal);
    private CodexAppServerOptions? _startup;

    private string WorkspaceFor(string id) => _directories.GetValueOrDefault(id, _workspace);

    public async Task<JsonElement> ListThreadsAsync(string workspace, string? cursor, CancellationToken cancellationToken = default)
    {
        if (!HasSessionCapability("list")) throw new NotSupportedException("이 ACP 어댑터는 대화 목록을 지원하지 않습니다.");
        var parameters = new Dictionary<string, string> { ["cwd"] = Path.GetFullPath(workspace) };
        if (!string.IsNullOrEmpty(cursor)) parameters["cursor"] = cursor;
        var page = await Connection.RequestAsync("session/list", parameters, cancellationToken).ConfigureAwait(false);
        var data = new List<object>();
        foreach (var session in page.GetProperty("sessions").EnumerateArray())
        {
            var id = Text(session, "sessionId") ?? throw new InvalidDataException("ACP 대화 목록에 ID가 없습니다.");
            _directories[id] = Text(session, "cwd") ?? Path.GetFullPath(workspace);
            data.Add(new { id, name = Text(session, "title"), updatedAt = Timestamp(session, "updatedAt")?.ToUnixTimeSeconds() ?? 0 });
        }
        return JsonSerializer.SerializeToElement(new { data, nextCursor = Text(page, "nextCursor") });
    }

    public async Task<JsonElement> ReadThreadAsync(string threadId, CancellationToken cancellationToken = default)
    {
        if (!_supportsRead) throw new NotSupportedException("읽기 전용 대화 조회에는 codex-acp 2.13.0 이상의 _session/read 지원이 필요합니다.");
        if (_opened.ContainsKey(threadId))
        {
            // The adapter rejects _session/read on sessions that this connection already owns.
            await using var reader = new CodexAcpClient(_factory);
            await reader.StartAsync(_startup!, cancellationToken).ConfigureAwait(false);
            reader._directories[threadId] = WorkspaceFor(threadId);
            return await reader.ReadThreadAsync(threadId, cancellationToken).ConfigureAwait(false);
        }

        var replay = new Replay();
        if (!_history.TryAdd(threadId, replay)) throw new InvalidOperationException("대화 기록을 이미 불러오는 중입니다.");
        return await CollectHistoryAsync(threadId, replay, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> CollectHistoryAsync(string threadId, Replay replay, CancellationToken token)
    {
        try
        {
            // Keep consuming this request's updates through its reply even if the UI closes the preview.
            var response = await Connection.BeginRequestAsync("_session/read", new { sessionId = threadId, cwd = WorkspaceFor(threadId) }, token)
                .ConfigureAwait(false);
            await response.ConfigureAwait(false);
            return replay.ToThread(threadId);
        }
        finally { _history.TryRemove(new KeyValuePair<string, Replay>(threadId, replay)); }
    }

    private static DateTimeOffset? Timestamp(JsonElement value, string name) =>
        DateTimeOffset.TryParse(Text(value, name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? time : null;

    private sealed class Replay
    {
        private sealed record Message(string Kind, string? Id, long? Time, StringBuilder Content);
        private readonly List<Message> _messages = [];

        public void Append(JsonElement update)
        {
            var kind = Text(update, "sessionUpdate");
            if (kind is not ("agent_message_chunk" or "user_message_chunk")) return;
            var content = Get(update, "content");
            var chunk = Text(content, "type") switch
            {
                "text" => Text(content, "text"),
                "image" => "[이미지]",
                "audio" => "[오디오]",
                "resource_link" => Text(content, "name"),
                _ => null
            };
            if (chunk is null) return;
            var id = Text(update, "messageId");
            var last = _messages.LastOrDefault();
            if (last is null || last.Kind != kind || last.Id != id)
            {
                var time = Timestamp(update, "timestamp")?.ToUnixTimeMilliseconds();
                last = new Message(kind, id, time, new StringBuilder());
                _messages.Add(last);
            }
            last.Content.Append(chunk);
        }

        public JsonElement ToThread(string id)
        {
            var items = _messages.Select<Message, object>(message => message.Kind == "user_message_chunk"
                ? new { type = "userMessage", startedAtMs = message.Time, content = new[] { new { type = "text", text = message.Content.ToString() } } }
                : new { type = "agentMessage", startedAtMs = message.Time, text = message.Content.ToString() });
            var createdAt = (_messages.FirstOrDefault()?.Time ?? 0) / 1000;
            return JsonSerializer.SerializeToElement(new { thread = new { id, createdAt, turns = new[] { new { items } } } });
        }
    }
}

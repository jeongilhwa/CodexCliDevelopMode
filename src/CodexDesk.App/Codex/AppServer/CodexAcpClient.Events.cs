using System.Text.Json;

namespace CodexDesk.AppServer;

public sealed partial class CodexAcpClient
{
    private sealed record Permission(AcpConnection Connection, JsonElement AgentId, string ThreadId, string TurnId, string AllowOnce, string? RejectOnce);

    private Task ReceiveAsync(AcpConnection connection, JsonElement message)
    {
        var method = Text(message, "method");
        var parameters = Get(message, "params");
        var agentId = Get(message, "id");
        if (agentId.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            if (method == "session/request_permission") return RequestPermissionAsync(connection, agentId, parameters);
            return connection.SendAsync(new { jsonrpc = "2.0", id = agentId,
                error = new { code = -32601, message = $"Unsupported ACP client method: {method}" } });
        }
        if (method == "$/cancel_request")
        {
            var id = Get(parameters, "requestId");
            foreach (var entry in _permissions)
                if (ReferenceEquals(connection, entry.Value.Connection) && JsonElement.DeepEquals(id, entry.Value.AgentId))
                    return WithdrawPermissionAsync(entry.Key);
        }
        if (method == "session/update" && Text(parameters, "sessionId") is { } threadId)
        {
            var update = Get(parameters, "update");
            if (_history.TryGetValue(threadId, out var history)) history.Append(update);
            else if (_turns.TryGetValue(threadId, out var turnId)) PublishUpdate(threadId, turnId, update);
        }
        return Task.CompletedTask;
    }

    private void PublishUpdate(string threadId, string turnId, JsonElement update)
    {
        var itemId = Text(update, "messageId") ?? Text(update, "toolCallId");
        var kind = Text(update, "sessionUpdate");
        switch (kind)
        {
            case "agent_message_chunk" when Text(Get(update, "content"), "text") is { } delta:
                Publish("item/agentMessage/delta", new { threadId, turnId, itemId, delta });
                break;
            case "agent_thought_chunk":
                Publish("item/reasoning/summaryTextDelta", new { threadId, turnId, itemId });
                break;
            case "plan":
                Publish("turn/plan/updated", new { threadId, turnId });
                break;
            case "tool_call":
            case "tool_call_update":
                var done = Text(update, "status") is "completed" or "failed";
                Publish(done ? "item/completed" : "item/started", new { threadId, turnId,
                    item = new { id = itemId, type = "dynamicToolCall", tool = Text(update, "title") } });
                break;
        }
    }

    private Task RequestPermissionAsync(AcpConnection connection, JsonElement agentId, JsonElement parameters)
    {
        var threadId = Text(parameters, "sessionId");
        var options = Get(parameters, "options");
        var allow = FindOption(options, "allow_once");
        if (threadId is null || !_turns.TryGetValue(threadId, out var turnId) || allow is null || ServerRequestReceived is null)
            return SendDecisionAsync(connection, agentId, null);

        var tool = Get(parameters, "toolCall");
        var id = Interlocked.Increment(ref _nextPermission);
        _permissions[id] = new(connection, agentId.Clone(), threadId, turnId, allow, FindOption(options, "reject_once"));
        if (_stopping.ContainsKey(turnId)) return WithdrawPermissionAsync(id);
        var method = Text(tool, "kind") is "edit" or "delete" or "move" ? "item/fileChange/requestApproval" : "item/commandExecution/requestApproval";
        var itemId = Text(tool, "toolCallId");
        var input = Get(tool, "rawInput");
        var command = Text(input, "command") ?? Text(tool, "title") ?? "ACP tool";
        var reason = PermissionDescription(parameters, tool, input);
        var details = JsonSerializer.SerializeToElement(new
        {
            threadId, turnId, itemId, reason, command,
            cwd = Text(input, "cwd"), grantRoot = Text(input, "grantRoot")
        });
        ServerRequestReceived?.Invoke(this, new CodexAppServerServerRequest(id, method, details));
        return Task.CompletedTask;
    }

    private static string PermissionDescription(JsonElement parameters, JsonElement tool, JsonElement input)
    {
        var lines = new List<string>();
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !lines.Contains(value, StringComparer.Ordinal))
                lines.Add(value);
        }

        Add(Text(parameters, "description") ?? Text(tool, "title"));
        var locations = Get(tool, "locations");
        if (locations.ValueKind == JsonValueKind.Array)
            foreach (var location in locations.EnumerateArray())
                if (Text(location, "path") is { } path) Add($"대상: {path}");

        var network = Get(input, "networkApprovalContext");
        if (Text(network, "host") is { } host)
            Add($"네트워크: {Text(network, "protocol")} {host}");
        else if (Uri.TryCreate(Text(input, "url"), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            Add($"네트워크: {uri.Scheme}://{uri.Authority}");

        var permissions = Get(input, "permissions");
        if (permissions.ValueKind != JsonValueKind.Object) permissions = Get(input, "additionalPermissions");
        var networkEnabled = Get(Get(permissions, "network"), "enabled");
        if (networkEnabled.ValueKind == JsonValueKind.True) Add("네트워크 접근 허용");
        var files = Get(permissions, "fileSystem");
        foreach (var access in new[] { "read", "write" })
        {
            var paths = Get(files, access);
            if (paths.ValueKind == JsonValueKind.Array)
                foreach (var path in paths.EnumerateArray())
                    if (path.ValueKind == JsonValueKind.String) Add($"{access}: {path.GetString()}");
        }

        // ACP permission reporters also send scope descriptions for filesystem patterns and network access.
        // Display text only. A tool can carry entire file contents or diffs in other content variants.
        var content = Get(tool, "content");
        if (content.ValueKind == JsonValueKind.Array)
            foreach (var block in content.EnumerateArray())
                if (Text(block, "type") == "content" && Get(block, "content") is { } inner && Text(inner, "type") == "text")
                    Add(Text(inner, "text"));
        return string.Join(Environment.NewLine, lines);
    }

    private static string? FindOption(JsonElement options, string kind)
    {
        if (options.ValueKind == JsonValueKind.Array)
            foreach (var option in options.EnumerateArray())
                if (Text(option, "kind") == kind) return Text(option, "optionId");
        return null;
    }

    public async Task RespondAsync(long requestId, object result, CancellationToken cancellationToken = default)
    {
        if (!_permissions.TryGetValue(requestId, out var request))
            throw new InvalidOperationException("이 ACP 권한 요청은 종료되었습니다.");
        var decision = Text(JsonSerializer.SerializeToElement(result), "decision");
        var choice = decision switch
        {
            "accept" => request.AllowOnce,
            "reject" or "decline" => request.RejectOnce,
            _ => throw new ArgumentException("지원하지 않는 ACP 권한 응답입니다.", nameof(result))
        };
        cancellationToken.ThrowIfCancellationRequested();
        if (!_permissions.TryRemove(requestId, out _)) throw new InvalidOperationException("ACP 권한 요청이 철회되었습니다.");
        await SendDecisionAsync(request.Connection, request.AgentId, choice).ConfigureAwait(false);
    }

    private async Task WithdrawPermissionAsync(long requestId)
    {
        if (!_permissions.TryRemove(requestId, out var request)) return;
        await SendDecisionAsync(request.Connection, request.AgentId, null).ConfigureAwait(false);
        Publish("serverRequest/resolved", new { threadId = request.ThreadId, turnId = request.TurnId, requestId });
    }

    private static Task SendDecisionAsync(AcpConnection connection, JsonElement id, string? optionId, CancellationToken token = default)
    {
        object outcome = optionId is null ? new { outcome = "cancelled" } : new { outcome = "selected", optionId };
        return connection.SendAsync(new { jsonrpc = "2.0", id, result = new { outcome } }, token);
    }
}

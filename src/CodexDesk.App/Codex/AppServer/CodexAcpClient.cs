using System.Collections.Concurrent;
using System.Text.Json;

namespace CodexDesk.AppServer;

/// <summary>Maps the Codex ACP adapter's v1 sessions to the chat service's thread and turn contract.</summary>
public sealed partial class CodexAcpClient : ICodexAppServerClient, IChatConnectionControl
{
    private readonly ICodexAppServerProcessStartInfoFactory _factory;
    private readonly ConcurrentDictionary<string, string> _turns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Permission> _permissions = new();
    private readonly ConcurrentDictionary<string, byte> _stopping = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lifecycle = new(1);
    private AcpConnection? _connection;
    private JsonElement _capabilities;
    private bool _supportsRead;
    private string _workspace = string.Empty;
    private string _mode = "read-only";
    private long _nextPermission;
    private bool _disposed;

    public CodexAcpClient() : this(new CodexAcpProcessStartInfoFactory()) { }
    public CodexAcpClient(ICodexAppServerProcessStartInfoFactory factory) =>
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    public event EventHandler<CodexAppServerEvent>? EventReceived;
    public event EventHandler<CodexAppServerServerRequest>? ServerRequestReceived;

    public bool IsRunning => _connection?.Connected == true;
    private AcpConnection Connection => _connection ?? throw new InvalidOperationException("ACP 연결을 먼저 시작하세요.");

    public async Task StartAsync(CodexAppServerOptions options, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning) throw new InvalidOperationException("ACP가 이미 실행 중입니다.");
            await CloseAsync().ConfigureAwait(false);
            _startup = options;
            _workspace = Path.GetFullPath(options.WorkspacePath);
            _mode = options.AdditionalArguments.Contains("sandbox_mode=\"workspace-write\"") ? "workspace-write" : "read-only";
            var start = _factory.Create(options);
            start.Environment["INITIAL_AGENT_MODE"] = _mode;
            _connection = new AcpConnection(start, ReceiveAsync);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var response = await Connection.RequestAsync("initialize", new
                {
                    protocolVersion = 1,
                    clientCapabilities = new { },
                    clientInfo = new { name = options.ClientName, title = options.ClientTitle, version = options.ClientVersion }
                }, timeout.Token).ConfigureAwait(false);
                if (Get(response, "protocolVersion") is not { ValueKind: JsonValueKind.Number } version || version.GetInt32() != 1)
                    throw new NotSupportedException("이 어댑터는 ACP v1을 지원해야 합니다.");
                _capabilities = Get(response, "agentCapabilities");
                _supportsRead = Get(Get(Get(response, "_meta"), "sessionRead"), "supported").ValueKind == JsonValueKind.True;
            }
            catch
            {
                await CloseAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    public async Task<JsonElement> StartThreadAsync(string? model = null, CancellationToken cancellationToken = default,
        IReadOnlyList<CodexDynamicToolSpec>? dynamicTools = null, string? workspace = null)
    {
        var setup = SetupParameters(workspace ?? _workspace, model);
        var response = await Connection.RequestAsync("session/new", setup, cancellationToken).ConfigureAwait(false);
        var id = Text(response, "sessionId") ?? throw new InvalidDataException("ACP 세션 ID가 없습니다.");
        _opened[id] = 0;
        _directories[id] = Path.GetFullPath(workspace ?? _workspace);
        await VerifySettingsAsync(id, response, model, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new { thread = new { id } });
    }

    public async Task<JsonElement> ResumeThreadAsync(string threadId, CancellationToken cancellationToken = default)
    {
        var method = HasSessionCapability("resume") ? "session/resume" :
            Get(_capabilities, "loadSession").ValueKind == JsonValueKind.True ? "session/load" :
            throw new NotSupportedException("이 ACP 어댑터는 대화 이어쓰기를 지원하지 않습니다.");
        var setup = SetupParameters(WorkspaceFor(threadId), null);
        setup.Add("sessionId", threadId);
        var response = await Connection.RequestAsync(method, setup, cancellationToken).ConfigureAwait(false);
        _opened[threadId] = 0;
        await VerifySettingsAsync(threadId, response, null, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new { thread = new { id = threadId } });
    }

    private Dictionary<string, object> SetupParameters(string workspace, string? model)
    {
        var setup = new Dictionary<string, object> { ["cwd"] = Path.GetFullPath(workspace), ["mcpServers"] = Array.Empty<object>() };
        if (HasSessionCapability("options"))
        {
            var values = new List<object> { new { configId = "mode", value = _mode } };
            if (!string.IsNullOrWhiteSpace(model)) values.Add(new { configId = "model", value = model });
            setup["configOptions"] = values;
        }
        return setup;
    }

    private async Task VerifySettingsAsync(string id, JsonElement setup, string? model, CancellationToken token)
    {
        // INITIAL_AGENT_MODE also applies to restored sessions. Confirm an advertised mode before prompting.
        var reportedMode = Text(Get(setup, "modes"), "currentModeId");
        if (reportedMode is not null && reportedMode != _mode)
            await Connection.RequestAsync("session/set_mode", new { sessionId = id, modeId = _mode }, token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(model))
        {
            var options = Get(setup, "configOptions");
            if (options.ValueKind == JsonValueKind.Array && options.EnumerateArray().Any(option =>
                    Text(option, "id") == "model" && Text(option, "currentValue") == model)) return;
            await Connection.RequestAsync("session/set_config_option", new { sessionId = id, configId = "model", value = model }, token)
                .ConfigureAwait(false);
        }
    }

    public async Task<JsonElement> StartTurnAsync(string threadId, string message, CancellationToken cancellationToken = default)
    {
        var turnId = Guid.NewGuid().ToString("N");
        if (!_turns.TryAdd(threadId, turnId)) throw new InvalidOperationException("이 대화에는 진행 중인 ACP 요청이 있습니다.");
        try
        {
            var completion = await Connection.BeginRequestAsync("session/prompt",
                new { sessionId = threadId, prompt = new[] { new { type = "text", text = message } } }, cancellationToken).ConfigureAwait(false);
            _ = FinishPromptAsync(threadId, turnId, completion);
            return JsonSerializer.SerializeToElement(new { turn = new { id = turnId } });
        }
        catch
        {
            _turns.TryRemove(new KeyValuePair<string, string>(threadId, turnId));
            throw;
        }
    }

    private async Task FinishPromptAsync(string threadId, string turnId, Task<JsonElement> completion)
    {
        var status = "completed";
        string? errorMessage = null;
        try
        {
            var reason = Text(await completion.ConfigureAwait(false), "stopReason");
            if (reason == "cancelled") status = "interrupted";
            else if (reason != "end_turn")
            {
                status = "failed";
                errorMessage = $"ACP 응답이 종료되었습니다 ({reason ?? "unknown"}).";
            }
        }
        catch (Exception ex) { status = "failed"; errorMessage = ex.Message; }

        if (!_turns.TryRemove(new KeyValuePair<string, string>(threadId, turnId))) return;
        _stopping.TryRemove(turnId, out _);
        foreach (var permission in _permissions.Where(entry => entry.Value.TurnId == turnId))
            _permissions.TryRemove(permission.Key, out _);
        Publish("turn/completed", new { threadId, turn = new { id = turnId, status, error = new { message = errorMessage } } });
    }

    public async Task InterruptTurnAsync(string threadId, string turnId, CancellationToken cancellationToken = default)
    {
        if (!_turns.TryGetValue(threadId, out var current) || current != turnId) return;
        _stopping[turnId] = 0;
        try
        {
            await Connection.SendAsync(new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId = threadId } }, cancellationToken)
                .ConfigureAwait(false);
            foreach (var entry in _permissions.Where(entry => entry.Value.TurnId == turnId))
                await WithdrawPermissionAsync(entry.Key).ConfigureAwait(false);
        }
        catch
        {
            _stopping.TryRemove(turnId, out _);
            throw;
        }
    }

    private bool HasSessionCapability(string key) => Get(Get(_capabilities, "sessionCapabilities"), key).ValueKind == JsonValueKind.Object;

    private static JsonElement Get(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) ? property : default;
    private static string? Text(JsonElement value, string key) =>
        Get(value, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private void Publish(string method, object parameters) =>
        EventReceived?.Invoke(this, new CodexAppServerEvent(method, JsonSerializer.SerializeToElement(parameters)));

    private async Task CloseAsync()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
        _permissions.Clear();
        _opened.Clear();
        _directories.Clear();
    }

    public async Task DisconnectAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await CloseAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { _disposed = true; await CloseAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }
}

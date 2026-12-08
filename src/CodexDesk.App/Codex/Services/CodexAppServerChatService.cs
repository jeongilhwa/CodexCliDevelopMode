using System.Globalization;
using System.Text.Json;
using CodexDesk.AppServer;
using CodexDesk.Models;

namespace CodexDesk.Services;

/// <summary>Orchestrates persistent app-server threads, streaming turns, and approvals for the UI.</summary>
public sealed partial class CodexAppServerChatService : IChatBackend, IDisposable
{
    private const string ConfigurationOption = "-c";
    private const string WorkspaceWriteSandboxMode = "sandbox_mode=\"workspace-write\"";
    private const string ReadOnlySandboxMode = "sandbox_mode=\"read-only\"";
    private const string ApprovalPolicy = "approval_policy=\"on-request\"";
    private const string AgentMessageDeltaMethod = "agentMessage/delta";
    private const string ItemAgentMessageDeltaMethod = "item/agentMessage/delta";
    private const string ItemStartedMethod = "item/started";
    private const string ItemCompletedMethod = "item/completed";
    private const string TurnStartedMethod = "turn/started";
    private const string TurnCompletedMethod = "turn/completed";
    private const string DynamicToolCallMethod = "item/tool/call";

    private readonly ICodexAppServerClient _client;
    private readonly IReadOnlyDictionary<string, AppTool> _appTools;
    private readonly IReadOnlyList<CodexDynamicToolSpec> _toolSpecifications;
    private readonly SemaphoreSlim _turnStartLock = new(1, 1);
    private readonly HashSet<string> _loadedThreads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveTurn> _activeTurns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CodexAppServerApproval> _approvals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resolvingApprovals = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Creates the orchestration layer over the shared app-server client.</summary>
    /// <param name="client">The transport owned and disposed by the application container.</param>
    /// <param name="browserAutomation">The embedded browser tool provider.</param>
    /// <param name="featureCompiler">The compiler for user feature drafts.</param>
    public CodexAppServerChatService(
        ICodexAppServerClient client,
        IBrowserAutomationService? browserAutomation = null,
        RoslynFeatureCompiler? featureCompiler = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        var tools = new List<AppTool>();
        if (browserAutomation is not null)
        {
            foreach (var specification in CodexBrowserTools.Specifications)
            {
                tools.Add(new AppTool(specification,
                    (arguments, cancellation) => browserAutomation.ExecuteAsync(specification.Name, arguments, cancellation)));
            }
        }

        if (featureCompiler is not null)
        {
            tools.Add(new AppTool(RoslynFeatureCompiler.Specification, featureCompiler.CompileAsync));
        }

        _appTools = tools.ToDictionary(tool => tool.Specification.Name, StringComparer.Ordinal);
        _toolSpecifications = tools.Select(tool => tool.Specification).ToArray();
        _client.EventReceived += OnEventReceived;
        _client.ServerRequestReceived += OnServerRequestReceived;
    }

    /// <summary>Occurs on the receiving thread when conversation or approval state changes.</summary>
    /// <remarks>UI consumers must dispatch updates to their UI synchronization context.</remarks>
    public event EventHandler<CodexAppServerChatEvent>? EventReceived;

    /// <summary>Creates or resumes a thread and starts a turn using the persistent process.</summary>
    /// <param name="request">The prompt, thread, model, and initial process configuration.</param>
    /// <param name="cancellationToken">A token used to cancel the request; use interruption to stop an accepted turn.</param>
    /// <returns>The resolved thread identifier. Assistant output arrives through <see cref="EventReceived"/>.</returns>
    public async Task<string> StartTurnAsync(CodexChatRequest request, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        var threadId = request.ThreadId;
        await _turnStartLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureServerStartedAsync(request, cancellationToken).ConfigureAwait(false);
            threadId = await ResolveThreadIdAsync(request, threadId, cancellationToken).ConfigureAwait(false);

            var active = RegisterTurn(threadId);
            Publish(new(CodexAppServerChatEventKind.ThreadReady, threadId));
            cancellationToken.ThrowIfCancellationRequested();
            // Once sent, retain the reply so Stop can interrupt the exact server turn.
            var result = await _client.StartTurnAsync(threadId, request.Prompt).ConfigureAwait(false);
            var turnId = ReadString(ReadObject(result, "turn"), "id")
                ?? throw new InvalidOperationException("Codex app-server did not return a turn identifier.");
            active.Id.TrySetResult(turnId);
            Publish(new(CodexAppServerChatEventKind.TurnStarted, threadId, turnId));
            if (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await active.InterruptAsync(_client, threadId, onlyIfUnrequested: true).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    Publish(new(CodexAppServerChatEventKind.StopFailed, threadId, turnId, exception.Message));
                }
            }
            return threadId;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (threadId is not null) CancelBrowserTurn(threadId);
            throw;
        }
        catch (Exception exception)
        {
            CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Codex.Services.CodexAppServerChatService", "Handled feature failure", exception);
            if (threadId is not null) CancelBrowserTurn(threadId);
            Publish(new(CodexAppServerChatEventKind.TurnFailed, threadId ?? string.Empty, Text: exception.Message));
            throw;
        }
        finally
        {
            _turnStartLock.Release();
        }
    }

    /// <summary>Asks the server to interrupt the active turn; terminal state arrives as an event.</summary>
    /// <param name="threadId">The thread whose turn should stop.</param>
    /// <param name="cancellationToken">A token used to cancel the interruption request.</param>
    public Task InterruptAsync(string threadId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        var active = FindTurn(threadId);
        if (active is null) return Task.CompletedTask;

        return active.InterruptAsync(_client, threadId).WaitAsync(cancellationToken);
    }

    /// <summary>Resolves a pending approval through its original JSON-RPC request identifier.</summary>
    /// <param name="approvalId">The identifier supplied in the approval event.</param>
    /// <param name="decision">Accept, reject, or decline. Reject is sent as decline.</param>
    /// <param name="cancellationToken">A token used to cancel writing the response.</param>
    public async Task ResolveApprovalAsync(string approvalId, string decision, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalId);
        var serverDecision = NormalizeApprovalDecision(decision);
        var approval = BeginApprovalResolution(approvalId);

        try
        {
            await _client.RespondAsync(approval.RequestId, new { decision = serverDecision }, cancellationToken).ConfigureAwait(false);
            CompleteApprovalResolution(approvalId);
            Publish(new(CodexAppServerChatEventKind.ApprovalResolved, approval.ThreadId, approval.TurnId, Approval: approval));
        }
        finally
        {
            EndApprovalResolution(approvalId);
        }
    }

    /// <summary>Unsubscribes event handlers without disposing the shared client.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.EventReceived -= OnEventReceived;
        _client.ServerRequestReceived -= OnServerRequestReceived;
        CancelAllBrowserTurns();
        // In-flight operations may still release the semaphore during application shutdown.
    }

    private void OnEventReceived(object? sender, CodexAppServerEvent notification)
    {
        var parameters = notification.Parameters;
        if (notification.Method == "connection/closed")
        {
            FailDisconnectedTurns(ReadString(parameters, "message") ?? "Codex connection closed.");
            return;
        }

        var threadId = ReadString(parameters, "threadId");
        if (threadId is null) return;

        if (notification.Method == "serverRequest/resolved" &&
            ReadInteger(parameters, "requestId") is { } resolvedId)
        {
            CodexAppServerApproval? resolved;
            lock (_approvals)
            {
                var id = resolvedId.ToString(CultureInfo.InvariantCulture);
                if (!_approvals.Remove(id, out resolved)) return;
                _resolvingApprovals.Remove(id);
            }
            Publish(new(CodexAppServerChatEventKind.ApprovalResolved, threadId, resolved.TurnId, Approval: resolved));
            return;
        }

        if (notification.Method is ItemAgentMessageDeltaMethod or AgentMessageDeltaMethod)
        {
            PublishAssistantDelta(parameters, threadId);
            return;
        }

        if (notification.Method is ItemStartedMethod or ItemCompletedMethod)
        {
            PublishItemActivity(notification.Method, parameters, threadId);
            return;
        }

        var progress = notification.Method switch
        {
            "item/reasoning/summaryTextDelta" or "item/reasoning/summaryPartAdded" => "생각 정리 중",
            "item/commandExecution/outputDelta" => "명령 실행 중",
            "item/plan/delta" or "turn/plan/updated" => "계획 작성 중",
            "item/mcpToolCall/progress" => "도구 실행 중",
            "turn/diff/updated" => "변경 내용 정리 중",
            _ => null
        };
        if (progress is not null)
        {
            Publish(new(CodexAppServerChatEventKind.ActivityProgress, threadId,
                ReadString(parameters, "turnId"), progress, ItemId: ReadString(parameters, "itemId")));
            return;
        }

        if (notification.Method == "error" && ReadBoolean(parameters, "willRetry"))
        {
            Publish(new(CodexAppServerChatEventKind.ActivityProgress, threadId,
                ReadString(parameters, "turnId"), "연결 재시도 중"));
            return;
        }

        var turn = ReadObject(parameters, "turn");
        var turnId = ReadString(turn, "id") ?? ReadString(parameters, "turnId");
        if (notification.Method == TurnStartedMethod)
        {
            if (turnId is not null) FindTurn(threadId)?.Id.TrySetResult(turnId);
            Publish(new(CodexAppServerChatEventKind.TurnStarted, threadId, turnId));
            return;
        }

        if (notification.Method == TurnCompletedMethod)
        {
            PublishTurnCompletion(turn, threadId, turnId);
        }
    }

    private void OnServerRequestReceived(object? sender, CodexAppServerServerRequest request)
    {
        if (request.Method == DynamicToolCallMethod)
        {
            _ = RespondToAppToolAsync(request);
            return;
        }

        if (!TryCreateApproval(request, out var approval)) return;

        lock (_approvals)
        {
            _approvals[approval.Id] = approval;
        }

        Publish(new(CodexAppServerChatEventKind.ApprovalRequired, approval.ThreadId, approval.TurnId, Approval: approval));
    }

    private sealed record AppTool(
        CodexDynamicToolSpec Specification,
        Func<JsonElement, CancellationToken, Task<BrowserToolResult>> Execute);

    private async Task RespondToAppToolAsync(CodexAppServerServerRequest request)
    {
        var tool = ReadString(request.Parameters, "tool");
        var threadId = ReadString(request.Parameters, "threadId");
        var active = FindTurn(threadId);
        var requestTurnId = ReadString(request.Parameters, "turnId");
        var turnCancellation = active?.Matches(requestTurnId) == true ? active.ToolToken : (CancellationToken?)null;
        BrowserToolResult result;
        if (tool is null || !_appTools.TryGetValue(tool, out var appTool))
        {
            result = new BrowserToolResult(false, $"Unsupported app tool: {tool ?? "(missing)"}");
        }
        else if (turnCancellation is null || turnCancellation.Value.IsCancellationRequested)
        {
            result = new BrowserToolResult(false, "The tool's conversation turn is no longer active.");
        }
        else
        {
            try
            {
                var token = turnCancellation.Value;
                result = await appTool.Execute(ReadObject(request.Parameters, "arguments"), token)
                    .WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Codex.Services.CodexAppServerChatService", "Handled feature failure", exception);
                result = new BrowserToolResult(false, $"App tool failed: {exception.Message}");
            }
        }

        if (tool is "network_capture_start" or "network_capture_stop" or "network_capture_list")
        {
            var status = result.Success ? "succeeded" : "failed";
            var count = result.CaptureCount is { } captured ? $"; {captured} requests retained" : string.Empty;
            Publish(new(CodexAppServerChatEventKind.CaptureToolResult, threadId ?? string.Empty,
                ReadString(request.Parameters, "turnId"), $"{tool} {status}{count}."));
        }

        try
        {
            var contentItems = new List<object> { new { type = "inputText", text = result.Text } };
            if (result.Success && !string.IsNullOrWhiteSpace(result.ImageUrl))
            {
                contentItems.Add(new { type = "inputImage", imageUrl = result.ImageUrl });
            }

            await _client.RespondAsync(request.RequestId, new
            {
                success = result.Success,
                contentItems
            }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Codex.Services.CodexAppServerChatService", "Handled feature failure", exception);
            Publish(new(CodexAppServerChatEventKind.TurnFailed,
                ReadString(request.Parameters, "threadId") ?? string.Empty,
                ReadString(request.Parameters, "turnId"),
                $"Could not return browser result to Codex: {exception.Message}"));
        }
    }

    private sealed class ActiveTurn
    {
        private readonly CancellationTokenSource _tools = new();
        private readonly object _sync = new();
        private Task? _interrupt;
        private bool _finished;

        public ActiveTurn() => ToolToken = _tools.Token;

        public TaskCompletionSource<string?> Id { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ToolToken { get; }

        public bool Matches(string? turnId) =>
            turnId is null || !Id.Task.IsCompletedSuccessfully || Id.Task.Result == turnId;

        public Task InterruptAsync(ICodexAppServerClient client, string threadId, bool onlyIfUnrequested = false)
        {
            lock (_sync)
            {
                if (_finished || (onlyIfUnrequested && _interrupt is not null)) return Task.CompletedTask;
                _tools.Cancel();
                if (_interrupt is null || _interrupt.IsFaulted || _interrupt.IsCanceled)
                    _interrupt = InterruptWhenReadyAsync(client, threadId);
                return _interrupt;
            }
        }

        private async Task InterruptWhenReadyAsync(ICodexAppServerClient client, string threadId)
        {
            if (await Id.Task.ConfigureAwait(false) is { } turnId)
                await client.InterruptTurnAsync(threadId, turnId).ConfigureAwait(false);
        }

        public void Finish()
        {
            lock (_sync)
            {
                if (_finished) return;
                _finished = true;
                Id.TrySetResult(null);
                _tools.Cancel();
                _tools.Dispose();
            }
        }
    }

    private ActiveTurn RegisterTurn(string threadId)
    {
        var active = new ActiveTurn();
        ActiveTurn? previous;
        lock (_activeTurns)
        {
            _activeTurns.Remove(threadId, out previous);
            _activeTurns.Add(threadId, active);
        }
        previous?.Finish();
        return active;
    }

    private ActiveTurn? FindTurn(string? threadId)
    {
        lock (_activeTurns)
            return threadId is null ? null : _activeTurns.GetValueOrDefault(threadId);
    }

    private void CancelBrowserTurn(string threadId, string? turnId = null)
    {
        ActiveTurn? active;
        lock (_activeTurns)
        {
            if (!_activeTurns.TryGetValue(threadId, out active) || !active.Matches(turnId)) return;
            _activeTurns.Remove(threadId);
        }
        active.Finish();
    }

    private void FailDisconnectedTurns(string message)
    {
        KeyValuePair<string, ActiveTurn>[] turns;
        lock (_activeTurns)
        {
            turns = _activeTurns.ToArray();
            _activeTurns.Clear();
        }

        foreach (var (threadId, turn) in turns)
        {
            turn.Finish();
            var turnId = turn.Id.Task.IsCompletedSuccessfully ? turn.Id.Task.Result : null;
            RemoveTurnApprovals(threadId, turnId);
            Publish(new(CodexAppServerChatEventKind.TurnFailed, threadId, turnId, message));
        }
    }

    private void CancelAllBrowserTurns()
    {
        ActiveTurn[] turns;
        lock (_activeTurns)
        {
            turns = _activeTurns.Values.ToArray();
            _activeTurns.Clear();
        }

        foreach (var active in turns) active.Finish();
    }

    /// <inheritdoc />
    public bool HasActiveTurns
    {
        get { lock (_activeTurns) return _client.IsRunning && _activeTurns.Count != 0; }
    }

    /// <inheritdoc />
    public async Task DisconnectAsync()
    {
        await _turnStartLock.WaitAsync().ConfigureAwait(false);
        try { await DisconnectIdleClientAsync().ConfigureAwait(false); }
        finally { _turnStartLock.Release(); }
    }

    private async Task DisconnectIdleClientAsync()
    {
        if (HasActiveTurns) throw new InvalidOperationException("Wait for the active turn to finish before changing the provider or its settings.");
        if (_client is IChatConnectionControl connection)
            await connection.DisconnectAsync().ConfigureAwait(false);
        _loadedThreads.Clear();
        CancelAllBrowserTurns();
        lock (_approvals)
        {
            _approvals.Clear();
            _resolvingApprovals.Clear();
        }
    }

    private (string Command, string Workspace, bool Write)? _connectionSettings;

    private async Task EnsureServerStartedAsync(CodexChatRequest request, CancellationToken cancellationToken)
    {
        var settings = (request.CommandPath, Path.GetFullPath(request.WorkspacePath), request.AllowWorkspaceWrite);
        if (_client.IsRunning)
        {
            if (_connectionSettings is null || _connectionSettings == settings) return;
            await DisconnectIdleClientAsync().ConfigureAwait(false);
        }

        CancelAllBrowserTurns();
        _loadedThreads.Clear();
        await _client.StartAsync(CreateServerOptions(request), cancellationToken).ConfigureAwait(false);
        _connectionSettings = settings;
    }

    private static CodexAppServerOptions CreateServerOptions(CodexChatRequest request)
    {
        var options = new CodexAppServerOptions { CommandPath = request.CommandPath, WorkspacePath = request.WorkspacePath };
        options.AdditionalArguments.Add(ConfigurationOption);
        options.AdditionalArguments.Add(request.AllowWorkspaceWrite ? WorkspaceWriteSandboxMode : ReadOnlySandboxMode);
        options.AdditionalArguments.Add(ConfigurationOption);
        options.AdditionalArguments.Add(ApprovalPolicy);
        return options;
    }

    private async Task<string> ResolveThreadIdAsync(CodexChatRequest request, string? threadId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            var result = await _client.StartThreadAsync(request.Model, cancellationToken,
                _toolSpecifications.Count == 0 ? null : _toolSpecifications, request.WorkspacePath).ConfigureAwait(false);
            threadId = ReadString(ReadObject(result, "thread"), "id")
                ?? throw new InvalidOperationException("Codex app-server did not return a thread identifier.");
            _loadedThreads.Add(threadId);
            return threadId;
        }

        if (!_loadedThreads.Contains(threadId))
        {
            await _client.ResumeThreadAsync(threadId, cancellationToken).ConfigureAwait(false);
            _loadedThreads.Add(threadId);
        }

        return threadId;
    }

    private static string NormalizeApprovalDecision(string decision) => decision switch
    {
        "accept" => "accept",
        "reject" or "decline" => "decline",
        _ => throw new ArgumentException("The decision must be accept, reject, or decline.", nameof(decision))
    };

    private CodexAppServerApproval BeginApprovalResolution(string approvalId)
    {
        lock (_approvals)
        {
            if (!_approvals.TryGetValue(approvalId, out var approval) || !_resolvingApprovals.Add(approvalId))
            {
                throw new InvalidOperationException("The approval is no longer pending or is already being resolved.");
            }

            return approval;
        }
    }

    private void CompleteApprovalResolution(string approvalId)
    {
        lock (_approvals)
        {
            _approvals.Remove(approvalId);
        }
    }

    private void EndApprovalResolution(string approvalId)
    {
        lock (_approvals)
        {
            _resolvingApprovals.Remove(approvalId);
        }
    }

    private void PublishAssistantDelta(JsonElement parameters, string threadId)
    {
        if (ReadString(parameters, "delta") is { } delta)
        {
            Publish(new(CodexAppServerChatEventKind.AssistantDelta, threadId, ReadString(parameters, "turnId"), delta,
                ItemId: ReadString(parameters, "itemId")));
        }
    }

    private void PublishItemActivity(string method, JsonElement parameters, string threadId)
    {
        var item = ReadObject(parameters, "item");
        var type = ReadString(item, "type");
        var activity = type switch
        {
            "agentMessage" => "답변 작성 중",
            "reasoning" => "생각 정리 중",
            "commandExecution" => FormatActivity("명령 실행 중", ReadString(item, "command")),
            "fileChange" => "파일 수정 중",
            "mcpToolCall" => FormatActivity("도구 실행 중", JoinToolName(item)),
            "dynamicToolCall" => FormatActivity("도구 실행 중", ReadString(item, "tool")),
            "webSearch" => "웹 검색 중",
            "imageView" => "이미지 확인 중",
            "plan" => "계획 작성 중",
            "collabToolCall" => "하위 작업 진행 중",
            "contextCompaction" => "대화 기록 정리 중",
            _ => null
        };
        if (activity is null) return;

        var started = method == ItemStartedMethod;
        Publish(new(started ? CodexAppServerChatEventKind.ActivityStarted : CodexAppServerChatEventKind.ActivityCompleted,
            threadId, ReadString(parameters, "turnId"), started ? activity : "단계 완료 · 계속 처리 중",
            ItemId: ReadString(item, "id")));
    }

    private static string? JoinToolName(JsonElement item)
    {
        var server = ReadString(item, "server");
        var tool = ReadString(item, "tool");
        return string.IsNullOrWhiteSpace(server) ? tool : string.IsNullOrWhiteSpace(tool) ? server : $"{server}/{tool}";
    }

    private static string FormatActivity(string label, string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return label;
        var compact = string.Join(' ', detail.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return $"{label}: {(compact.Length <= 72 ? compact : compact[..69] + "…")}";
    }

    private void PublishTurnCompletion(JsonElement turn, string threadId, string? turnId)
    {
        var kind = ReadString(turn, "status") switch
        {
            "completed" => CodexAppServerChatEventKind.TurnCompleted,
            "failed" => CodexAppServerChatEventKind.TurnFailed,
            "interrupted" => CodexAppServerChatEventKind.TurnInterrupted,
            _ => (CodexAppServerChatEventKind?)null
        };
        if (kind is null) return;

        if (kind == CodexAppServerChatEventKind.TurnFailed)
        {
            var errorMessage = ReadString(ReadObject(turn, "error"), "message");
            CodexDesk.Diagnostics.AppDiagnostics.LogWarning(
                "CodexDesk.Codex.AppServerChatService",
                string.IsNullOrWhiteSpace(errorMessage) ? "Codex app-server turn failed." : $"Codex app-server turn failed: {errorMessage}");
        }

        CancelBrowserTurn(threadId, turnId);
        RemoveTurnApprovals(threadId, turnId);
        Publish(new(kind.Value, threadId, turnId, ReadString(ReadObject(turn, "error"), "message")));
    }

    private void RemoveTurnApprovals(string threadId, string? turnId)
    {
        lock (_approvals)
        {
            foreach (var approval in _approvals.Values.Where(approval => approval.ThreadId == threadId && approval.TurnId == turnId).ToArray())
            {
                _approvals.Remove(approval.Id);
            }
        }
    }

    private static bool TryCreateApproval(CodexAppServerServerRequest request, out CodexAppServerApproval approval)
    {
        var kind = request.Method switch
        {
            "commandExecution/requestApproval" or "item/commandExecution/requestApproval" => CodexAppServerApprovalKind.CommandExecution,
            "fileChange/requestApproval" or "item/fileChange/requestApproval" => CodexAppServerApprovalKind.FileChange,
            _ => (CodexAppServerApprovalKind?)null
        };

        if (kind is null)
        {
            approval = default!;
            return false;
        }

        var parameters = request.Parameters;
        approval = new CodexAppServerApproval(
            request.RequestId.ToString(CultureInfo.InvariantCulture), request.RequestId, kind.Value,
            ReadString(parameters, "threadId") ?? string.Empty, ReadString(parameters, "turnId"),
            ReadString(parameters, "itemId"), ReadString(parameters, "reason"),
            ReadString(parameters, "command"), ReadString(parameters, "cwd"), ReadString(parameters, "grantRoot"));
        return true;
    }

    private void Publish(CodexAppServerChatEvent notification) => EventReceived?.Invoke(this, notification);

    private static JsonElement ReadObject(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadString(JsonElement element, string name) =>
        ReadObject(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool ReadBoolean(JsonElement element, string name) =>
        ReadObject(element, name) is { ValueKind: JsonValueKind.True };
}

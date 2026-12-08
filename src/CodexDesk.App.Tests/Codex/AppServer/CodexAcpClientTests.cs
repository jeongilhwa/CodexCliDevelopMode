using System.Diagnostics;
using System.Text;
using CodexDesk.AppServer;
using CodexDesk.Models;
using CodexDesk.Services;
using FluentAssertions;

namespace CodexDesk.Tests.Codex.AppServer;

[TestClass]
public sealed class CodexAcpClientTests
{
    private const string HandshakeScript = """
        $ErrorActionPreference = 'Stop'
        function Read-Request($expected) {
            $line = [Console]::ReadLine()
            if ($null -eq $line) { throw 'Unexpected EOF' }
            $request = ConvertFrom-Json $line
            if ($request.method -ne $expected) { throw "Expected $expected, received $line" }
            return $request
        }
        function Write-Message($message) {
            [Console]::Out.WriteLine((ConvertTo-Json -Depth 12 -Compress $message))
        }
        function Reply($request, $result) {
            Write-Message @{ jsonrpc = '2.0'; id = $request.id; result = $result }
        }
        function Send-Text($value) {
            Write-Message @{ jsonrpc = '2.0'; method = 'session/update'; params = @{
                sessionId = 'test-session'; update = @{
                    sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = $value }
                }
            } }
        }
        $init = Read-Request 'initialize'
        if ($init.params.protocolVersion -ne 1) { throw 'Expected ACP version 1' }
        Reply $init @{ protocolVersion = 1; agentCapabilities = @{ sessionCapabilities = @{ list = @{}; resume = @{} } }; _meta = @{ sessionRead = @{ supported = $true } }; authMethods = @() }
        """;

    private const string SessionScript = HandshakeScript + "\n" + """
        $new = Read-Request 'session/new'
        if (-not [IO.Path]::IsPathRooted($new.params.cwd) -or $null -eq $new.params.mcpServers) { throw 'Invalid session/new' }
        Reply $new @{ sessionId = 'test-session' }
        $prompt = Read-Request 'session/prompt'
        if ($prompt.params.sessionId -ne 'test-session' -or $prompt.params.prompt[0].text -ne 'Hello') { throw 'Invalid prompt' }
        """;

    [TestMethod]
    public async Task Chat_receives_streamed_text_and_completion_from_an_acp_session()
    {
        var script = SessionScript + Environment.NewLine + """
            Send-Text 'first'
            Send-Text ' second'
            Reply $prompt @{ stopReason = 'end_turn' }
            while ($null -ne [Console]::ReadLine()) {}
            """;
        await using var client = new CodexAcpClient(new ScriptProcessFactory(script));
        using var chat = new CodexAppServerChatService(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var chunks = new List<string>();
        var complete = new TaskCompletionSource<CodexAppServerChatEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventReceived += (_, update) =>
        {
            if (update.Kind == CodexAppServerChatEventKind.AssistantDelta) chunks.Add(update.Text!);
            if (update.Kind == CodexAppServerChatEventKind.TurnCompleted) complete.TrySetResult(update);
        };

        var id = await chat.StartTurnAsync(Request(), timeout.Token).WaitAsync(timeout.Token);
        var ended = await complete.Task.WaitAsync(timeout.Token);

        id.Should().Be("test-session");
        ended.ThreadId.Should().Be(id);
        chunks.Should().Equal("first", " second");
    }

    [TestMethod]
    public async Task Stop_targets_the_active_session_while_prompt_is_still_pending()
    {
        var script = SessionScript + Environment.NewLine + """
            Send-Text 'waiting'
            $cancel = Read-Request 'session/cancel'
            if ($cancel.params.sessionId -ne 'test-session' -or $null -ne $cancel.id) { throw 'Invalid cancel notification' }
            Reply $prompt @{ stopReason = 'cancelled' }
            while ($null -ne [Console]::ReadLine()) {}
            """;
        await using var client = new CodexAcpClient(new ScriptProcessFactory(script));
        using var chat = new CodexAppServerChatService(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<CodexAppServerChatEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventReceived += (_, update) =>
        {
            if (update.Kind == CodexAppServerChatEventKind.AssistantDelta) waiting.TrySetResult();
            if (update.Kind == CodexAppServerChatEventKind.TurnInterrupted) cancelled.TrySetResult(update);
        };

        var id = await chat.StartTurnAsync(Request(), timeout.Token).WaitAsync(timeout.Token);
        await waiting.Task.WaitAsync(timeout.Token);
        await chat.InterruptAsync(id, timeout.Token);

        (await cancelled.Task.WaitAsync(timeout.Token)).ThreadId.Should().Be(id);
    }

    [TestMethod]
    [DataRow("accept", "permit-once")]
    [DataRow("decline", "refuse-once")]
    public async Task Permission_responses_use_the_servers_request_and_option_identifiers(string decision, string optionId)
    {
        var script = SessionScript + Environment.NewLine + """
            Write-Message @{ jsonrpc = '2.0'; id = 'approval:77'; method = 'session/request_permission'; params = @{
                sessionId = 'test-session'
                toolCall = @{ toolCallId = 'tool-12'; title = 'Read project'; kind = 'read' }
                options = @(
                    @{ optionId = 'permit-always'; kind = 'allow_always'; name = 'Always allow' },
                    @{ optionId = 'permit-once'; kind = 'allow_once'; name = 'Allow once' },
                    @{ optionId = 'refuse-once'; kind = 'reject_once'; name = 'Deny' }
                )
            } }
            $response = ConvertFrom-Json ([Console]::ReadLine())
            if ($response.id -ne 'approval:77' -or $response.result.outcome.outcome -ne 'selected') { throw 'Incorrect permission response' }
            Send-Text $response.result.outcome.optionId
            Reply $prompt @{ stopReason = 'end_turn' }
            while ($null -ne [Console]::ReadLine()) {}
            """;
        await using var client = new CodexAcpClient(new ScriptProcessFactory(script));
        using var chat = new CodexAppServerChatService(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var permission = new TaskCompletionSource<CodexAppServerApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chosen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventReceived += (_, update) =>
        {
            if (update.Kind == CodexAppServerChatEventKind.ApprovalRequired) permission.TrySetResult(update.Approval!);
            if (update.Kind == CodexAppServerChatEventKind.AssistantDelta) chosen.TrySetResult(update.Text!);
        };

        var id = await chat.StartTurnAsync(Request(), timeout.Token).WaitAsync(timeout.Token);
        var request = await permission.Task.WaitAsync(timeout.Token);
        request.ThreadId.Should().Be(id);
        await chat.ResolveApprovalAsync(request.Id, decision, timeout.Token);

        (await chosen.Task.WaitAsync(timeout.Token)).Should().Be(optionId);
    }

    [TestMethod]
    public async Task History_maps_workspace_pagination_and_previews_the_session_without_resuming_it()
    {
        var script = HandshakeScript + Environment.NewLine + """
            $list = Read-Request 'session/list'
            if (-not [IO.Path]::IsPathRooted($list.params.cwd) -or $list.params.cursor -ne 'from-here') { throw 'Invalid session/list' }
            Reply $list @{ sessions = @(@{
                sessionId = 'test-session'; cwd = $list.params.cwd; title = 'Workspace notes'; updatedAt = '2026-01-01T12:34:56Z'
            }); nextCursor = 'next-page' }
            $read = Read-Request '_session/read'
            if ($read.params.sessionId -ne 'test-session') { throw 'Read the wrong session' }
            Write-Message @{ jsonrpc = '2.0'; method = 'session/update'; params = @{
                sessionId = 'test-session'; update = @{
                    sessionUpdate = 'user_message_chunk'; content = @{ type = 'text'; text = 'Question' }
                }
            } }
            Send-Text 'Answer'
            Reply $read @{}
            while ($null -ne [Console]::ReadLine()) {}
            """;
        await using var client = new CodexAcpClient(new ScriptProcessFactory(script));
        using var chat = new CodexAppServerChatService(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var liveMessages = new List<CodexAppServerChatEvent>();
        chat.EventReceived += (_, update) => liveMessages.Add(update);

        var page = await chat.ListHistoryAsync(Request(), "from-here", timeout.Token);
        var entry = page.Threads.Should().ContainSingle().Subject;
        entry.Id.Should().Be("test-session");
        entry.Title.Should().Be("Workspace notes");
        entry.UpdatedAt.Should().Be(new DateTimeOffset(2026, 1, 1, 12, 34, 56, TimeSpan.Zero));
        page.NextCursor.Should().Be("next-page");
        var messages = await chat.ReadHistoryAsync(Request(), entry.Id, timeout.Token);

        messages.Select(message => (message.Role, message.Content)).Should().Equal(("user", "Question"), ("assistant", "Answer"));
        liveMessages.Should().BeEmpty("replayed messages belong to the preview and not an active turn");
    }

    [TestMethod]
    public async Task A_rejected_prompt_fails_the_turn_and_releases_the_session_for_retry()
    {
        var script = SessionScript + Environment.NewLine + """
            Write-Message @{ jsonrpc = '2.0'; id = $prompt.id; error = @{ code = -32603; message = 'Retry this prompt' } }
            $retry = Read-Request 'session/prompt'
            if ($retry.params.sessionId -ne 'test-session') { throw 'Retry created another session' }
            Reply $retry @{ stopReason = 'end_turn' }
            while ($null -ne [Console]::ReadLine()) {}
            """;
        await using var client = new CodexAcpClient(new ScriptProcessFactory(script));
        using var chat = new CodexAppServerChatService(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var failed = new TaskCompletionSource<CodexAppServerChatEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<CodexAppServerChatEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventReceived += (_, update) =>
        {
            if (update.Kind == CodexAppServerChatEventKind.TurnFailed) failed.TrySetResult(update);
            if (update.Kind == CodexAppServerChatEventKind.TurnCompleted) completed.TrySetResult(update);
        };

        var id = await chat.StartTurnAsync(Request(), timeout.Token).WaitAsync(timeout.Token);
        var failure = await failed.Task.WaitAsync(timeout.Token);
        failure.Text.Should().Contain("Retry this prompt");
        await chat.StartTurnAsync(Request() with { ThreadId = id }, timeout.Token).WaitAsync(timeout.Token);
        var success = await completed.Task.WaitAsync(timeout.Token);

        success.ThreadId.Should().Be(id);
        success.TurnId.Should().NotBe(failure.TurnId);
    }

    [TestMethod]
    public async Task Unexpected_app_server_exit_finishes_the_turn_and_unlocks_mode_switching()
    {
        const string script = """
            [Console]::ReadLine() | Out-Null
            [Console]::Out.WriteLine('{"id":1,"result":{}}')
            [Console]::ReadLine() | Out-Null
            [Console]::ReadLine() | Out-Null
            [Console]::Out.WriteLine('{"id":2,"result":{"thread":{"id":"opened"}}}')
            [Console]::ReadLine() | Out-Null
            [Console]::Out.WriteLine('{"id":3,"result":{"turn":{"id":"running"}}}')
            [Console]::ReadLine() | Out-Null
            exit 1
            """;
        await using var client = new CodexAppServerClient(new ScriptProcessFactory(script));
        using var chat = new CodexAppServerChatService(client);
        using var state = new CodexChatSessionState(chat);
        var tab = new ChatTab(1) { IsBusy = true };
        state.StartingTab = tab;
        state.Tabs.Add(tab);
        var modes = new CodexChatModes([new ChatProvider("app-server", "App Server", "codex", true, true, true, chat, state)]);
        var failed = new TaskCompletionSource<CodexAppServerChatEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventReceived += (_, update) =>
        {
            if (update.Kind == CodexAppServerChatEventKind.TurnFailed) failed.TrySetResult(update);
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var thread = await chat.StartTurnAsync(Request(), timeout.Token).WaitAsync(timeout.Token);
        state.StartingTab = null;
        modes.CanSwitch.Should().BeFalse();

        // The fixture closes stdout when the next request arrives, after the turn was accepted.
        var pending = () => client.ListThreadsAsync(Environment.CurrentDirectory, null, timeout.Token);
        await pending.Should().ThrowAsync<Exception>();
        var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(4));

        error.ThreadId.Should().Be(thread);
        chat.HasActiveTurns.Should().BeFalse();
        tab.IsBusy.Should().BeFalse();
        modes.CanSwitch.Should().BeTrue();
    }

    [TestMethod]
    public async Task Permission_presents_the_actual_tool_location_command_and_network_scope()
    {
        var script = SessionScript + Environment.NewLine + """
            Write-Message @{ jsonrpc = '2.0'; id = 77; method = 'session/request_permission'; params = @{
                sessionId = 'test-session'
                toolCall = @{
                    toolCallId = 'tool-12'; title = 'Tool needs permission'; kind = 'execute'
                    locations = @(@{ path = 'D:\other-project\assets.json' })
                    content = @(@{ type = 'content'; content = @{ type = 'text'; text = 'Network access to packages.example.org via HTTPS' } })
                    rawInput = @{ command = 'dotnet restore'; cwd = 'D:\other-project'; networkApprovalContext = @{ host = 'packages.example.org'; protocol = 'https' } }
                }
                options = @(@{ optionId = 'yes'; kind = 'allow_once'; name = 'Allow once' })
            } }
            while ($null -ne [Console]::ReadLine()) {}
            """;
        await using var client = new CodexAcpClient(new ScriptProcessFactory(script));
        using var chat = new CodexAppServerChatService(client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var permission = new TaskCompletionSource<CodexAppServerApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.EventReceived += (_, update) =>
        {
            if (update.Kind == CodexAppServerChatEventKind.ApprovalRequired) permission.TrySetResult(update.Approval!);
        };

        await chat.StartTurnAsync(Request(), timeout.Token).WaitAsync(timeout.Token);
        var request = await permission.Task.WaitAsync(timeout.Token);
        var shown = string.Join("\n", request.Reason, request.Command, request.WorkingDirectory, request.GrantRoot);
        shown.Should().Contain(@"D:\other-project\assets.json");
        shown.Should().Contain("dotnet restore");
        shown.Should().Contain("packages.example.org");
        shown.Should().Contain(@"D:\other-project");
        request.WorkingDirectory.Should().NotBe(Environment.CurrentDirectory);
    }

    private static CodexChatRequest Request() =>
        new("Hello", Environment.CurrentDirectory, "codex-acp", null, null, false);

    private sealed class ScriptProcessFactory(string script) : ICodexAppServerProcessStartInfoFactory
    {
        public ProcessStartInfo Create(CodexAppServerOptions options)
        {
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            return start;
        }
    }
}

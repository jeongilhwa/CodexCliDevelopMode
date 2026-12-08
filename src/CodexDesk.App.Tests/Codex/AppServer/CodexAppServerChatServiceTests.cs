using System.Text.Json;
using System.Reflection;
using CodexDesk.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using CodexDesk.AppServer;
using CodexDesk.Models;
using CodexDesk.Services;
using FluentAssertions;

namespace CodexDesk.Tests.Codex.AppServer;

[TestClass]
public sealed class CodexAppServerChatServiceTests
{
    [TestMethod]
    public async Task HistoryListsWorkspaceReadsMessagesAndContinuesOriginalThread()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        var settings = Request() with { Prompt = string.Empty };

        var page = await service.ListHistoryAsync(settings, "previous-page");
        page.Threads.Select(thread => thread.Title).Should().Equal("Named thread", "Preview");
        page.NextCursor.Should().Be("next-page");
        var messages = await service.ReadHistoryAsync(settings, page.Threads[0].Id);
        messages.Select(message => (message.Role, message.Content)).Should().Equal(
            ("user", "First" + Environment.NewLine + "Second"), ("assistant", "Reply"));
        messages[0].Timestamp.Should().Be(DateTimeOffset.FromUnixTimeSeconds(123));
        await service.StartTurnAsync(Request(page.Threads[0].Id));
        client.Calls.Should().Equal("process/start", @"thread/list:D:\workspace:previous-page",
            "thread/read:existing", "thread/resume:existing", "turn/start:existing:Hello");
    }

    [TestMethod]
    public async Task OpeningHistoryPreservesDraftAndReusesPreviouslyOpenedTab()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var home = await renderer.MountAsync();
        var state = services.GetRequiredService<CodexChatSessionState>();
        var draft = state.Tabs.Single();
        draft.DraftMessage = "unsent";
        var thread = new CodexHistoryThread("existing", "Named thread", DateTimeOffset.UnixEpoch);

        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "OpenHistoryAsync"));
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "OpenHistoryThreadAsync", thread));
        var restored = state.Tabs.Single(tab => tab.Id == state.ActiveTabId);
        restored.ThreadId.Should().Be("existing");
        restored.Messages.Last().Content.Should().Be("Reply");
        draft.DraftMessage.Should().Be("unsent");

        state.ActiveTabId = draft.Id;
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "OpenHistoryAsync"));
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "OpenHistoryThreadAsync", thread));
        state.Tabs.Should().HaveCount(2);
        state.ActiveTabId.Should().Be(restored.Id);
        client.Calls.Count(call => call == "thread/read:existing").Should().Be(1);
    }

    [TestMethod]
    public async Task EditedRoslynDraftStaysUntilUserLoadsIncomingDraft()
    {
        using var service = new CodexAppServerChatService(new FakeClient());
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var editor = await renderer.MountEditorAsync();
        await renderer.InvokeEditorEventAsync(editor, "textarea", "oninput", new ChangeEventArgs { Value = "manual edit" });
        await renderer.Dispatcher.InvokeAsync(() => services.GetRequiredService<RoslynDraftStore>().Publish("incoming draft"));

        (await renderer.ReadTextAreaAsync(editor)).Should().Be("manual edit");
        await renderer.InvokeEditorEventAsync(editor, "button", "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs(), "받은 초안 불러오기");

        (await renderer.ReadTextAreaAsync(editor)).Should().Be("incoming draft");
    }

    [TestMethod]
    public async Task BackgroundRoslynDraftReachesOpenAndReopenedEditor()
    {
        using var service = new CodexAppServerChatService(new FakeClient());
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var home = new Home();
        SetProperty(home, "Modes", services.GetRequiredService<CodexChatModes>());
        SetProperty(home, "CodexCli", new CodexInteractiveChatService());
        SetProperty(home, "RoslynDrafts", services.GetRequiredService<RoslynDraftStore>());
        var tab = new ChatTab(1);
        services.GetRequiredService<CodexChatSessionState>().Tabs.Add(tab);
        var editor = await renderer.MountEditorAsync();
        var navigation = services.GetRequiredService<WorkspaceNavigationService>();
        SetProperty(home, "WorkspaceNavigation", navigation);
        navigation.Request(WorkspaceDestination.Browser);
        var directory = Directory.CreateTempSubdirectory("roslyn-editor-");
        try
        {
            const string source = "public sealed class GeneratedCalendar { }";
            var response = JsonSerializer.Serialize(new
            {
                type = "item.completed",
                item = new { type = "agent_message", text = $"```csharp\n{source}\n```" }
            });
            var command = Path.Combine(directory.FullName, "fake-codex.cmd");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "response.json"), response);
            await File.WriteAllLinesAsync(command, ["@echo off", "more >nul", "type response.json", "exit /b 0"]);
            SetProperty(home, "WorkspacePath", directory.FullName);
            SetProperty(home, "CommandPath", command);
            await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "GenerateRoslynDraftAsync", tab, "Add calendar", CancellationToken.None));

            tab.RoslynSource.Should().Be(source);
            tab.Messages.Should().Contain(message => message.Role == "assistant" && !message.IsError);
            navigation.CurrentDestination.Should().Be(WorkspaceDestination.Browser);
            (await renderer.ReadTextAreaAsync(editor)).Should().Be(source);
            var reopenedEditor = await renderer.MountEditorAsync();
            (await renderer.ReadTextAreaAsync(reopenedEditor)).Should().Be(source);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public async Task Chat_page_remount_keeps_tabs_and_receives_events_while_unmounted()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var firstHome = await renderer.MountAsync();
        var tab = GetProperty(firstHome, "ActiveTab");
        SetProperty(tab, "ThreadId", "thread-1");
        SetProperty(tab, "IsBusy", true);
        SetProperty(tab, "DraftMessage", "unfinished draft");

        await renderer.Dispatcher.InvokeAsync(firstHome.Dispose);
        client.Notify("item/agentMessage/delta", new { threadId = "thread-1", turnId = "turn-1", delta = "Still working" });
        await renderer.Dispatcher.InvokeAsync(() => { });

        var secondHome = await renderer.MountAsync();
        var restoredTab = GetProperty(secondHome, "ActiveTab");
        restoredTab.Should().BeSameAs(tab);
        GetProperty(restoredTab, "DraftMessage").Should().Be("unfinished draft");
        ((IList<ChatMessage>)GetProperty(restoredTab, "Messages"))
            .Should().Contain(m => m.Role == "assistant" && m.Content == "Still working");
        client.Calls.Should().NotContain(c => c.StartsWith("turn/interrupt:", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ResolveApprovalAsync_rejection_from_the_chat_modal_should_decline_without_starting_another_turn()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var home = await renderer.MountAsync();
        var tab = GetProperty(home, "ActiveTab");
        SetProperty(tab, "ThreadId", "thread-1");
        SetProperty(tab, "IsBusy", true);

        client.Request(42, "item/commandExecution/requestApproval", new { threadId = "thread-1", turnId = "turn-1", reason = "Run validation", command = "dotnet test" });
        await renderer.Dispatcher.InvokeAsync(() => { });
        GetProperty(tab, "IsApprovalModalOpen").Should().Be(true);

        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "RejectApprovalAsync"));

        client.Responses.Should().ContainSingle();
        client.Responses[0].Id.Should().Be(42);
        client.Responses[0].Result.GetRawText().Should().Be("{\"decision\":\"decline\"}");
        client.Calls.Should().BeEmpty("rejecting an approval must not start a chat turn or process");
        GetProperty(tab, "IsBusy").Should().Be(true, "the original turn continues until a terminal event");
        GetProperty(tab, "IsApprovalModalOpen").Should().Be(false);
    }

    [TestMethod]
    public async Task Chat_send_should_stream_into_one_message_and_stop_through_the_existing_thread()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var home = await renderer.MountAsync();
        var tab = GetProperty(home, "ActiveTab");
        SetProperty(tab, "DraftMessage", "Hello");
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "SendAsync"));

        client.Calls.Should().Contain("turn/start:thread-new:Hello");
        GetProperty(tab, "IsBusy").Should().Be(true);
        client.Notify("item/agentMessage/delta", new { threadId = "thread-new", turnId = "turn-new", itemId = "message-1", delta = "Hello " });
        client.Notify("item/agentMessage/delta", new { threadId = "thread-new", turnId = "turn-new", itemId = "message-1", delta = "world" });
        await renderer.Dispatcher.InvokeAsync(() => { });

        var messages = (IList<ChatMessage>)GetProperty(tab, "Messages");
        messages.Where(m => m.Role == "assistant").Should().ContainSingle().Which.Content.Should().Be("Hello world");
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "CancelRun"));
        client.Calls.Last().Should().Be("turn/interrupt:thread-new:turn-new");
        GetProperty(tab, "IsBusy").Should().Be(true, "Stop waits for server confirmation");
        client.Notify("turn/completed", new { threadId = "thread-new", turn = new { id = "turn-new", status = "interrupted" } });
        await renderer.Dispatcher.InvokeAsync(() => { });

        GetProperty(tab, "IsBusy").Should().Be(false);
        messages.Should().Contain(m => m.Role == "system" && m.Content.Contains("interrupted"));
    }

    [TestMethod]
    public async Task Chat_status_should_follow_app_server_work_and_approval_events()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var home = await renderer.MountAsync();
        var tab = GetProperty(home, "ActiveTab");
        SetProperty(tab, "DraftMessage", "Check the project");
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "SendAsync"));

        client.Notify("item/started", new { threadId = "thread-new", turnId = "turn-new", item = new { id = "command-1", type = "commandExecution", command = "dotnet test" } });
        await renderer.Dispatcher.InvokeAsync(() => { });
        GetProperty(tab, "ActivityText").Should().Be("명령 실행 중: dotnet test");

        client.Notify("item/completed", new { threadId = "thread-new", turnId = "turn-new", item = new { id = "command-1", type = "commandExecution", status = "completed" } });
        client.Notify("item/reasoning/summaryTextDelta", new { threadId = "thread-new", turnId = "turn-new", itemId = "reason-1", delta = "Checking results" });
        await renderer.Dispatcher.InvokeAsync(() => { });
        GetProperty(tab, "ActivityText").Should().Be("생각 정리 중");

        client.Request(54, "item/fileChange/requestApproval", new { threadId = "thread-new", turnId = "turn-new", itemId = "file-1", reason = "Edit source" });
        await renderer.Dispatcher.InvokeAsync(() => { });
        GetProperty(tab, "ActivityText").Should().Be("권한 승인 대기 중");
        GetProperty(tab, "IsApprovalModalOpen").Should().Be(true);

        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "SelectApprovalOptionAsync", "accept"));
        client.Responses.Should().ContainSingle();
        client.Responses[0].Result.GetProperty("decision").GetString().Should().Be("accept");

        client.Notify("item/agentMessage/delta", new { threadId = "thread-new", turnId = "turn-new", itemId = "message-1", delta = "Done" });
        await renderer.Dispatcher.InvokeAsync(() => { });
        GetProperty(tab, "ActivityText").Should().Be("답변 작성 중");

        client.Notify("turn/completed", new { threadId = "thread-new", turn = new { id = "turn-new", status = "completed" } });
        await renderer.Dispatcher.InvokeAsync(() => { });
        GetProperty(tab, "IsBusy").Should().Be(false);
        GetProperty(tab, "ActivityText").Should().Be(string.Empty);
    }

    [TestMethod]
    public async Task Chat_approval_acceptance_and_failure_should_update_the_modal_and_transcript()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        using var services = ChatServices(service);
        await using var renderer = new ChatRenderer(services);
        var home = await renderer.MountAsync();
        var tab = GetProperty(home, "ActiveTab");
        SetProperty(tab, "DraftMessage", "Hello");
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "SendAsync"));
        client.Request(99, "item/fileChange/requestApproval", new { threadId = "thread-new", turnId = "turn-new", itemId = "file-1", reason = "Edit source" });
        await renderer.Dispatcher.InvokeAsync(() => { });
        GetProperty(tab, "IsApprovalModalOpen").Should().Be(true);
        await renderer.Dispatcher.InvokeAsync(() => InvokeHomeAsync(home, "SelectApprovalOptionAsync", "accept"));

        client.Responses.Should().ContainSingle();
        client.Responses[0].Result.GetProperty("decision").GetString().Should().Be("accept");
        GetProperty(tab, "IsApprovalModalOpen").Should().Be(false);
        client.Notify("turn/completed", new { threadId = "thread-new", turn = new { id = "turn-new", status = "failed", error = new { message = "Model unavailable" } } });
        await renderer.Dispatcher.InvokeAsync(() => { });

        GetProperty(tab, "IsBusy").Should().Be(false);
        ((IList<ChatMessage>)GetProperty(tab, "Messages")).Should().Contain(m => m.IsError && m.Content == "Model unavailable");
        client.Calls.Count(c => c.StartsWith("turn/start:")).Should().Be(1);
    }

    [TestMethod]
    public async Task New_requests_should_start_one_process_and_keep_threads_available_for_follow_up_turns()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        var events = Collect(service);

        var threadId = await service.StartTurnAsync(Request());
        await service.StartTurnAsync(Request(threadId));

        threadId.Should().Be("thread-new");
        client.Calls.Should().Equal("process/start", "thread/start:gpt-test", "turn/start:thread-new:Hello", "turn/start:thread-new:Hello");
        client.Options!.CommandPath.Should().Be("codex-test");
        client.Options.WorkspacePath.Should().Be("D:\\workspace");
        events.Should().Contain(e => e.Kind == CodexAppServerChatEventKind.ThreadReady && e.ThreadId == "thread-new");
        events.Should().Contain(e => e.Kind == CodexAppServerChatEventKind.TurnStarted && e.TurnId == "turn-new");
    }

    [TestMethod]
    public async Task New_threads_should_register_browser_tools_for_codex()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client, new FakeBrowserAutomation());

        await service.StartTurnAsync(Request());

        client.DynamicTools.Should().NotBeNull();
        client.DynamicTools!.Select(tool => tool.Name).Should().BeEquivalentTo(
            "browser_navigate", "browser_search", "browser_read_page",
            "browser_screenshot", "browser_click_at",
            "browser_type_focused", "browser_scroll",
            "network_capture_start", "network_capture_stop", "network_capture_list");
        client.DynamicTools.Should().OnlyContain(tool =>
            !string.IsNullOrWhiteSpace(tool.Description) &&
            tool.InputSchema.ValueKind == JsonValueKind.Object);
    }

    [TestMethod]
    public async Task Feature_draft_tool_is_registered_and_compiles_through_the_active_thread()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client, new FakeBrowserAutomation(), new RoslynFeatureCompiler());
        await service.StartTurnAsync(Request());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        client.DynamicTools.Should().Contain(tool => tool.Name == "feature_compile_draft");
        client.Request(72, "item/tool/call", new
        {
            threadId = "thread-new", turnId = "turn-new", tool = "feature_compile_draft",
            arguments = new { source = "public static class Feature { public static string Run(string input) => input.Trim(); }" }
        });

        var response = await client.WaitForResponseAsync(timeout.Token);
        response.Id.Should().Be(72);
        response.Result.GetProperty("success").GetBoolean().Should().BeTrue();
        response.Result.GetProperty("contentItems")[0].GetProperty("text").GetString().Should().Contain("Feature draft compiled.");
    }

    [TestMethod]
    public async Task Browser_tool_requests_should_dispatch_arguments_and_return_correlated_results()
    {
        var client = new FakeClient();
        var browser = new FakeBrowserAutomation { Result = new BrowserToolResult(true, "Opened Naver search results") };
        using var service = new CodexAppServerChatService(client, browser);
        await service.StartTurnAsync(Request());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        client.Request(71, "item/tool/call", new
        {
            threadId = "thread-new", turnId = "turn-new", tool = "browser_search",
            arguments = new { engine = "naver", query = "사탕" }
        });
        var response = await client.WaitForResponseAsync(timeout.Token);

        browser.Calls.Should().ContainSingle();
        browser.Calls[0].Tool.Should().Be("browser_search");
        browser.Calls[0].Arguments.GetProperty("engine").GetString().Should().Be("naver");
        browser.Calls[0].Arguments.GetProperty("query").GetString().Should().Be("사탕");
        response.Id.Should().Be(71);
        response.Result.GetProperty("success").GetBoolean().Should().BeTrue();
        response.Result.GetProperty("contentItems")[0].GetProperty("type").GetString().Should().Be("inputText");
        response.Result.GetProperty("contentItems")[0].GetProperty("text").GetString().Should().Be("Opened Naver search results");
    }

    [TestMethod]
    public async Task Screenshot_tool_returns_image_content_after_status_text()
    {
        var client = new FakeClient();
        const string imageUrl = "data:image/png;base64,iVBORw0KGgo=";
        var browser = new FakeBrowserAutomation
        {
            Result = new BrowserToolResult(true, "Screenshot 320 by 180", ImageUrl: imageUrl)
        };
        using var service = new CodexAppServerChatService(client, browser);
        await service.StartTurnAsync(Request());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        client.Request(75, "item/tool/call", new
        {
            threadId = "thread-new", turnId = "turn-new", tool = "browser_screenshot", arguments = new { }
        });
        var response = await client.WaitForResponseAsync(timeout.Token);

        browser.Calls.Should().ContainSingle();
        browser.Calls[0].Tool.Should().Be("browser_screenshot");
        response.Id.Should().Be(75);
        response.Result.GetProperty("success").GetBoolean().Should().BeTrue();
        var content = response.Result.GetProperty("contentItems");
        content.GetArrayLength().Should().Be(2);
        content[0].GetProperty("type").GetString().Should().Be("inputText");
        content[0].GetProperty("text").GetString().Should().Be("Screenshot 320 by 180");
        content[1].GetProperty("type").GetString().Should().Be("inputImage");
        content[1].GetProperty("imageUrl").GetString().Should().Be(imageUrl);
    }

    [TestMethod]
    public async Task Capture_tool_execution_should_report_verified_usage_without_exposing_request_data()
    {
        var client = new FakeClient();
        var browser = new FakeBrowserAutomation
        {
            Result = new BrowserToolResult(true, "Total: 7 retained requests\nAuthorization: private-value", CaptureCount: 7)
        };
        using var service = new CodexAppServerChatService(client, browser);
        var events = new List<CodexAppServerChatEvent>();
        service.EventReceived += (_, notification) => events.Add(notification);
        await service.StartTurnAsync(Request());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        client.Request(74, "item/tool/call", new
        {
            threadId = "thread-new", turnId = "turn-new", tool = "network_capture_list",
            arguments = new { }
        });
        await client.WaitForResponseAsync(timeout.Token);

        var usage = events.Should().ContainSingle(e => e.Kind == CodexAppServerChatEventKind.CaptureToolResult).Which;
        usage.Text.Should().Contain("7").And.Contain("network_capture_list");
        usage.Text.Should().NotContain("private-value");
    }

    [TestMethod]
    public async Task Unknown_browser_tool_should_fail_without_controlling_the_browser()
    {
        var client = new FakeClient();
        var browser = new FakeBrowserAutomation();
        using var service = new CodexAppServerChatService(client, browser);
        await service.StartTurnAsync(Request());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        client.Request(72, "item/tool/call", new
        {
            threadId = "thread-new", turnId = "turn-new", tool = "browser_delete_cookies",
            arguments = new { }
        });
        var response = await client.WaitForResponseAsync(timeout.Token);

        browser.Calls.Should().BeEmpty();
        response.Id.Should().Be(72);
        response.Result.GetProperty("success").GetBoolean().Should().BeFalse();
    }

    [TestMethod]
    public async Task Interrupting_a_turn_should_cancel_its_active_browser_tool()
    {
        var client = new FakeClient();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken browserToken = default;
        var browser = new FakeBrowserAutomation
        {
            Handler = async (_, _, token) =>
            {
                browserToken = token;
                started.TrySetResult();
                await release.Task; // Native operations can continue after cancellation.
                return new BrowserToolResult(true, "read");
            }
        };
        using var service = new CodexAppServerChatService(client, browser);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await service.StartTurnAsync(Request());

        try
        {
            client.Request(73, "item/tool/call", new
            {
                threadId = "thread-new", turnId = "turn-new", tool = "browser_read_page",
                arguments = new { }
            });
            await started.Task.WaitAsync(timeout.Token);
            browserToken.CanBeCanceled.Should().BeTrue();

            await service.InterruptAsync("thread-new");
            browserToken.IsCancellationRequested.Should().BeTrue();

            var response = await client.WaitForResponseAsync(timeout.Token);
            response.Id.Should().Be(73);
            response.Result.GetProperty("success").GetBoolean().Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestMethod]
    public async Task Saved_threads_should_resume_before_sending_the_prompt()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);

        var threadId = await service.StartTurnAsync(Request("thread-saved"));

        threadId.Should().Be("thread-saved");
        client.Calls.Should().Equal("process/start", "thread/resume:thread-saved", "turn/start:thread-saved:Hello");
    }

    [TestMethod]
    [DataRow("item/agentMessage/delta")]
    [DataRow("agentMessage/delta")]
    public void Assistant_deltas_should_retain_thread_turn_and_incremental_text(string method)
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        var events = Collect(service);

        client.Notify(method, new { threadId = "thread-1", turnId = "turn-1", itemId = "message-1", delta = "Hello " });
        client.Notify(method, new { threadId = "thread-1", turnId = "turn-1", itemId = "message-1", delta = "world" });

        events.Select(e => e.Text).Should().Equal("Hello ", "world");
        events.Should().OnlyContain(e => e.Kind == CodexAppServerChatEventKind.AssistantDelta && e.ThreadId == "thread-1" && e.TurnId == "turn-1");
    }

    [TestMethod]
    [DataRow("completed", CodexAppServerChatEventKind.TurnCompleted)]
    [DataRow("failed", CodexAppServerChatEventKind.TurnFailed)]
    [DataRow("interrupted", CodexAppServerChatEventKind.TurnInterrupted)]
    public void Terminal_turn_status_should_be_reported_to_the_ui(string status, CodexAppServerChatEventKind expected)
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        var events = Collect(service);

        client.Notify("turn/completed", new { threadId = "thread-1", turn = new { id = "turn-1", status, error = status == "failed" ? new { message = "Model unavailable" } : null } });

        events.Should().ContainSingle().Which.Should().BeEquivalentTo(new CodexAppServerChatEvent(expected, "thread-1", "turn-1", status == "failed" ? "Model unavailable" : null));
    }

    [TestMethod]
    public async Task Stop_during_turn_start_should_interrupt_once_as_soon_as_the_turn_id_arrives()
    {
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeClient { PendingTurnStart = pending };
        using var service = new CodexAppServerChatService(client);
        using var startup = new CancellationTokenSource();
        var start = service.StartTurnAsync(Request(), startup.Token);
        startup.Cancel();

        var stop = service.InterruptAsync("thread-new");
        stop.IsCompleted.Should().BeFalse();
        client.Notify("turn/started", new { threadId = "thread-new", turn = new { id = "pending-turn" } });
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        pending.SetResult(JsonSerializer.SerializeToElement(new { turn = new { id = "pending-turn" } }));
        await start;

        client.Calls.Count(call => call == "turn/interrupt:thread-new:pending-turn").Should().Be(1);
    }

    [TestMethod]
    public async Task Interrupt_should_target_the_existing_thread_without_starting_another_process()
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        await service.StartTurnAsync(Request());

        await service.InterruptAsync("thread-new");

        client.Calls.Should().Equal("process/start", "thread/start:gpt-test", "turn/start:thread-new:Hello", "turn/interrupt:thread-new:turn-new");
    }

    [TestMethod]
    [DataRow("commandExecution/requestApproval", CodexAppServerApprovalKind.CommandExecution)]
    [DataRow("item/commandExecution/requestApproval", CodexAppServerApprovalKind.CommandExecution)]
    [DataRow("fileChange/requestApproval", CodexAppServerApprovalKind.FileChange)]
    [DataRow("item/fileChange/requestApproval", CodexAppServerApprovalKind.FileChange)]
    public void Approval_requests_should_expose_the_original_id_and_modal_details(string method, CodexAppServerApprovalKind kind)
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        var events = Collect(service);

        client.Request(42, method, new { threadId = "thread-1", turnId = "turn-1", itemId = "item-1", reason = "Run validation", command = "dotnet test", cwd = "D:\\workspace", grantRoot = "D:\\workspace" });

        var notification = events.Should().ContainSingle().Subject;
        notification.Kind.Should().Be(CodexAppServerChatEventKind.ApprovalRequired);
        var approval = notification.Approval!;
        approval.Id.Should().Be("42");
        approval.RequestId.Should().Be(42);
        approval.Kind.Should().Be(kind);
        approval.ThreadId.Should().Be("thread-1");
        approval.TurnId.Should().Be("turn-1");
        approval.ItemId.Should().Be("item-1");
        approval.Reason.Should().Be("Run validation");
        approval.Command.Should().Be("dotnet test");
        approval.WorkingDirectory.Should().Be("D:\\workspace");
        approval.GrantRoot.Should().Be("D:\\workspace");
    }

    [TestMethod]
    [DataRow("accept", "accept")]
    [DataRow("reject", "decline")]
    [DataRow("decline", "decline")]
    public async Task Approval_decisions_should_answer_the_original_server_request(string decision, string expected)
    {
        var client = new FakeClient();
        using var service = new CodexAppServerChatService(client);
        var events = Collect(service);
        client.Request(42, "fileChange/requestApproval", new { threadId = "thread-1", turnId = "turn-1", itemId = "item-1" });

        await service.ResolveApprovalAsync("42", decision);

        client.Responses.Should().ContainSingle();
        client.Responses[0].Id.Should().Be(42);
        client.Responses[0].Result.GetProperty("decision").GetString().Should().Be(expected);
        events.Last().Kind.Should().Be(CodexAppServerChatEventKind.ApprovalResolved);
        events.Last().Approval!.Id.Should().Be("42");
        await service.Invoking(s => s.ResolveApprovalAsync("42", decision)).Should().ThrowAsync<InvalidOperationException>();
    }

    [TestMethod]
    public async Task A_failed_approval_response_should_remain_available_to_retry()
    {
        var client = new FakeClient { ResponseFailure = new IOException("Write failed") };
        using var service = new CodexAppServerChatService(client);
        var events = Collect(service);
        client.Request(42, "commandExecution/requestApproval", new { threadId = "thread-1", turnId = "turn-1" });

        await service.Invoking(s => s.ResolveApprovalAsync("42", "accept")).Should().ThrowAsync<IOException>();
        events.Should().NotContain(e => e.Kind == CodexAppServerChatEventKind.ApprovalResolved);
        client.ResponseFailure = null;
        await service.ResolveApprovalAsync("42", "accept");

        events.Last().Kind.Should().Be(CodexAppServerChatEventKind.ApprovalResolved);
    }

    [TestMethod]
    public async Task Startup_or_turn_failures_should_be_reported_and_propagated()
    {
        var client = new FakeClient { TurnFailure = new InvalidOperationException("Server refused turn") };
        using var service = new CodexAppServerChatService(client);
        var events = Collect(service);

        await service.Invoking(s => s.StartTurnAsync(Request())).Should().ThrowAsync<InvalidOperationException>();

        events.Last().Should().BeEquivalentTo(new CodexAppServerChatEvent(CodexAppServerChatEventKind.TurnFailed, "thread-new", Text: "Server refused turn"));
    }

    [TestMethod]
    public void Dispose_should_unsubscribe_without_disposing_the_shared_client()
    {
        var client = new FakeClient();
        var service = new CodexAppServerChatService(client);
        var events = Collect(service);

        service.Dispose();
        client.Notify("agentMessage/delta", new { threadId = "thread-1", delta = "late" });

        events.Should().BeEmpty();
        client.Disposed.Should().BeFalse();
    }

    [TestMethod]
    public async Task Settings_selector_switches_the_rendered_chat_and_restores_each_providers_draft()
    {
        using var first = new CodexAppServerChatService(new FakeClient());
        using var second = new CodexAppServerChatService(new FakeClient());
        using var services = ChatServices(first, second);
        await using var renderer = new ChatRenderer(services);
        await renderer.MountAsync();
        var id = renderer.HomeId;

        await renderer.InvokeEditorEventAsync(id, "textarea", "oninput", new ChangeEventArgs { Value = "app server draft" });
        await renderer.InvokeEditorEventAsync(id, "button", "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs(), "설정");
        await renderer.InvokeEditorEventAsync(id, "select", "onchange", new ChangeEventArgs { Value = "acp" }, "ACP");
        (await renderer.ReadTextAreaAsync(id)).Should().BeNullOrEmpty();
        await renderer.InvokeEditorEventAsync(id, "textarea", "oninput", new ChangeEventArgs { Value = "acp draft" });

        await renderer.InvokeEditorEventAsync(id, "select", "onchange", new ChangeEventArgs { Value = "app-server" }, "ACP");
        (await renderer.ReadTextAreaAsync(id)).Should().Be("app server draft");
        await renderer.InvokeEditorEventAsync(id, "select", "onchange", new ChangeEventArgs { Value = "acp" }, "ACP");
        (await renderer.ReadTextAreaAsync(id)).Should().Be("acp draft");
    }

    [TestMethod]
    public async Task Busy_status_and_transcript_identify_the_selected_chat_mode()
    {
        var appServer = new FakeClient();
        var acp = new FakeClient();
        using var first = new CodexAppServerChatService(appServer);
        using var second = new CodexAppServerChatService(acp);
        using var services = ChatServices(first, second);
        await using var renderer = new ChatRenderer(services);
        await renderer.MountAsync();
        var id = renderer.HomeId;

        await renderer.InvokeEditorEventAsync(id, "button", "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs(), "설정");
        foreach (var (mode, displayName, client) in new[] { ("acp", "ACP", acp), ("app-server", "App Server", appServer) })
        {
            await renderer.InvokeEditorEventAsync(id, "select", "onchange", new ChangeEventArgs { Value = mode }, "ACP");
            await renderer.InvokeEditorEventAsync(id, "textarea", "oninput", new ChangeEventArgs { Value = "hello" });
            await renderer.InvokeEditorEventAsync(id, "button", "onclick", new Microsoft.AspNetCore.Components.Web.MouseEventArgs(), "Send");

            var expected = displayName + " 작업 중";
            (await renderer.ReadSectionTextAsync(id, "desktop-status-card")).Should().Contain(expected);
            (await renderer.ReadSectionTextAsync(id, "loading-message")).Should().Contain(expected);
            await renderer.Dispatcher.InvokeAsync(() => client.Notify("turn/completed", new
            {
                threadId = "thread-new", turn = new { id = "turn-new", status = "completed" }
            }));
        }
    }

    private static CodexChatRequest Request(string? threadId = null) => new("Hello", "D:\\workspace", "codex-test", "gpt-test", threadId, true);

    private static object GetProperty(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
    private static void SetProperty(object target, string name, object value) => target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
    private static Task InvokeHomeAsync(Home home, string name, params object[] args) => (Task)typeof(Home).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(home, args)!;

    private static ServiceProvider ChatServices(CodexAppServerChatService service, CodexAppServerChatService? second = null)
    {
        var services = new ServiceCollection().AddLogging()
        .AddSingleton<IChatBackend>(service).AddSingleton<CodexChatSessionState>()
        .AddSingleton<IChatProvider>(sp => new ChatProvider("app-server", "App Server", "codex", true, true, true, service, sp.GetRequiredService<CodexChatSessionState>()))
        .AddSingleton<CodexChatModes>().AddSingleton<CodexInteractiveChatService>()
        .AddSingleton<RoslynDraftStore>().AddSingleton<WorkspaceNavigationService>().AddSingleton<WorkspaceMenu>()
        .AddSingleton<CodexPromptMacroService>().AddSingleton<BrowserStateService>()
        .AddSingleton<IJSRuntime, UnusedJsRuntime>();
        if (second is not null)
        {
            services.AddSingleton<IChatProvider>(_ => new ChatProvider("acp", "ACP", "codex-acp", false, false, false,
                second, new CodexChatSessionState(second)));
        }

        return services.BuildServiceProvider();
    }

#pragma warning disable BL0006 // Test renderer hosts the real Razor component without a native MAUI window.
    private sealed class ChatRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Microsoft.AspNetCore.Components.Dispatcher Dispatcher { get; } = Microsoft.AspNetCore.Components.Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public Task<int> MountEditorAsync() => Dispatcher.InvokeAsync(async () =>
        {
            var id = AssignRootComponentId(InstantiateComponent(typeof(RuntimeMenu)));
            await RenderRootComponentAsync(id);
            return id;
        });

        public Task<string> ReadSectionTextAsync(int id, string cssClass) => Dispatcher.InvokeAsync(() =>
        {
            var frames = GetCurrentRenderTreeFrames(id);
            var index = Enumerable.Range(0, frames.Count).Single(i =>
                frames.Array[i].FrameType == RenderTreeFrameType.Element &&
                frames.Array.Skip(i + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute)
                    .Any(frame => frame.AttributeName == "class" && frame.AttributeValue is string value && value.Split(' ').Contains(cssClass)));
            return string.Concat(frames.Array.Skip(index + 1).Take(frames.Array[index].ElementSubtreeLength - 1).Select(frame =>
                frame.FrameType switch
                {
                    RenderTreeFrameType.Text => frame.TextContent,
                    RenderTreeFrameType.Markup => System.Net.WebUtility.HtmlDecode(frame.MarkupContent),
                    _ => null
                }));
        });

        public Task<string?> ReadTextAreaAsync(int componentId) => Dispatcher.InvokeAsync(() =>
        {
            var frames = GetCurrentRenderTreeFrames(componentId);
            var textarea = frames.Array.Take(frames.Count).Single(frame =>
                frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "textarea");
            var index = Array.IndexOf(frames.Array, textarea);
            return (string?)frames.Array.Skip(index + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute)
                .Single(frame => frame.AttributeName == "value").AttributeValue;
        });
        public Task InvokeEditorEventAsync(int id, string element, string eventName, EventArgs args, string? text = null) => Dispatcher.InvokeAsync(async () =>
        {
            var frames = GetCurrentRenderTreeFrames(id);
            var index = Enumerable.Range(0, frames.Count).Single(i =>
                frames.Array[i].FrameType == RenderTreeFrameType.Element && frames.Array[i].ElementName == element &&
                (text == null || frames.Array.Skip(i + 1).Take(frames.Array[i].ElementSubtreeLength - 1)
                    .Any(frame => frame.FrameType switch
                    {
                        RenderTreeFrameType.Text => frame.TextContent.Contains(text, StringComparison.Ordinal),
                        RenderTreeFrameType.Markup => System.Net.WebUtility.HtmlDecode(frame.MarkupContent).Contains(text, StringComparison.Ordinal),
                        _ => false
                    })));
            var handler = frames.Array.Skip(index + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute)
                .Single(frame => frame.AttributeName == eventName);
            await DispatchEventAsync(handler.AttributeEventHandlerId, null, args);
        });

        public int HomeId { get; private set; }

        public Task<Home> MountAsync() => Dispatcher.InvokeAsync(async () =>
        {
            var home = (Home)InstantiateComponent(typeof(Home));
            HomeId = AssignRootComponentId(home);
            await RenderRootComponentAsync(HomeId);
            return home;
        });
    }
#pragma warning restore BL0006

    private sealed class UnusedJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotSupportedException();
    }

    private static List<CodexAppServerChatEvent> Collect(CodexAppServerChatService service)
    {
        var events = new List<CodexAppServerChatEvent>();
        service.EventReceived += (_, notification) => events.Add(notification);
        return events;
    }

    private sealed class FakeClient : ICodexAppServerClient
    {
        public event EventHandler<CodexAppServerEvent>? EventReceived;
        public event EventHandler<CodexAppServerServerRequest>? ServerRequestReceived;
        public bool IsRunning { get; private set; }
        public bool Disposed { get; private set; }
        public CodexAppServerOptions? Options { get; private set; }
        public List<string> Calls { get; } = [];
        public List<(long Id, JsonElement Result)> Responses { get; } = [];
        public IReadOnlyList<CodexDynamicToolSpec>? DynamicTools { get; private set; }
        private readonly TaskCompletionSource<(long Id, JsonElement Result)> _responseReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<JsonElement>? PendingTurnStart { get; set; }
        public Exception? TurnFailure { get; set; }
        public Exception? ResponseFailure { get; set; }

        public Task<JsonElement> ListThreadsAsync(string workspace, string? cursor, CancellationToken cancellationToken = default)
        {
            Calls.Add($"thread/list:{workspace}:{cursor}");
            return Task.FromResult(JsonSerializer.Deserialize<JsonElement>("""
                {"data":[{"id":"existing","name":"Named thread","preview":"First","updatedAt":444},
                         {"id":"second","preview":"Preview","updatedAt":333}],"nextCursor":"next-page"}
                """));
        }

        public Task<JsonElement> ReadThreadAsync(string threadId, CancellationToken cancellationToken = default)
        {
            Calls.Add($"thread/read:{threadId}");
            return Task.FromResult(JsonSerializer.Deserialize<JsonElement>("""
                {"thread":{"id":"existing","createdAt":123,"turns":[{"items":[
                    {"type":"userMessage","content":[{"type":"text","text":"First"},{"type":"text","text":"Second"}]},
                    {"type":"commandExecution","command":"example"},
                    {"type":"agentMessage","text":"Reply"}]}]}}
                """));
        }

        public Task StartAsync(CodexAppServerOptions options, CancellationToken cancellationToken = default)
        {
            Calls.Add("process/start");
            Options = options;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task<JsonElement> StartThreadAsync(string? model = null, CancellationToken cancellationToken = default, IReadOnlyList<CodexDynamicToolSpec>? dynamicTools = null, string? workspace = null)
        {
            Calls.Add($"thread/start:{model}");
            DynamicTools = dynamicTools;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { thread = new { id = "thread-new" } }));
        }

        public Task<JsonElement> ResumeThreadAsync(string threadId, CancellationToken cancellationToken = default)
        {
            Calls.Add($"thread/resume:{threadId}");
            return Task.FromResult(JsonSerializer.SerializeToElement(new { thread = new { id = threadId } }));
        }

        public Task<JsonElement> StartTurnAsync(string threadId, string message, CancellationToken cancellationToken = default)
        {
            Calls.Add($"turn/start:{threadId}:{message}");
            if (PendingTurnStart is not null) return PendingTurnStart.Task.WaitAsync(cancellationToken);
            return TurnFailure is null
                ? Task.FromResult(JsonSerializer.SerializeToElement(new { turn = new { id = "turn-new", status = "inProgress" } }))
                : Task.FromException<JsonElement>(TurnFailure);
        }

        public Task InterruptTurnAsync(string threadId, string turnId, CancellationToken cancellationToken = default)
        {
            Calls.Add($"turn/interrupt:{threadId}:{turnId}");
            return Task.CompletedTask;
        }

        public Task RespondAsync(long requestId, object result, CancellationToken cancellationToken = default)
        {
            if (ResponseFailure is not null) return Task.FromException(ResponseFailure);
            Responses.Add((requestId, JsonSerializer.SerializeToElement(result)));
            _responseReceived.TrySetResult(Responses[^1]);
            return Task.CompletedTask;
        }

        public Task<(long Id, JsonElement Result)> WaitForResponseAsync(CancellationToken cancellationToken) =>
            _responseReceived.Task.WaitAsync(cancellationToken);

        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public void Notify(string method, object payload) => EventReceived?.Invoke(this, new(method, JsonSerializer.SerializeToElement(payload)));
        public void Request(long id, string method, object payload) => ServerRequestReceived?.Invoke(this, new(id, method, JsonSerializer.SerializeToElement(payload)));
    }

    private sealed class FakeBrowserAutomation : IBrowserAutomationService
    {
        public BrowserToolResult Result { get; set; } = new(true, "Done");
        public Func<string, JsonElement, CancellationToken, Task<BrowserToolResult>>? Handler { get; set; }
        public List<(string Tool, JsonElement Arguments)> Calls { get; } = [];

        public Task<BrowserToolResult> ExecuteAsync(string tool, JsonElement arguments, CancellationToken cancellationToken = default)
        {
            Calls.Add((tool, arguments));
            return Handler is null ? Task.FromResult(Result) : Handler(tool, arguments, cancellationToken);
        }
    }
}

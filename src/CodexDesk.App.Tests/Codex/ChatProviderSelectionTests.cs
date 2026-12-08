using CodexDesk.AppServer;
using CodexDesk.Services;
using FluentAssertions;

namespace CodexDesk.App.Tests.Codex;

[TestClass]
public sealed class ChatProviderSelectionTests
{
    [TestMethod]
    public async Task Switching_to_a_registered_provider_preserves_each_conversation_and_draft()
    {
        await using var client = new CodexAppServerClient(new CodexAppServerProcessStartInfoFactory());
        using var chat = new CodexAppServerChatService(client);
        using var firstState = new CodexChatSessionState(chat);
        using var secondState = new CodexChatSessionState(chat);
        var first = new ChatProvider("app-server", "App Server", "codex", true, true, true, chat, firstState);
        var second = new ChatProvider("another-agent", "Another agent", "another-agent", false, false, false, chat, secondState);
        var modes = new CodexChatModes([first, second]);
        modes.Current.Should().BeSameAs(first);
        var tab = new ChatTab(1) { DraftMessage = "draft", IsBusy = true };
        modes.State.Tabs.Add(tab);

        (await modes.TrySelectAsync(second.Id)).Should().BeFalse();
        tab.IsBusy = false;
        (await modes.TrySelectAsync(second.Id)).Should().BeTrue();
        modes.State.Tabs.Should().BeEmpty();
        modes.CommandPath.Should().Be("another-agent");
        (await modes.TrySelectAsync(first.Id)).Should().BeTrue();
        modes.State.Tabs.Single().DraftMessage.Should().Be("draft");
    }
}

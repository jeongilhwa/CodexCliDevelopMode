namespace CodexDesk.App.Tests.Workspace;

using CodexDesk.Services;
using FluentAssertions;

[TestClass]
public sealed class WorkspaceNavigationServiceTests
{
    [TestMethod]
    public void RequestSettings_opens_codex_chat_and_notifies_settings_view()
    {
        var navigation = new WorkspaceNavigationService();
        navigation.Request(WorkspaceDestination.Browser);
        var destinations = new List<WorkspaceDestination>();
        var routes = new List<string>();
        var settingsRequests = 0;
        navigation.DestinationRequested += (_, destination) => destinations.Add(destination);
        navigation.ContentRouteRequested += (_, route) => routes.Add(route);
        navigation.SettingsRequested += (_, _) => settingsRequests++;

        navigation.RequestSettings("browser");

        navigation.CurrentDestination.Should().Be(WorkspaceDestination.Codex);
        destinations.Should().ContainSingle().Which.Should().Be(WorkspaceDestination.Codex);
        routes.Should().ContainSingle().Which.Should().Be("/chat");
        settingsRequests.Should().Be(1);
    }

    [TestMethod]
    public void TakePendingSettingsTab_returns_requested_tab_once()
    {
        var navigation = new WorkspaceNavigationService();

        navigation.RequestSettings("browser");

        navigation.TakePendingSettingsTab().Should().Be("browser");
        navigation.TakePendingSettingsTab().Should().BeNull();
    }

    [TestMethod]
    public void Opening_account_repeatedly_preserves_browser_and_underlying_content_route()
    {
        const string previousRoute = "/prompts?filter=recent#saved";
        var navigation = new WorkspaceNavigationService();
        var routes = new List<string>();
        navigation.ContentRouteRequested += (_, route) => routes.Add(route);
        navigation.ObserveContentRoute(previousRoute);
        navigation.Request(WorkspaceDestination.Browser);

        navigation.OpenAccount();
        navigation.ObserveContentRoute("/login");
        navigation.OpenAccount();

        navigation.CurrentDestination.Should().Be(WorkspaceDestination.Account);
        routes.Should().Contain("/login");
        navigation.ReturnFromAccount();
        navigation.CurrentDestination.Should().Be(WorkspaceDestination.Browser);
        routes.Last().Should().Be(previousRoute);
    }

    [TestMethod]
    public void Direct_login_route_uses_account_destination_and_can_return_to_workspace()
    {
        var navigation = new WorkspaceNavigationService();
        var routes = new List<string>();
        navigation.ContentRouteRequested += (_, route) => routes.Add(route);

        navigation.ObserveContentRoute("/login/?from=header#account");

        navigation.CurrentDestination.Should().Be(WorkspaceDestination.Account);
        routes.Should().BeEmpty();
        navigation.ReturnFromAccount();
        navigation.CurrentDestination.Should().Be(WorkspaceDestination.Codex);
        routes.Should().Equal("/");
    }

    [TestMethod]
    public void History_navigation_away_from_login_remembers_the_new_workspace_route()
    {
        var navigation = new WorkspaceNavigationService();
        var routes = new List<string>();
        navigation.ContentRouteRequested += (_, route) => routes.Add(route);
        navigation.ObserveContentRoute("/overview");
        navigation.OpenAccount();
        navigation.ObserveContentRoute("/login");

        navigation.ObserveContentRoute("/chat");

        navigation.CurrentDestination.Should().Be(WorkspaceDestination.Codex);
        navigation.OpenAccount();
        navigation.ReturnFromAccount();
        routes.Last().Should().Be("/chat");
    }
}

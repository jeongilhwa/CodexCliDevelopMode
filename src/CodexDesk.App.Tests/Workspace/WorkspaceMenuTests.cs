using CodexDesk.Services;
using FluentAssertions;

namespace CodexDesk.App.Tests.Workspace;

[TestClass]
public sealed class WorkspaceMenuTests
{
    [TestMethod]
    public async Task InMemoryOverride_ReplacesNavigationAndSurvivesAnInvalidUpdateUntilReset()
    {
        var navigation = new WorkspaceNavigationService();
        var menu = new WorkspaceMenu(navigation);
        var routes = new List<string>();
        navigation.ContentRouteRequested += (_, route) => routes.Add(route);
        const string source = """
            public static class WorkspaceMenuOverride
            {
                public static string? Resolve(string id) => id switch
                {
                    "overview" => "prompts",
                    "network-captures" => "",
                    _ => null
                };
            }
            """;

        var applied = await menu.ApplyOverrideAsync(source, CancellationToken.None);
        var invalidUpdate = await menu.ApplyOverrideAsync("public static class Unrelated {}", CancellationToken.None);
        menu.Open("overview");
        menu.Open("chat");
        menu.Open("network-captures");
        menu.ResetOverride();
        menu.Open("overview");

        applied.Success.Should().BeTrue(applied.Text);
        invalidUpdate.Success.Should().BeFalse();
        routes.Should().Equal("/prompts", "/chat", "/");
    }

    [TestMethod]
    [DataRow("overview", WorkspaceDestination.Codex, "/")]
    [DataRow("chat", WorkspaceDestination.Codex, "/chat")]
    [DataRow("browser", WorkspaceDestination.Browser, null)]
    [DataRow("network-captures", WorkspaceDestination.NetworkCaptures, "/network-captures")]
    [DataRow("prompts", WorkspaceDestination.Codex, "/prompts")]
    [DataRow("login", WorkspaceDestination.Codex, "/login")]
    public void Open_RequestsTheExistingWorkspaceDestination(string id, WorkspaceDestination expectedDestination, string? expectedRoute)
    {
        var navigation = new WorkspaceNavigationService();
        var menu = new WorkspaceMenu(navigation);
        var destinations = new List<WorkspaceDestination>();
        var routes = new List<string>();
        navigation.DestinationRequested += (_, destination) => destinations.Add(destination);
        navigation.ContentRouteRequested += (_, route) => routes.Add(route);

        menu.Open(id);

        destinations.Should().ContainSingle().Which.Should().Be(expectedDestination);
        if (expectedRoute is null)
        {
            routes.Should().BeEmpty();
        }
        else
        {
            routes.Should().ContainSingle().Which.Should().Be(expectedRoute);
        }
    }
}

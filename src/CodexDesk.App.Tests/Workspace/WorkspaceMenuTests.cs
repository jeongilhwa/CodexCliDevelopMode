using CodexDesk.Services;
using FluentAssertions;

namespace CodexDesk.App.Tests.Workspace;

[TestClass]
public sealed class WorkspaceMenuTests
{
    [TestMethod]
    public void SidebarOmitsLogin()
    {
        var menu = new WorkspaceMenu(new WorkspaceNavigationService());
        menu.Items.Should().NotContain(item => item.Route == "/login");
    }

    [TestMethod]
    public async Task FeatureRegistersPageAndAction_RejectsConflictsAndResets()
    {
        var navigation = new WorkspaceNavigationService();
        var menu = new WorkspaceMenu(navigation);
        var routes = new List<string>();
        navigation.ContentRouteRequested += (_, route) => routes.Add(route);
        var sink = new List<string>();
        var services = new SinkServices(sink);
        const string source = """
            using CodexDesk.Services;
            using Microsoft.AspNetCore.Components;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            public sealed class NotesPage : ComponentBase {}
            public sealed class Notes : IWorkspaceFeature
            {
                public string Id => "notes";
                public void Register(WorkspaceFeatureBuilder builder)
                {
                    builder.AddPage<NotesPage>("notes-page", "Notes");
                    builder.AddAction("note-add", "Add note", provider =>
                    {
                        ((List<string>)provider.GetService(typeof(List<string>))!).Add("saved");
                        return Task.CompletedTask;
                    });
                }
            }
            """;

        var applied = await menu.ApplyOverrideAsync(source, CancellationToken.None);
        applied.Success.Should().BeTrue(applied.Text);
        var page = menu.GetPageType("notes-page");
        page.Should().NotBeNull();
        var invalid = await menu.ApplyOverrideAsync(source.Replace("\"note-add\"", "\"chat\""), CancellationToken.None);
        invalid.Success.Should().BeFalse();
        menu.GetPageType("notes-page").Should().BeSameAs(page);
        await menu.OpenAsync("note-add", services);
        await menu.OpenAsync("notes-page", services);
        sink.Should().Equal("saved");
        routes.Should().Equal("/runtime-feature/notes-page");

        var replaced = await menu.ApplyOverrideAsync(source.Replace("\"note-add\"", "\"note-new\""), CancellationToken.None);
        replaced.Success.Should().BeTrue(replaced.Text);
        menu.Items.Should().NotContain(item => item.Id == "note-add");
        menu.Items.Should().ContainSingle(item => item.Id == "note-new");
        menu.ResetOverride();
        menu.GetPageType("notes-page").Should().BeNull();
        menu.Items.Should().NotContain(item => item.Id == "note-new");
    }

    private sealed class SinkServices(List<string> sink) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(List<string>) ? sink : null;
    }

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

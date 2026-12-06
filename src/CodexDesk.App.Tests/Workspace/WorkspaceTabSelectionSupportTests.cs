using System.Xml.Linq;
using CodexDesk.Services;
using FluentAssertions;

namespace CodexDesk.App.Tests.Workspace;

[TestClass]
public sealed class WorkspaceTabSelectionSupportTests
{
    [TestMethod]
    [DataRow("Codex", "Codex")]
    [DataRow("WebBrowser", "WebBrowser")]
    [DataRow("NetworkCapture", "NetworkCapture")]
    [DataRow("networkcapture", "NetworkCapture")]
    public void TryResolve_maps_supported_command_parameters(string commandParameter, string expected)
    {
        WorkspaceTabSelectionSupport.TryResolve(commandParameter, out var actual).Should().BeTrue();
        actual.ToString().Should().Be(expected);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(42)]
    [DataRow("")]
    [DataRow("NetworkCaptures")]
    [DataRow("Unknown")]
    public void TryResolve_rejects_missing_or_unknown_command_parameters(object? commandParameter)
    {
        WorkspaceTabSelectionSupport.TryResolve(commandParameter, out _).Should().BeFalse();
    }

    [TestMethod]
    public void Native_workspace_gestures_bind_all_supported_tabs_to_the_handler()
    {
        var markupPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainPage.xaml");
        var document = XDocument.Load(markupPath);
        var gestures = document.Descendants()
            .Where(element => element.Name.LocalName == "TapGestureRecognizer" &&
                              (string?)element.Attribute("Tapped") == "OnWorkspaceTabClicked")
            .Select(element => (string?)element.Attribute("CommandParameter"))
            .ToArray();

        gestures.Should().BeEquivalentTo("Codex", "WebBrowser", "NetworkCapture");
    }
}

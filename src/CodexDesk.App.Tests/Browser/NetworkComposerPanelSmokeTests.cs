namespace CodexDesk.App.Tests.Browser;

using CodexDesk.Components.Pages;
using CodexDesk.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.RegularExpressions;

[TestClass]
public sealed class NetworkComposerPanelSmokeTests
{
    [TestMethod]
    public async Task NewComposer_StartsWithAnEmptyDraft()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComposerRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var id = renderer.Attach();
            await renderer.Render(id, ParameterView.Empty);
            var html = renderer.Html(id);
            var select = Regex.Match(html, "<select\\b[^>]*>(.*?)</select>", RegexOptions.Singleline);
            select.Success.Should().BeTrue("opening the method picker must show all options when GET is selected");
            Regex.Matches(select.Value, "<option\\b[^>]*>([^<]*)</option>")
                .Select(option => option.Groups[1].Value.Trim()).Should().Contain(
                    ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS", "TRACE", "CONNECT"]);
            SelectedOption(html).Should().Be("GET");
            html.Should().Contain(">Send request</button>");
            html.Should().NotContain("role=\"alert\"").And.NotContain("Composer response");
            Regex.Matches(html, "<textarea[^>]*>(.*?)</textarea>", RegexOptions.Singleline)
                .Select(match => match.Groups[1].Value).Should().Equal("", "");
        });
    }

    [TestMethod]
    public async Task CapturedComposer_ShowsRequestAndPreservesEditsWhenRerendered()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComposerRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            const string url = "https://example.test/items";
            var capture = new NetworkCaptureRow("example.test", "/items", "201", "PATCH", "fetch", "", "", url, 3,
                "X-Note: first\nX-Note: second", "{\"item\":1}", "X-Server: original", "original response");
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Source"] = capture });
            var id = renderer.Attach();
            await renderer.Render(id, parameters);
            var html = renderer.Html(id);
            SelectedOption(html).Should().Be("PATCH");
            html.Should().Contain($"value=\"{url}\"").And.Contain(capture.RequestHeaders).And.Contain(capture.RequestBody)
                .And.NotContain("X-Server: original");

            await renderer.Event(id, "onchange", 0, new ChangeEventArgs { Value = "DELETE" });
            SelectedOption(renderer.Html(id)).Should().Be("DELETE");
            await renderer.Event(id, "onchange", 1, new ChangeEventArgs { Value = "X-Note: edited" });
            await renderer.Event(id, "onchange", 2, new ChangeEventArgs { Value = "edited body" });
            await renderer.Event(id, "oninput", 0, new ChangeEventArgs { Value = "about:blank" });
            await renderer.Render(id, parameters);
            html = renderer.Html(id);
            SelectedOption(html).Should().Be("DELETE");
            html.Should().Contain("X-Note: edited").And.Contain("edited body").And.Contain("about:blank");
            await renderer.Event(id, "onsubmit", 0, EventArgs.Empty);
            renderer.Html(id).Should().Contain("role=\"alert\"").And.Contain("HTTP or HTTPS URL");
        });
    }

    [TestMethod]
    public async Task CapturedExtensionMethod_OpensWithEditableCustomMethod()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new ComposerRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var capture = new NetworkCaptureRow("example.test", "/", "200", "PROPFIND", "fetch", "", "",
                "https://example.test/", 1, "", "", "", "");
            var id = renderer.Attach();
            await renderer.Render(id, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Source"] = capture }));
            var html = renderer.Html(id);
            SelectedOption(html).Should().Contain("Custom");
            Regex.Matches(html, "<input\\b[^>]*>").Select(match => match.Value)
                .Should().ContainSingle(input => input.Contains("value=\"PROPFIND\""));
            await renderer.Event(id, "onchange", 0, new ChangeEventArgs { Value = "PUT" });
            SelectedOption(renderer.Html(id)).Should().Be("PUT");
            await renderer.Event(id, "onchange", 0, new ChangeEventArgs { Value = "" });
            SelectedOption(renderer.Html(id)).Should().Contain("Custom");
        });
    }

    private static string SelectedOption(string html) =>
        Regex.Match(html, "<option\\b[^>]*\\bselected\\b[^>]*>([^<]*)</option>").Groups[1].Value.Trim();

#pragma warning disable BL0006 // Smoke harness dispatches actual Razor event handler IDs.
    private sealed class ComposerRenderer(IServiceProvider services) : StaticHtmlRenderer(services, NullLoggerFactory.Instance)
    {
        internal int Attach() => AssignRootComponentId(new NetworkComposerPanel());
        internal Task Render(int id, ParameterView parameters) => RenderRootComponentAsync(id, parameters);
        internal string Html(int id)
        {
            using var output = new StringWriter();
            WriteComponentHtml(id, output);
            return WebUtility.HtmlDecode(output.ToString());
        }

        internal Task Event(int id, string name, int index, EventArgs args)
        {
            var frames = GetCurrentRenderTreeFrames(id);
            var handler = frames.Array.Take(frames.Count).Where(frame =>
                frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == name).ElementAt(index);
            return DispatchEventAsync(handler.AttributeEventHandlerId, null, args);
        }
    }
#pragma warning restore BL0006
}

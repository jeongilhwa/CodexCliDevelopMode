namespace CodexDesk.App.Tests.Browser;

using System.Net;
using System.Net.Sockets;
using System.Text;
using CodexDesk.Services;
using FluentAssertions;

[TestClass]
public sealed class NetworkRequestComposerTests
{
    private static readonly Uri Target = new("https://example.test/api/items?q=1");

    [TestMethod]
    public async Task SendAsync_SendsCapturedCookieAndBodyAndShowsOriginalRedirectResponse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = new Uri($"http://{listener.LocalEndpoint}/submit");
        const string body = "draft=edited";
        var sending = NetworkRequestComposer.SendAsync("POST", url, "Cookie: theme=light", body, token);

        using var connection = await listener.AcceptTcpClientAsync(token);
        using var stream = connection.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        (await reader.ReadLineAsync(token)).Should().Be("POST /submit HTTP/1.1");
        var headers = new List<string>();
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
        {
            headers.Add(line);
        }
        headers.Should().Contain("Cookie: theme=light");
        var receivedBody = new char[body.Length];
        (await reader.ReadBlockAsync(receivedBody.AsMemory(), token)).Should().Be(body.Length);
        new string(receivedBody).Should().Be(body);

        const string response = "HTTP/1.1 302 Found\r\nLocation: /next\r\n" +
            "Set-Cookie: a=1\r\nSet-Cookie: b=2\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);

        var result = await sending;
        result.Status.Should().Contain("302");
        result.Headers.ReplaceLineEndings("\n").Split('\n').Should().Contain(["Set-Cookie: a=1", "Set-Cookie: b=2"]);
        result.Body.Should().Be("hello");
    }

    [TestMethod]
    public async Task BuildRequest_PreservesEditedHeadersAndCalculatesLengthFromTheUtf8Body()
    {
        const string body = "  한글\r\n ";
        const string headers = """
            Cookie: theme=light; locale=ko
            Authorization: Bearer example
            X-Note: first
            X-Note: second: detail
            Content-Type: text/plain; charset=utf-8
            Content-Language: ko
            Content-Length: 3
            """;

        using var request = NetworkRequestComposer.BuildRequest("PATCH", Target, headers, body);

        request.Method.Should().Be(HttpMethod.Patch);
        request.RequestUri.Should().Be(Target);
        request.Headers.GetValues("Cookie").Should().Equal("theme=light; locale=ko");
        request.Headers.Authorization!.ToString().Should().Be("Bearer example");
        request.Headers.GetValues("X-Note").Should().Equal("first", "second: detail");
        request.Content!.Headers.ContentType!.ToString().Should().Be("text/plain; charset=utf-8");
        request.Content.Headers.ContentLanguage.Should().Equal("ko");
        request.Content.Headers.ContentLength.Should().Be(Encoding.UTF8.GetByteCount(body));
        (await request.Content.ReadAsByteArrayAsync()).Should().Equal(Encoding.UTF8.GetBytes(body));
    }

    [TestMethod]
    [DataRow("missing separator")]
    [DataRow("Bad Name: value")]
    [DataRow("X-Note: value\u0001")]
    [DataRow("X-Note: first\rsecond")]
    public void BuildRequest_RejectsMalformedHeaderFields(string headers)
    {
        Action build = () =>
        {
            using var request = NetworkRequestComposer.BuildRequest("GET", Target, headers, string.Empty);
        };

        build.Should().Throw<FormatException>();
    }
}

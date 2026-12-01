namespace CodexDesk.App.Tests.Accounts;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using CodexDesk.Accounts;
using FluentAssertions;

[TestClass]
public sealed class GoogleSignInTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SignInAsync_UsesPkceAndOnlyReturnsVerifiedGoogleAccounts(bool verified)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
        Uri? redirect = null;
        string? challenge = null;
        Task<HttpResponseMessage>? browserCallback = null;
        var tokenRequests = 0;
        var profileRequests = 0;

        Task<bool> OpenBrowser(Uri authorization)
        {
            authorization.GetLeftPart(UriPartial.Path).Should().Be("https://accounts.google.com/o/oauth2/v2/auth");
            var query = HttpUtility.ParseQueryString(authorization.Query);
            query["response_type"].Should().Be("code");
            query["client_id"].Should().Be("desktop-client");
            query["code_challenge_method"].Should().Be("S256");
            query["state"].Should().NotBeNullOrWhiteSpace();
            challenge = query["code_challenge"];
            redirect = new Uri(query["redirect_uri"]!);
            redirect.Host.Should().Be("127.0.0.1");
            redirect.Scheme.Should().Be("http");
            var callback = new UriBuilder(redirect)
            {
                Query = "code=test-code&state=" + Uri.EscapeDataString(query["state"]!)
            };
            browserCallback = browser.GetAsync(callback.Uri, timeout.Token);
            return Task.FromResult(true);
        }

        using var provider = new HttpClient(new StubGoogleHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.AbsoluteUri == "https://oauth2.googleapis.com/token")
            {
                tokenRequests++;
                request.Method.Should().Be(HttpMethod.Post);
                var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
                form["code"].Should().Be("test-code");
                form["client_id"].Should().Be("desktop-client");
                form["redirect_uri"].Should().Be(redirect!.AbsoluteUri);
                form["grant_type"].Should().Be("authorization_code");
                var digest = SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"]!));
                Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_').Should().Be(challenge);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { access_token = "access-token", token_type = "Bearer" })
                };
            }

            profileRequests++;
            request.RequestUri.AbsoluteUri.Should().Be("https://openidconnect.googleapis.com/v1/userinfo");
            request.Method.Should().Be(HttpMethod.Get);
            request.Headers.Authorization!.ToString().Should().Be("Bearer access-token");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { sub = "subject-1", email = "desk@example.com", email_verified = verified })
            };
        }));

        var signIn = new GoogleSignIn(provider, OpenBrowser, "desktop-client", "desktop-secret");
        if (verified)
        {
            var profile = await signIn.SignInAsync(timeout.Token);
            profile.Id.Should().Be("google:subject-1");
            profile.Email.Should().Be("desk@example.com");
        }
        else
        {
            var attempt = () => signIn.SignInAsync(timeout.Token);
            await attempt.Should().ThrowAsync<InvalidOperationException>();
        }

        using var callbackResponse = await browserCallback!;
        tokenRequests.Should().Be(1);
        profileRequests.Should().Be(1);
    }

    [TestMethod]
    public async Task SignInAsync_CallbackWithWrongState_NeverExchangesItsCode()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var provider = new HttpClient(new StubGoogleHandler((_, _) =>
            throw new AssertFailedException("An unrelated callback reached Google.")));
        var callbackStarted = new TaskCompletionSource<Task<HttpResponseMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var signIn = new GoogleSignIn(provider, authorization =>
        {
            var query = HttpUtility.ParseQueryString(authorization.Query);
            var redirect = new UriBuilder(query["redirect_uri"]!) { Query = "code=unrelated-code&state=unrelated-state" };
            callbackStarted.SetResult(browser.GetAsync(redirect.Uri, timeout.Token));
            return Task.FromResult(true);
        }, "desktop-client", "desktop-secret");

        var attempt = signIn.SignInAsync(stop.Token);
        using var response = await callbackStarted.Task.Unwrap().WaitAsync(timeout.Token);
        await stop.CancelAsync();
        try
        {
            await attempt;
            Assert.Fail("The unrelated callback signed a user in.");
        }
        catch (InvalidOperationException)
        {
            // A rejected callback may end the attempt immediately.
        }
        catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
        {
            // An ignored callback may leave the attempt waiting for its matching browser.
        }
    }

    [TestMethod]
    public async Task SignInAsync_WithoutClientId_DoesNotOpenBrowser()
    {
        var opened = false;
        using var provider = new HttpClient(new StubGoogleHandler((_, _) => throw new AssertFailedException()));
        var signIn = new GoogleSignIn(provider, _ =>
        {
            opened = true;
            return Task.FromResult(true);
        }, null, null);

        var attempt = () => signIn.SignInAsync(CancellationToken.None);
        await attempt.Should().ThrowAsync<InvalidOperationException>();
        opened.Should().BeFalse();
    }

    private sealed class StubGoogleHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }
}

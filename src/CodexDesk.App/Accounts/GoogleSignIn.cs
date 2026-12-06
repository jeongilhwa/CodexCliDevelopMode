using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Web;

namespace CodexDesk.Accounts;

/// <summary>Signs in through Google's desktop authorization-code flow in the system browser.</summary>
public sealed class GoogleSignIn(HttpClient http, Func<Uri, Task<bool>> openBrowser, string? clientId, string? clientSecret)
{
    /// <summary>Opens Google's account chooser and returns the verified identity for this attempt.</summary>
    public async Task<AccountProfile> SignInAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("Google 로그인을 사용하려면 CODEXDESK_GOOGLE_CLIENT_ID를 설정한 후 앱을 다시 열어 주세요.");
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var state = Base64Url(RandomNumberGenerator.GetBytes(32));
            string code;
            string redirect;
            using (var listener = OpenLoopbackListener(out redirect))
            {
                var query = HttpUtility.ParseQueryString(string.Empty);
                query["client_id"] = clientId;
                query["redirect_uri"] = redirect;
                query["response_type"] = "code";
                query["scope"] = "openid email";
                query["prompt"] = "select_account";
                query["state"] = state;
                query["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                query["code_challenge_method"] = "S256";
                var authorization = new UriBuilder("https://accounts.google.com/o/oauth2/v2/auth") { Query = query.ToString() };
                if (!await openBrowser(authorization.Uri).WaitAsync(deadline.Token).ConfigureAwait(false))
                    throw new InvalidOperationException("기본 브라우저를 열 수 없습니다.");
                code = await ReceiveCodeAsync(listener, state, deadline.Token).ConfigureAwait(false);
            }
            return await GetProfileAsync(code, verifier, redirect, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException loggedException) when (!token.IsCancellationRequested)
        {
            CodexDesk.Diagnostics.AppDiagnostics.LogWarning("CodexDesk.Accounts.GoogleSignIn", "Google sign-in timed out", loggedException);
            throw new InvalidOperationException("Google 로그인 시간이 만료되었습니다. 다시 시도해 주세요.");
        }
        catch (HttpRequestException loggedException)
        {
            CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Accounts.GoogleSignIn", "Handled feature failure", loggedException);
            throw new InvalidOperationException("Google에 연결할 수 없습니다. 네트워크 연결을 확인해 주세요.");
        }
    }

    private static HttpListener OpenLoopbackListener(out string redirect)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var listener = new HttpListener();
            redirect = $"http://127.0.0.1:{RandomNumberGenerator.GetInt32(49152, 65536)}/authorize/";
            listener.Prefixes.Add(redirect);
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException ex)
            {
                CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Accounts.GoogleSignIn", "Handled feature failure", ex);
                listener.Close();
                // HTTP.sys reports an occupied prefix as ERROR_ALREADY_EXISTS.
                if (ex.NativeErrorCode != 183)
                    throw new InvalidOperationException("Google 로그인을 위한 로컬 연결을 열 수 없습니다.", ex);
            }
        }
        throw new InvalidOperationException("Google 로그인을 위한 포트를 사용할 수 없습니다. 다시 시도해 주세요.");
    }

    private static async Task<string> ReceiveCodeAsync(HttpListener listener, string state, CancellationToken token)
    {
        while (true)
        {
            var context = await listener.GetContextAsync().WaitAsync(token).ConfigureAwait(false);
            var request = context.Request;
            var matches = request.HttpMethod == "GET" && request.Url?.AbsolutePath == "/authorize/" &&
                request.QueryString["state"] == state;
            var code = request.QueryString["code"];
            var error = request.QueryString["error"];
            using (var response = context.Response)
            {
                response.StatusCode = matches ? 200 : 400;
                response.ContentType = "text/plain; charset=utf-8";
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["Referrer-Policy"] = "no-referrer";
                var message = matches ? "CodexDesk로 돌아가 로그인 결과를 확인해 주세요. 이 탭은 닫아도 됩니다." : "로그인 요청을 확인할 수 없습니다.";
                var body = Encoding.UTF8.GetBytes(message);
                response.ContentLength64 = body.Length;
                await response.OutputStream.WriteAsync(body, token).ConfigureAwait(false);
            }
            if (!matches) continue;
            if (!string.IsNullOrEmpty(error) || string.IsNullOrWhiteSpace(code))
                throw new InvalidOperationException("Google 로그인이 완료되지 않았습니다. 다시 시도해 주세요.");
            return code;
        }
    }

    private async Task<AccountProfile> GetProfileAsync(string code, string verifier, string redirect, CancellationToken token)
    {
        var fields = new Dictionary<string, string>
        {
            ["client_id"] = clientId!, ["grant_type"] = "authorization_code", ["code"] = code,
            ["code_verifier"] = verifier, ["redirect_uri"] = redirect
        };
        if (!string.IsNullOrWhiteSpace(clientSecret)) fields["client_secret"] = clientSecret;
        using var form = new FormUrlEncodedContent(fields);
        using var exchange = await http.PostAsync("https://oauth2.googleapis.com/token", form, token).ConfigureAwait(false);
        if (!exchange.IsSuccessStatusCode)
            throw new InvalidOperationException("Google 인증 코드를 확인하지 못했습니다. 데스크톱 OAuth 클라이언트 설정을 확인한 뒤 다시 시도해 주세요.");
        var grant = await exchange.Content.ReadFromJsonAsync<TokenGrant>(token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(grant?.AccessToken))
            throw new InvalidOperationException("Google 인증을 완료하지 못했습니다.");

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.AccessToken);
        using var result = await http.SendAsync(request, token).ConfigureAwait(false);
        if (!result.IsSuccessStatusCode)
            throw new InvalidOperationException("Google 계정 정보를 불러올 수 없습니다.");
        var user = await result.Content.ReadFromJsonAsync<GoogleUser>(token).ConfigureAwait(false);
        if (user?.EmailVerified != true || string.IsNullOrWhiteSpace(user.Sub) || string.IsNullOrWhiteSpace(user.Email))
            throw new InvalidOperationException("이메일이 확인된 Google 계정으로 로그인해 주세요.");
        return new AccountProfile("google:" + user.Sub, user.Email);
    }

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private sealed record TokenGrant([property: JsonPropertyName("access_token")] string? AccessToken);
    private sealed record GoogleUser(string? Sub, string? Email, [property: JsonPropertyName("email_verified")] bool EmailVerified);
}

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Maui.Storage;

namespace CodexDesk.Accounts;

/// <summary>Shares the signed-in desktop profile across the shell's WebViews.</summary>
public sealed class AccountSession(LocalAccountStore local, GoogleSignIn google, ISecureStorage storage)
{
    private const string SessionKey = "codexdesk.account.session.v1";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _restored;
    private sealed record SavedSession(AccountProfile Profile, DateTimeOffset Expires);

    /// <summary>Gets the signed-in profile, or null for a guest.</summary>
    public AccountProfile? Current { get; private set; }

    /// <summary>Signals that the displayed account changed.</summary>
    public event Action? Changed;

    /// <summary>Restores an unexpired profile from Windows-protected storage once on startup.</summary>
    public async Task RestoreAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_restored) return;
            _restored = true;
            var json = await storage.GetAsync(SessionKey).ConfigureAwait(false);
            if (json is null) return;
            var saved = JsonSerializer.Deserialize<SavedSession>(json);
            if (saved?.Profile is not { Id.Length: > 0, Email.Length: > 0 } || saved.Expires <= DateTimeOffset.UtcNow)
            {
                storage.Remove(SessionKey);
                return;
            }
            Current = saved.Profile;
        }
        catch (Exception ex)
        {
            CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Accounts.AccountSession", "Handled feature failure", ex);
            // An unreadable Windows credential must not prevent the workspace from opening.
            Debug.WriteLine($"Account session restore failed ({ex.GetType().Name}).");
            return;
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke();
    }

    /// <summary>Creates a local account and starts its session.</summary>
    public Task RegisterAsync(string email, string password) =>
        AuthenticateAsync(() => local.RegisterAsync(email, password), CancellationToken.None, registering: true);

    /// <summary>Starts a session using the locally registered password.</summary>
    public Task SignInAsync(string email, string password) =>
        AuthenticateAsync(() => local.SignInAsync(email, password), CancellationToken.None);

    /// <summary>Starts a session for the identity verified by Google.</summary>
    public Task SignInWithGoogleAsync(CancellationToken token) =>
        AuthenticateAsync(() => google.SignInAsync(token), token);

    private async Task AuthenticateAsync(Func<Task<AccountProfile>> authenticate, CancellationToken token, bool registering = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var profile = await authenticate().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var saved = new SavedSession(profile, DateTimeOffset.UtcNow.AddDays(30));
            try
            {
                await storage.SetAsync(SessionKey, JsonSerializer.Serialize(saved)).ConfigureAwait(false);
            }
            catch (Exception ex) when (registering)
            {
                CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Accounts.AccountSession", "Handled feature failure", ex);
                throw new InvalidOperationException("계정은 생성되었지만 로그인 상태를 저장할 수 없습니다. 다시 로그인해 주세요.", ex);
            }
            Current = profile;
            _restored = true;
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke();
    }

    /// <summary>Clears the remembered session and returns the workspace to guest mode.</summary>
    public async Task SignOutAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            storage.Remove(SessionKey);
            Current = null;
            _restored = true;
        }
        finally
        {
            _gate.Release();
        }
        Changed?.Invoke();
    }
}

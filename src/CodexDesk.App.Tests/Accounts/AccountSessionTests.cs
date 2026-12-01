using CodexDesk.Accounts;
using CodexDesk.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Maui.Storage;

namespace CodexDesk.App.Tests.Accounts;

[TestClass]
public sealed class AccountSessionTests
{
    private const string Email = "editor@example.com";
    private const string Password = "winter-ivory-velvet!";

    [TestMethod]
    public async Task RegistrationRestoresTheProfileAndLogoutClearsItAcrossSessions()
    {
        using var directory = new TemporaryDirectory();
        using var client = new HttpClient();
        var storage = new MemorySecureStorage();
        var local = new LocalAccountStore(directory.Path);
        var google = new GoogleSignIn(client, _ => throw new AssertFailedException(), null, null);
        var original = new AccountSession(local, google, storage);
        var changes = new List<string?>();
        original.Changed += delegate { changes.Add(original.Current?.Email); };

        await original.RegisterAsync(Email, Password);
        changes.Should().Equal(Email);
        var id = original.Current!.Id;

        var reopened = new AccountSession(local, google, storage);
        await reopened.RestoreAsync();
        reopened.Current!.Id.Should().Be(id);
        reopened.Current.Email.Should().Be(Email);

        await reopened.SignOutAsync();
        reopened.Current.Should().BeNull();
        var afterLogout = new AccountSession(local, google, storage);
        await afterLogout.RestoreAsync();
        afterLogout.Current.Should().BeNull();
    }

    [TestMethod]
    public async Task FailedSignInLeavesTheSessionSignedOutAfterReopening()
    {
        using var directory = new TemporaryDirectory();
        using var client = new HttpClient();
        var storage = new MemorySecureStorage();
        var local = new LocalAccountStore(directory.Path);
        var google = new GoogleSignIn(client, _ => throw new AssertFailedException(), null, null);
        var session = new AccountSession(local, google, storage);
        await local.RegisterAsync(Email, Password);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SignInAsync(Email, "incorrect-password"));

        session.Current.Should().BeNull();
        var reopened = new AccountSession(local, google, storage);
        await reopened.RestoreAsync();
        reopened.Current.Should().BeNull();
        await reopened.SignInAsync(Email, Password);
        reopened.Current!.Email.Should().Be(Email);
    }

    private sealed class MemorySecureStorage : ISecureStorage
    {
        private readonly Dictionary<string, string> _values = new();

        public Task<string?> GetAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));

        public Task SetAsync(string key, string value)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public bool Remove(string key) => _values.Remove(key);

        public void RemoveAll() => _values.Clear();
    }
}

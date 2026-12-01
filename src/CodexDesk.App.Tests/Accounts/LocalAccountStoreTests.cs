using System.Text;
using CodexDesk.Accounts;
using CodexDesk.Tests.TestSupport;
using FluentAssertions;

namespace CodexDesk.App.Tests.Accounts;

[TestClass]
public sealed class LocalAccountStoreTests
{
    private const string Email = "writer@example.com";
    private const string Password = "violet-piano-twelve!";
    private const string OtherPassword = "summer-orange-seven!";

    [TestMethod]
    public async Task RegisteredAccountCanSignInAfterReopeningWithNormalizedEmail()
    {
        using var directory = new TemporaryDirectory();
        var registered = await new LocalAccountStore(directory.Path).RegisterAsync("  Writer@example.com  ", Password);

        var signedIn = await new LocalAccountStore(directory.Path).SignInAsync("  wRITER@EXAMPLE.COM ", Password);

        registered.Id.Should().NotBeNullOrWhiteSpace();
        signedIn.Id.Should().Be(registered.Id);
        signedIn.Email.Should().BeEquivalentTo(Email);
        var files = Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories);
        files.Should().NotBeEmpty();
        foreach (var file in files)
        {
            var bytes = await File.ReadAllBytesAsync(file);
            Encoding.UTF8.GetString(bytes).Should().NotContain(Password);
            Encoding.Unicode.GetString(bytes).Should().NotContain(Password);
        }
    }

    [TestMethod]
    public async Task SignInRejectsUnknownEmailAndWrongPassword()
    {
        using var directory = new TemporaryDirectory();
        var store = new LocalAccountStore(directory.Path);
        await store.RegisterAsync(Email, Password);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SignInAsync(Email, OtherPassword));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SignInAsync("another@example.com", Password));
    }

    [TestMethod]
    public async Task DuplicateRegistrationCannotReplaceAnExistingPassword()
    {
        using var directory = new TemporaryDirectory();
        var store = new LocalAccountStore(directory.Path);
        var original = await store.RegisterAsync(Email, Password);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterAsync(" WRITER@EXAMPLE.COM ", OtherPassword));

        (await store.SignInAsync(Email, Password)).Id.Should().Be(original.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SignInAsync(Email, OtherPassword));
    }

    [TestMethod]
    public async Task ConcurrentStoresCanOnlyCreateOneAccountForAnEmail()
    {
        using var directory = new TemporaryDirectory();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> TryRegisterAsync(string password)
        {
            var store = new LocalAccountStore(directory.Path);
            await start.Task;
            try
            {
                await store.RegisterAsync(Email, password);
                return password;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        var first = TryRegisterAsync(Password);
        var second = TryRegisterAsync(OtherPassword);
        start.SetResult();
        var results = await Task.WhenAll(first, second);

        var winner = results.Should().ContainSingle(result => result != null).Which!;
        (await new LocalAccountStore(directory.Path).SignInAsync(Email, winner)).Id.Should().NotBeNullOrWhiteSpace();
    }

    [TestMethod]
    [DataRow("", Password)]
    [DataRow("invalid", Password)]
    [DataRow(Email, "")]
    public async Task RegistrationRejectsInvalidInput(string email, string password)
    {
        using var directory = new TemporaryDirectory();
        var store = new LocalAccountStore(directory.Path);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterAsync(email, password));
    }
}

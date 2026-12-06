using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CodexDesk.Accounts;

/// <summary>The identity displayed for this Windows user's CodexDesk session.</summary>
/// <param name="Id">A stable identifier namespaced by sign-in provider.</param>
/// <param name="Email">The email address displayed in the account dialog.</param>
public sealed record AccountProfile(string Id, string Email);

/// <summary>Registers and verifies password-based accounts on this device.</summary>
public sealed class LocalAccountStore(string directory)
{
    private const int Iterations = 600_000;
    private sealed record Credential(AccountProfile Profile, byte[] Salt, byte[] Hash);

    /// <summary>Creates an account without replacing an existing registration.</summary>
    public async Task<AccountProfile> RegisterAsync(string email, string password)
    {
        email = NormalizeEmail(email);
        if (string.IsNullOrWhiteSpace(password) || password.Length is < 12 or > 128)
            throw new InvalidOperationException("비밀번호는 12자 이상 128자 이하로 입력해 주세요.");

        Directory.CreateDirectory(directory);
        var path = GetPath(email);
        var salt = RandomNumberGenerator.GetBytes(16);
        var credential = new Credential(new AccountProfile($"local:{Guid.NewGuid():N}", email),
            salt, await HashAsync(password, salt).ConfigureAwait(false));
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(credential)).ConfigureAwait(false);
            try
            {
                File.Move(temporary, path, overwrite: false);
            }
            catch (IOException loggedException) when (File.Exists(path))
            {
                CodexDesk.Diagnostics.AppDiagnostics.LogWarning("CodexDesk.Accounts.LocalAccountStore", "Account registration found an existing account", loggedException);
                throw new InvalidOperationException("이 PC에 이미 가입한 이메일입니다.");
            }
        }
        finally
        {
            File.Delete(temporary);
        }
        return credential.Profile;
    }

    /// <summary>Checks a password against the stored salted verifier.</summary>
    public async Task<AccountProfile> SignInAsync(string email, string password)
    {
        var path = GetPath(NormalizeEmail(email));
        const string denied = "이메일 또는 비밀번호를 확인해 주세요.";
        if (string.IsNullOrEmpty(password) || password.Length > 128 || !File.Exists(path))
            throw new InvalidOperationException(denied);

        var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        var credential = JsonSerializer.Deserialize<Credential>(bytes) ?? throw new InvalidDataException();
        var candidate = await HashAsync(password, credential.Salt).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(candidate, credential.Hash))
            throw new InvalidOperationException(denied);
        return credential.Profile;
    }

    private static Task<byte[]> HashAsync(string password, byte[] salt) =>
        Task.Run(() => Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32));

    private static string NormalizeEmail(string email)
    {
        var value = email?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 254 ||
            !MailAddress.TryCreate(value, out var address) || address.Address != value)
            throw new InvalidOperationException("이메일 주소를 확인해 주세요.");
        return value.ToLowerInvariant();
    }

    private string GetPath(string email) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email))) + ".json");
}

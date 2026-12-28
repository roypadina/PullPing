using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>
/// The names of the secrets, the same as the Mac's keychain items, and what is saved together. Where they are kept: <see cref="ISecretStore"/>
/// (`SecretFiles` on Windows). Never in `settings.json`, the state file or a log.
/// </summary>
internal static class Keychain
{
    internal static string Service(Guid accountID) => $"com.padina.pullping.token.{accountID.Upper()}";
    /// <summary>Phone notifications: the ntfy access token and the fallback topic URL.</summary>
    internal const string NtfyTokenService = "com.padina.pullping.ntfy-token";
    internal const string NtfyFallbackService = "com.padina.pullping.ntfy-fallback";

    /// <summary>Refresh token first: a stale access token is refreshed again, a stale refresh token is dead.</summary>
    internal static bool Save(OAuthTokens tokens, Account account, ISecretStore secrets) =>
        secrets.Set(account.RefreshService, tokens.Refresh) && secrets.Set(account.TokenService, tokens.Access);
}

/// <summary>One file per secret, `secrets\&lt;name&gt;.bin`, wrapped for this Windows user. Shared by the app and the command line; a write replaces the whole file.</summary>
internal sealed partial class SecretFiles(string folder, ISecretWrap wrap) : ISecretStore
{
    /// <summary>The app's own. Only on Windows: elsewhere a test brings its own store.</summary>
    internal static ISecretStore Default => OperatingSystem.IsWindows() ? new SecretFiles(Path.Combine(AppHome.Folder, "secrets"), new WindowsSecrets())
        : throw new PlatformNotSupportedException("secrets are kept on Windows only; tests use MemorySecrets");

    public string Get(string name) => Files.Read(PathOf(name)) is { } data ? wrap.Unprotect(System.Text.Encoding.ASCII.GetString(data)) : "";

    public bool Set(string name, string value)
    {
        var path = PathOf(name);
        try
        {
            if (value.Length == 0) return Files.Delete(path);
            Files.Write(path, System.Text.Encoding.ASCII.GetBytes(wrap.Protect(value)));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            EventLog.Error("secrets", $"could not store {name}: {e.GetType().Name}");
            return false;
        }
    }

    /// <summary>The names are ours; anything else must not reach another folder.</summary>
    private string PathOf(string name) => NameForm().IsMatch(name) ? Path.Combine(folder, name + ".bin") : throw new ArgumentException("not a name of a secret", nameof(name));

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameForm();
}

/// <summary>For tests: nothing on disk.</summary>
internal sealed class MemorySecrets : ISecretStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> all = new(StringComparer.Ordinal);
    public string Get(string name) => all.GetValueOrDefault(name, "");
    public bool Set(string name, string value)
    {
        if (value.Length == 0) all.TryRemove(name, out _); else all[name] = value;
        return true;
    }
}

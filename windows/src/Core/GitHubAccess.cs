using System.Diagnostics;
using System.Security.Cryptography;

namespace PullPing;

/// <summary>
/// The tokens of the accounts, and the renewal of a read-only sign-in: under `renew-&lt;ACCOUNT ID&gt;.lock` in the `locks` folder, tried for `LockWait`, never without it,
/// because both old tokens stop working.
/// </summary>
/// <param name="access">The access token; null or "" = none.</param>
/// <param name="refresh">The refresh token; null or "" = the access token can't be renewed.</param>
/// <param name="save">Stores the new pair; false when it could not (write failed, account removed meanwhile).</param>
/// <param name="locks">The folder of the lock files; null = the data folder.</param>
internal sealed class GitHubAccess(IHttp http, Func<Account, string?> access, Func<Account, string?>? refresh = null, Func<Account, OAuthTokens, Task<bool>>? save = null, string? locks = null)
{
    /// <summary>Longer than a request may take (60 s).</summary>
    internal static readonly TimeSpan LockWait = TimeSpan.FromSeconds(90);

    internal IHttp Http { get; } = http;
    internal Func<Account, string?> Access { get; } = access;
    internal Func<Account, string?> Refresh { get; } = refresh ?? (_ => null);
    internal Func<Account, OAuthTokens, Task<bool>> Save { get; } = save ?? ((_, _) => Task.FromResult(true));
    internal string Locks => locks ?? AppHome.Folder;

    /// <summary>
    /// With the stored tokens (Swift's `keychain(save:)`). A secret that cannot be read (another Windows user, a copied folder, damage) makes the
    /// account "Sign in again": it counts as no token, and without both there is no renewal, so nothing is written over it.
    /// </summary>
    internal static GitHubAccess Stored(ISecretStore secrets, IHttp http, Func<Account, OAuthTokens, Task<bool>> save)
    {
        return new(http, account => Read(account.TokenService), account => Read(account.TokenService) is null ? null : Read(account.RefreshService), save);

        string? Read(string name)
        {
            try { return secrets.Get(name); }
            catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                EventLog.Error("secrets", $"could not read {name}", e);
                return null;
            }
        }
    }

    /// <summary>
    /// The one of the app and the command line. GitHub has ended the old pair already, so the new one must not get lost to a file that is busy for a moment:
    /// it is tried for `SaveFor`. Under the lock of the settings, where an account is removed before its secrets are: so a removed one never gets new ones,
    /// whoever removed it. Runs on the renewal's own thread.
    /// </summary>
    /// <param name="prefs">null = memory only.</param>
    /// <param name="isGone">The caller itself knows that the account was removed.</param>
    internal static GitHubAccess Stored(ISecretStore secrets, IHttp http, Prefs? prefs, Func<Account, bool>? isGone = null)
    {
        return Stored(secrets, http, async (account, tokens) =>
        {
            bool? Try()
            {
                if (isGone?.Invoke(account) == true || StoredWithout(account.Id)) return false;
                return Keychain.Save(tokens, account, secrets) ? true : null;
            }
            var clock = Stopwatch.StartNew();
            while (true)
            {
                bool? saved = null;
                try { saved = prefs is null ? Try() : prefs.Locked(Try); }
                catch (Exception e) when (e is CryptographicException || Live.IsFileTrouble(e)) { EventLog.Error("github", "renewed sign-in not saved yet", e); }
                if (saved is { } done) return done;
                if (clock.Elapsed >= SaveFor) return false;
                await Task.Delay(100);
            }
        });

        // The stored accounts can be read, and this one is not among them.
        bool StoredWithout(Guid id)
        {
            try { return prefs?.Get(DefaultsKey.Accounts) is { } stored && Json.List(stored, Account.FromJson).All(x => x.Id != id); }
            catch (DecodeException) { return false; }
        }
    }
    private static readonly TimeSpan SaveFor = TimeSpan.FromSeconds(10);

    /// <summary>Reads the account's token now. For one poll or one run, not to keep.</summary>
    internal AccountTransport Connect(Account account) => new(account, this, Access(account) ?? "");

    /// <summary>
    /// A working token in place of `rejected`; null when there is none to get (not renewable, or GitHub refused). Throws when GitHub could not
    /// be asked or the new pair was not saved.
    /// </summary>
    internal async Task<string?> Renew(Account account, string rejected)
    {
        if (string.IsNullOrEmpty(Refresh(account))) return null;
        // Not part of the caller's work: a window that closes must not end this between GitHub's answer and the save.
        return await Task.Run(async () =>
        {
            using var held = await Locked(account);
            return await Renewed(account, rejected);
        });
    }

    /// <summary>Runs under the lock: a refresh token works once, so a second renewal at the same time would lose the sign-in.</summary>
    private async Task<string?> Renewed(Account account, string rejected)
    {
        if (Access(account) is { Length: > 0 } token && token != rejected) return token;  // renewed while waiting for the lock
        if (Refresh(account) is not { Length: > 0 } old) return null;
        OAuthTokens tokens;
        try { tokens = await DeviceFlow.Refresh(old, account.ClientID ?? GitHubOAuth.ClientID, Http); }
        catch (DeviceFlowError e)
        {
            // GitHub rejected it for good: forget it so it is not re-sent every poll. The account stays "Token rejected".
            if (e.Kind == DeviceFlowError.Kinds.BadRefreshToken) await Save(account, new(rejected, ""));
            return null;
        }
        return await Save(account, tokens) ? tokens.Access : throw Failed(Words.Pc("Could not save the renewed GitHub sign-in to the keychain."));
    }

    /// <summary>The account's lock file. Never goes on without the lock: failing now is harmless, the next check tries again.</summary>
    private async Task<IDisposable> Locked(Account account)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                if (Files.TryLock(Path.Combine(Locks, $"renew-{account.Id.Upper()}.lock"), TimeSpan.Zero) is { } held) return held;
                if (clock.Elapsed >= LockWait) break;
                await Task.Delay(50);  // not `TryLock`'s own wait: that one keeps a thread
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { EventLog.Error("github", "no lock to renew a sign-in", e); }
        throw Failed("Could not lock the GitHub sign-in to renew it.");
    }

    private static AccountStatusException Failed(string why) => new(AccountStatus.Failed(why));
}

/// <summary>Sends an account's requests. When GitHub rejects the token (401: the request had no effect), renews it and sends the request once more.</summary>
internal sealed class AccountTransport(Account account, GitHubAccess github, string token) : IHttp
{
    private readonly string first = token;
    internal Account Account { get; } = account;
    internal GitHubAccess GitHub { get; } = github;
    /// <summary>The one in use now; "" = the account has none.</summary>
    internal string Token { get; private set; } = token;

    public async Task<HttpReply> Send(HttpCall call)
    {
        var used = Token;
        var reply = await GitHub.Http.Send(Signed(call, used));
        // Renewed once: a new token that is rejected too stays rejected.
        if (reply.Status != 401 || used != first || await GitHub.Renew(Account, used) is not { } renewed) return reply;
        Token = renewed;
        return await GitHub.Http.Send(Signed(call, renewed));
    }

    private static HttpCall Signed(HttpCall call, string token) => call.With("Authorization", $"bearer {token}");
}

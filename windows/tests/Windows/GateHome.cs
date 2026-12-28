namespace PullPing.Tests;

/// <summary>
/// Not a test: signs a test home in to the fake server, so that a run of the real app needs no clicks. `PULLPING_GATE_ACCOUNTS` =
/// "login=token,login=token/refresh". Without it nothing happens.
/// </summary>
public sealed class GateHome
{
    [Fact]
    public void SignsIn()
    {
        if (Environment.GetEnvironmentVariable("PULLPING_GATE_ACCOUNTS") is not { Length: > 0 } wanted) return;
        Assert.True(AppHome.IsTest, "only in a test home");
        var secrets = SecretFiles.Default;
        var accounts = new List<Account>();
        foreach (var one in wanted.Split(','))
        {
            var (login, tokens) = (one.Split('=')[0], one.Split('=')[1].Split('/'));
            var account = new Account(login, authKind: tokens.Length > 1 ? AuthKind.Oauth : AuthKind.Pat, clientID: tokens.Length > 1 ? GitHubOAuth.ClientID : null);
            Assert.True(tokens.Length > 1 ? Keychain.Save(new(tokens[0], tokens[1]), account, secrets) : secrets.Set(account.TokenService, tokens[0]));
            accounts.Add(account);
        }
        var prefs = Prefs.File();
        prefs.Save(accounts, prefs.Accounts);
        prefs.Set(DefaultsKey.DidShowWelcome, true);
    }
}

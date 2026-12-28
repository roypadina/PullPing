using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PullPing.Tests;

/// <summary>
/// The stored sign-in with several programs, a program that dies, and files that cannot be read. On Windows with its own protection, elsewhere
/// with a stand-in. What Swift tests too: `GitHubAccessTests`, `DeviceFlowTests`.
/// </summary>
public sealed class GitHubAccessWindowsTests : IDisposable
{
    private const string ChildFolder = "PULLPING_TEST_RENEW", ChildDies = "PULLPING_TEST_DIES";
    private static readonly Account Dana = new("dana", new Guid("3f2504e0-4f89-41d3-9a0c-0305e82c3301"), authKind: AuthKind.Oauth, clientID: GitHubOAuth.ReadOnlyClientID);

    private readonly TestFolder dir = new();
    public void Dispose() => dir.Dispose();

    private sealed class StandIn : ISecretWrap
    {
        public string Protect(string plain) => "wrapped:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));
        public string Unprotect(string stored) => stored.StartsWith("wrapped:", StringComparison.Ordinal) ? Encoding.UTF8.GetString(Convert.FromBase64String(stored[8..])) : throw new CryptographicException("the stored secret is damaged");
    }

    /// <summary>GitHub in a folder, for several programs: `valid` holds the number of the pair that works, `renewals` one line for each request to renew.</summary>
    private sealed class FolderGitHub(string folder) : IHttp
    {
        private string At(string name) => Path.Combine(folder, name);
        internal int Valid => int.Parse(File.ReadAllText(At("valid")));
        internal string[] Renewals => File.Exists(At("renewals")) ? File.ReadAllLines(At("renewals")) : [];

        public async Task<HttpReply> Send(HttpCall call)
        {
            HttpReply reply;
            using (Files.Lock(At("github.lock"), TimeSpan.FromSeconds(30)))
            {
                if (call.Url == "https://github.com/login/oauth/access_token")
                {
                    var works = Encoding.ASCII.GetString(call.Body!) == $"client_id={GitHubOAuth.ReadOnlyClientID}&grant_type=refresh_token&refresh_token=ghr_{Valid}";
                    File.AppendAllText(At("renewals"), works ? "renewed\n" : "refused\n");
                    if (works) File.WriteAllText(At("valid"), $"{Valid + 1}");
                    reply = FakeTransport.Reply(200, works ? $$"""{"access_token":"ghu_{{Valid}}","refresh_token":"ghr_{{Valid}}","expires_in":28800}""" : """{"error":"bad_refresh_token"}""");
                }
                else reply = FakeTransport.Reply(call.Header("Authorization") == $"bearer ghu_{Valid}" ? 200 : 401, "{}");
            }
            await Task.Delay(100);  // the others come in meanwhile
            return reply;
        }
    }

    private static SecretFiles Secrets(string folder) => new(Path.Combine(folder, "secrets"), OperatingSystem.IsWindows() ? new WindowsSecrets() : new StandIn());
    private static readonly HttpCall AnyCall = new("GET", "https://api.github.com/user", ValueMap.Of<string, string>());

    /// <summary>An expired access token with a refresh token that works.</summary>
    private (FolderGitHub GitHub, SecretFiles Secrets) Expired()
    {
        dir.Write("0", "valid");
        var secrets = Secrets(dir.Path);
        Assert.True(Keychain.Save(new("ghu_expired", "ghr_0"), Dana, secrets));
        return (new(dir.Path), secrets);
    }

    private GitHubAccess Access(IHttp http, ISecretStore secrets, string? locks = null)
    {
        var stored = GitHubAccess.Stored(secrets, http, (account, tokens) => Task.FromResult(Keychain.Save(tokens, account, secrets)));
        return new(http, stored.Access, stored.Refresh, stored.Save, locks ?? dir["locks"]);
    }

    private Process Child(bool dies = false)
    {
        var program = Path.Combine(AppContext.BaseDirectory, "PullPing.Core.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        var info = new ProcessStartInfo(program, ["--filter-method", $"*{nameof(GitHubAccessWindowsTests)}.{nameof(TestAsAnotherProgram)}"]) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment[ChildFolder] = dir.Path;
        info.Environment[AppHome.Variable] = dir["data"];
        if (dies) info.Environment[ChildDies] = "1";
        var child = Process.Start(info)!;
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        return child;
    }

    /// <summary>Not a test of its own: what the programs started by the tests below do.</summary>
    [Fact]
    public async Task TestAsAnotherProgram()
    {
        if (Environment.GetEnvironmentVariable(ChildFolder) is not { Length: > 0 } folder) return;
        var secrets = Secrets(folder);
        var github = GitHubAccess.Stored(secrets, new FolderGitHub(folder), (account, tokens) =>
        {
            if (Environment.GetEnvironmentVariable(ChildDies) == "1") Process.GetCurrentProcess().Kill();
            return Task.FromResult(Keychain.Save(tokens, account, secrets));
        });
        var reply = await github.Connect(Dana).Send(AnyCall);
        File.WriteAllText(Path.Combine(folder, $"status-{Environment.ProcessId}"), $"{reply.Status}");
    }

    [Fact]
    public void TestSeveralProgramsRenewOnce()
    {
        var (github, secrets) = Expired();
        var children = Enumerable.Range(0, 4).Select(_ => Child()).ToList();
        foreach (var child in children)
        {
            Assert.True(child.WaitForExit(60_000));
            Assert.Equal(0, child.ExitCode);
            Assert.Equal("200", dir.Text($"status-{child.Id}"));
            child.Dispose();
        }
        Assert.Equal(["renewed"], github.Renewals);
        Assert.Equal(("ghu_1", "ghr_1"), (secrets.Get(Dana.TokenService), secrets.Get(Dana.RefreshService)));
    }

    /// <summary>The refresh token is used up and the new pair is gone: "Sign in again", asked once and not on every check. The dead program's lock is free.</summary>
    [Fact]
    public async Task TestAProgramThatDiesBeforeItStoresTheNewPair()
    {
        var (github, secrets) = Expired();
        using (var child = Child(dies: true)) Assert.True(child.WaitForExit(60_000));
        Assert.Equal(["renewed"], github.Renewals);
        Assert.Equal("ghr_0", secrets.Get(Dana.RefreshService));
        for (var i = 0; i < 3; i++) Assert.Equal(401, (await Access(github, secrets, dir["data"]).Connect(Dana).Send(AnyCall)).Status);
        Assert.Equal(["renewed", "refused"], github.Renewals);
        Assert.Equal(("ghu_expired", ""), (secrets.Get(Dana.TokenService), secrets.Get(Dana.RefreshService)));
    }

    /// <summary>Stops being able to store one name.</summary>
    private sealed class HalfStored(ISecretStore store, string refused) : ISecretStore
    {
        internal bool Works { get; set; }
        public string Get(string name) => store.Get(name);
        public bool Set(string name, string value) => (Works || name != refused) && store.Set(name, value);
    }

    /// <summary>The refresh token goes first: with it alone the next check gets a new pair.</summary>
    [Fact]
    public async Task TestOnlyTheRefreshTokenWasStored()
    {
        var (github, files) = Expired();
        var secrets = new HalfStored(files, Dana.TokenService);
        var error = await Assert.ThrowsAsync<AccountStatusException>(() => Access(github, secrets).Connect(Dana).Send(AnyCall));
        Assert.Equal(AccountStatus.Failed("Could not save the renewed GitHub sign-in to Windows."), error.Status);
        Assert.Equal(("ghu_expired", "ghr_1"), (secrets.Get(Dana.TokenService), secrets.Get(Dana.RefreshService)));
        secrets.Works = true;
        Assert.Equal(200, (await Access(github, secrets).Connect(Dana).Send(AnyCall)).Status);
        Assert.Equal(("ghu_2", "ghr_2"), (secrets.Get(Dana.TokenService), secrets.Get(Dana.RefreshService)));
    }

    /// <summary>"Sign in again", and both files stay as they are.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TestAStoredTokenThatCannotBeRead(bool access)
    {
        var (github, secrets) = Expired();
        var (damaged, other) = access ? (Dana.TokenService, Dana.RefreshService) : (Dana.RefreshService, Dana.TokenService);
        dir.Write("damaged", "secrets", damaged + ".bin");
        var before = dir.Text("secrets", other + ".bin");
        var connection = Access(github, secrets).Connect(Dana);
        Assert.Equal(access ? "" : "ghu_expired", connection.Token);
        Assert.Equal(401, (await connection.Send(AnyCall)).Status);
        Assert.Empty(github.Renewals);
        Assert.Equal(("damaged", before), (dir.Text("secrets", damaged + ".bin"), dir.Text("secrets", other + ".bin")));
    }

    [Fact]
    public async Task TestNoLockNoRenewal()
    {
        var (github, secrets) = Expired();
        var error = await Assert.ThrowsAsync<AccountStatusException>(() => Access(github, secrets, dir.Write("a file", "no folder")).Connect(Dana).Send(AnyCall));
        Assert.Equal(AccountStatus.Failed("Could not lock the GitHub sign-in to renew it."), error.Status);
        Assert.Empty(github.Renewals);
    }

    /// <summary>The page opens in the browser, so it must be GitHub's.</summary>
    [Theory]
    [InlineData("https://github.com/login/device", true)]
    [InlineData("http://github.com/login/device", false)]
    [InlineData("https://github.com.example.org/login/device", false)]
    [InlineData("https://github.com@example.org/login/device", false)]
    [InlineData("file:///C:/Windows/notepad.exe", false)]
    public async Task TestTheSignInPageIsGitHubs(string page, bool taken)
    {
        var http = new FakeTransport(_ => FakeTransport.Reply(200, $$"""{"device_code":"dev-1","user_code":"WDJB-MJHT","verification_uri":"{{page}}","expires_in":900,"interval":5}"""));
        if (taken) Assert.Equal(page, (await DeviceFlow.Start(http)).VerificationURI.Text);
        else Assert.Equal(new DeviceFlowError(DeviceFlowError.Kinds.Failed, "Unexpected response from GitHub."), await Assert.ThrowsAsync<DeviceFlowError>(() => DeviceFlow.Start(http)));
    }

    [Fact]
    public async Task TestTheFormIsEncodedAsOnTheMac()
    {
        var http = new FakeTransport(_ => FakeTransport.Reply(200, """{"access_token":"ghu_1"}"""));
        await DeviceFlow.Refresh(" !\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~é\n", "client-1", http);
        // Swift's own output for this text.
        Assert.Equal("client_id=client-1&grant_type=refresh_token&refresh_token=%20!%22%23$%25%26'()*+,-./:%3B%3C%3D%3E?@%5B%5C%5D%5E_%60%7B%7C%7D~%C3%A9%0A", Encoding.ASCII.GetString(http.Requests[0].Body!));
    }
}

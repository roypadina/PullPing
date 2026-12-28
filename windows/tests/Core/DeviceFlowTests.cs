// TestInstallations omits URLRequest's cache-policy assertion. WebHttp uses an uncached client for all requests.

using System.Text;
using static PullPing.FakeTransport;

namespace PullPing.Tests;

public sealed class DeviceFlowTests
{
    private static readonly DeviceCode Code = new("dev-1", "WDJB-MJHT", new("https://github.com/login/device"), 900, 5);

    private static FakeTransport Transport(params string[] bodies)
    {
        var queue = new Queue<string>(bodies);
        return new(_ => Reply(200, queue.Dequeue()));
    }

    [Fact]
    public async Task TestStart()
    {
        var fake = Transport("""{"device_code":"dev-1","user_code":"WDJB-MJHT","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}""");
        var started = await DeviceFlow.Start(fake, "client-1");
        Assert.Equal(Code, started);
        var request = fake.Requests[0];
        Assert.Equal("https://github.com/login/device/code", request.Url);
        Assert.Equal("application/json", request.Header("Accept"));
        Assert.Equal("client_id=client-1&scope=repo%20read:org", Encoding.UTF8.GetString(request.Body!));
    }

    [Fact]
    public async Task TestPendingThenToken()
    {
        var sleeps = new List<int>();
        var fake = Transport("""{"error":"authorization_pending"}""", """{"access_token":"gho_test","token_type":"bearer","scope":"repo"}""");
        var tokens = await DeviceFlow.Poll(Code, fake, "client-1", seconds =>
        {
            sleeps.Add(seconds);
            return Task.CompletedTask;
        });
        Assert.Equal(new OAuthTokens("gho_test", ""), tokens);
        Assert.Equal([5, 5], sleeps);
        Assert.Contains("grant_type=urn:ietf:params:oauth:grant-type:device_code", Encoding.UTF8.GetString(fake.Requests[0].Body!));
    }

    [Fact]
    public async Task TestSlowDownAddsFiveSeconds()
    {
        var sleeps = new List<int>();
        var fake = Transport("""{"error":"slow_down"}""", """{"error":"slow_down","interval":20}""", """{"access_token":"gho_test"}""");
        await DeviceFlow.Poll(Code, fake, "client-1", seconds =>
        {
            sleeps.Add(seconds);
            return Task.CompletedTask;
        });
        Assert.Equal([5, 10, 20], sleeps);
    }

    [Fact]
    public async Task TestErrorsThrow()
    {
        foreach (var (body, expected) in new[]
        {
            ("""{"error":"expired_token"}""", DeviceFlowError.Kinds.Expired),
            ("""{"error":"access_denied"}""", DeviceFlowError.Kinds.Denied),
            ("""{"error":"device_flow_disabled"}""", DeviceFlowError.Kinds.Disabled),
            ("""{"error":"incorrect_client_credentials"}""", DeviceFlowError.Kinds.BadClient),
        })
        {
            var error = await Assert.ThrowsAsync<DeviceFlowError>(() => DeviceFlow.Poll(Code, Transport(body), "client-1", _ => Task.CompletedTask));
            Assert.Equal(new DeviceFlowError(expected), error);
        }
    }

    // OAuth apps with expiring tokens also send a refresh token.
    [Fact]
    public async Task TestExpiringTokensKeepTheRefreshToken()
    {
        var fake = Transport("""{"access_token":"gho_test","expires_in":28800,"refresh_token":"ghr_test","refresh_token_expires_in":15897600,"token_type":"bearer","scope":""}""");
        var tokens = await DeviceFlow.Poll(Code, fake, "client-1", _ => Task.CompletedTask);
        Assert.Equal(new OAuthTokens("gho_test", "ghr_test"), tokens);
    }

    [Fact]
    public async Task TestRefresh()
    {
        var fake = Transport("""{"access_token":"gho_new","expires_in":28800,"refresh_token":"ghr_new","refresh_token_expires_in":15897600,"token_type":"bearer"}""");
        var tokens = await DeviceFlow.Refresh("ghr_old", "client-1", fake);
        Assert.Equal(new OAuthTokens("gho_new", "ghr_new"), tokens);
        var request = fake.Requests[0];
        Assert.Equal("https://github.com/login/oauth/access_token", request.Url);
        Assert.Equal("POST", request.Method);
        // Device-flow tokens refresh without a client secret.
        Assert.Equal("client_id=client-1&grant_type=refresh_token&refresh_token=ghr_old", Encoding.UTF8.GetString(request.Body!));
    }

    [Fact]
    public async Task TestBadRefreshTokenThrows()
    {
        var fake = Transport("""{"error":"bad_refresh_token","error_description":"The refresh token passed is incorrect or expired."}""");
        var error = await Assert.ThrowsAsync<DeviceFlowError>(() => DeviceFlow.Refresh("ghr_old", "client-1", fake));
        Assert.Equal(new DeviceFlowError(DeviceFlowError.Kinds.BadRefreshToken), error);
    }

    [Fact]
    public void TestAvailableWithClientID()
    {
        Assert.NotEmpty(GitHubOAuth.ClientID);
        Assert.True(GitHubOAuth.IsAvailable);
    }

    [Fact]
    public void TestOnlyTheReadOnlyClientMakesAnAccountReadOnly()
    {
        Assert.True(new Account("dana", authKind: AuthKind.Oauth, clientID: GitHubOAuth.ReadOnlyClientID).IsReadOnly);
        Assert.False(new Account("dana", authKind: AuthKind.Oauth, clientID: GitHubOAuth.ClientID).IsReadOnly);
        Assert.False(new Account("dana").IsReadOnly);
    }

    // A read-only account posts through an enabled account with write access for the same user.
    [Fact]
    public void TestADraftIsPostedByAnAccountThatMayWrite()
    {
        var own = new Account("dana", authKind: AuthKind.Oauth, clientID: GitHubOAuth.ReadOnlyClientID);
        var other = new Account("erin");
        var off = new Account("dana", enabled: false);
        var writes = new Account("Dana");
        Assert.Equal(own, DraftPost.AccountFor(own.Id, [own, other, off]));
        Assert.Equal(writes, DraftPost.AccountFor(own.Id, [own, other, off, writes]));
        var signedIn = new Account("dana", authKind: AuthKind.Oauth, clientID: GitHubOAuth.ClientID);
        Assert.Equal(signedIn, DraftPost.AccountFor(own.Id, [own, writes, signedIn])); // A token may be unable to write.
        Assert.Equal(off, DraftPost.AccountFor(off.Id, [writes, off])); // One that may write posts itself.
        Assert.Null(DraftPost.AccountFor(Guid.NewGuid(), [own, writes]));
    }

    [Fact]
    public async Task TestInstallations()
    {
        static async Task<ValueList<GitHubClient.Installation>> Found(int status, string body, params (string, string)[] headers)
        {
            var fake = new FakeTransport(_ => Reply(status, body, headers));
            var found = await new GitHubClient(fake, "ghu_x").Installations();
            var request = fake.Requests.First();
            Assert.Equal("/user/installations", new Uri(request.Url).AbsolutePath);
            Assert.Equal("bearer ghu_x", request.Header("Authorization"));
            return found;
        }

        var none = await Found(200, """{"total_count":0,"installations":[]}""");
        Assert.Empty(none);
        var some = await Found(200, """{"total_count":4,"installations":[{"account":{"login":"octo-org"},"suspended_at":null},{"account":{"login":"dana"}},{"account":{"login":"old-org"},"suspended_at":"2026-01-01T00:00:00Z"},{"account":{"slug":"octo-enterprise"}}]}""");
        Assert.Equal(["dana", "octo-enterprise", "octo-org", "old-org"], some.Select(x => x.Owner));
        Assert.Equal(["old-org"], some.Where(x => x.Suspended).Select(x => x.Owner));

        // An unknown installation status must remain distinguishable from an empty list.
        (int Status, string Body, (string, string)[] Headers, AccountStatus Expected)[] errors =
        [
            (401, "{}", [], AccountStatus.BadToken),
            (403, "{}", [], AccountStatus.Failed("HTTP 403")),
            (200, "{}", [], AccountStatus.Failed("Empty response")),
            (200, """{"installations":[]}""", [("X-GitHub-SSO", "partial-results; organizations=1")], AccountStatus.SsoRequired),
        ];
        foreach (var (status, body, headers, expected) in errors)
        {
            var error = await Assert.ThrowsAsync<AccountStatusException>(() => Found(status, body, headers));
            Assert.Equal(expected, error.Status);
        }
    }
}

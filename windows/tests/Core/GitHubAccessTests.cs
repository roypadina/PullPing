// TestACancelledCallerDoesNotLoseTheNewPair checks cancellation of the caller's wait.
// IHttp.Send and GitHubClient.Me have no cancellation parameter for the underlying request.

using System.Text;
using static PullPing.FakeTransport;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class GitHubAccessTests : IDisposable
{
    // A refresh token works once, and renewal invalidates the previous access token.
    private sealed class World
    {
        private readonly Lock gate = new();
        private OAuthTokens pair = new("ghu_0", "ghr_0");
        private OAuthTokens valid = new("expired", "ghr_0");
        private int count;

        internal Func<HttpReply>? Renewal { get; set; }
        internal OAuthTokens Reads { get { lock (gate) return pair; } }
        internal bool IsSignedIn { get { lock (gate) return pair == valid; } }

        internal string Access() => Reads.Access;
        internal string Refresh() => Reads.Refresh;
        internal bool Save(OAuthTokens tokens)
        {
            lock (gate) pair = tokens;
            return true;
        }

        internal HttpReply Respond(HttpCall request)
        {
            if (new Uri(request.Url).Host == "github.com")
            {
                if (Renewal is { } renewal) return renewal();
                var form = Encoding.UTF8.GetString(request.Body ?? []);
                lock (gate)
                {
                    if (!form.EndsWith($"refresh_token={valid.Refresh}", StringComparison.Ordinal))
                        return Reply(200, """{"error":"bad_refresh_token"}""");
                    count++;
                    valid = new($"ghu_{count}", $"ghr_{count}");
                    return Reply(200, $$"""{"access_token":"{{valid.Access}}","refresh_token":"{{valid.Refresh}}","expires_in":28800}""");
                }
            }

            lock (gate)
            {
                if (request.Header("Authorization") != $"bearer {valid.Access}") return Reply(401, "{}");
            }
            return Reply(200, """{"data":{"viewer":{"login":"dana"},"node":{"headRefOid":"abc","state":"OPEN"}}}""");
        }
    }

    private readonly World world = new();
    private readonly Account account = new("dana", authKind: AuthKind.Oauth, clientID: GitHubOAuth.ReadOnlyClientID);
    private readonly TestFolder folder = new();
    private readonly FakeTransport fake;

    public GitHubAccessTests() => fake = new(world.Respond, TimeSpan.FromMilliseconds(20));

    private string Locks => folder["locks"];
    private int Renewals => fake.Requests.Count(call => new Uri(call.Url).Host == "github.com");

    public void Dispose() => folder.Dispose();

    private GitHubAccess Github() => new(fake, _ => world.Access(), _ => world.Refresh(),
        (_, tokens) => Task.FromResult(world.Save(tokens)), Locks);

    private static async Task<AccountStatus> Status(AccountTransport connection)
    {
        try { return (await new GitHubClient(connection, connection.Token).Me()).Status; }
        catch (AccountStatusException error) { return error.Status; }
        catch (Exception error) { return AccountStatus.Failed(error.Message); }
    }

    [Fact]
    public async Task TestAnExpiredTokenIsRenewedOnceForAllRequests()
    {
        var connection = Github().Connect(account);
        for (var i = 0; i < 3; i++) Assert.Equal(AccountStatus.Ok, await Status(connection));
        Assert.Equal(1, Renewals);
        Assert.Equal(5, fake.Requests.Count); // Rejected, renewed, sent again, two more.
        Assert.Equal("ghu_1", connection.Token);
        Assert.True(world.IsSignedIn);
        var form = Encoding.UTF8.GetString(Assert.IsType<byte[]>(fake.Requests[1].Body));
        Assert.Contains($"client_id={GitHubOAuth.ReadOnlyClientID}&", form);
    }

    // The poller, background runs and the command each use their own access.
    [Fact]
    public async Task TestRenewalsAtTheSameTimeKeepTheSignIn()
    {
        var connections = Enumerable.Range(0, 6).Select(_ => Github().Connect(account)).ToArray();
        var results = await Task.WhenAll(connections.Select(Status));
        Assert.Equal(Enumerable.Repeat(AccountStatus.Ok, 6), results);
        Assert.Equal(1, Renewals);
        Assert.True(world.IsSignedIn);
    }

    // A second exclusive open of the file stands for the lock another process holds.
    [Fact]
    public async Task TestWaitsForAnotherProcessAndTakesItsToken()
    {
        Task<AccountStatus> result;
        using (var held = Files.TryLock(Path.Combine(Locks, $"renew-{account.Id.Upper()}.lock"), TimeSpan.Zero))
        {
            Assert.NotNull(held);
            var connection = Github().Connect(account);
            result = Task.Run(() => Status(connection));
            await Task.Delay(300);
            Assert.Equal(0, Renewals);
            var tokens = await DeviceFlow.Refresh("ghr_0", "other-process", new FakeTransport(world.Respond));
            Assert.True(world.Save(tokens));
        }
        Assert.Equal(AccountStatus.Ok, await result);
        Assert.Equal(0, Renewals);
        Assert.True(world.IsSignedIn);
    }

    [Fact]
    public async Task TestARefusedRenewalIsTokenRejectedAndNotAskedAgain()
    {
        world.Renewal = () => Reply(200, """{"error":"bad_refresh_token"}""");
        for (var i = 0; i < 2; i++) Assert.Equal(AccountStatus.BadToken, await Status(Github().Connect(account)));
        Assert.Equal(1, Renewals);
        Assert.Equal(new OAuthTokens("ghu_0", ""), world.Reads);
    }

    [Fact]
    public async Task TestAGatewayErrorIsNoRefusal()
    {
        foreach (var (code, body) in new[] { (502, "<html>Bad gateway</html>"), (429, """{"message":"Too many requests"}""") })
        {
            world.Renewal = () => Reply(code, body);
            Assert.Equal(AccountStatus.Failed("GitHub could not renew the sign-in right now."), await Status(Github().Connect(account)));
            Assert.Equal("ghr_0", world.Refresh());
        }
    }

    [Fact]
    public async Task TestOfflineThenOnline()
    {
        var connection = Github().Connect(account);
        world.Renewal = () => throw new OfflineException("No connection");
        Assert.Equal(AccountStatus.Offline, await Status(connection));
        Assert.Equal(new OAuthTokens("ghu_0", "ghr_0"), world.Reads);
        world.Renewal = null;
        Assert.Equal(AccountStatus.Ok, await Status(connection));
        Assert.True(world.IsSignedIn);
    }

    [Fact]
    public async Task TestACancelledCallerDoesNotLoseTheNewPair()
    {
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var access = new GitHubAccess(fake, _ => world.Access(), _ => world.Refresh(), async (_, tokens) =>
        {
            saving.SetResult();
            await allowSave.Task;
            return world.Save(tokens);
        }, Locks);
        var connection = access.Connect(account);
        using var stop = new CancellationTokenSource();
        var request = Status(connection);
        var caller = request.WaitAsync(stop.Token);
        try
        {
            var first = await Task.WhenAny(saving.Task, request).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(saving.Task, first);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller);
        }
        finally
        {
            allowSave.SetResult();
        }
        await request;
        Assert.Equal("ghu_1", world.Access());
        Assert.True(world.IsSignedIn);
    }

    // Classic and fine-grained tokens and a sign-in that never expires have no refresh token.
    [Fact]
    public async Task TestOtherAccountsAreSentAsTheyAre()
    {
        var direct = new FakeTransport(call => Reply(call.Header("Authorization") == "bearer good" ? 200 : 401,
            """{"data":{"viewer":{"login":"dana"}}}"""));
        (AuthKind Kind, string? Client)[] accounts = [(AuthKind.Pat, null), (AuthKind.Oauth, null), (AuthKind.Oauth, GitHubOAuth.ClientID)];
        foreach (var (kind, client) in accounts)
        {
            foreach (var (token, expected) in new[] { ("good", AccountStatus.Ok), ("bad", AccountStatus.BadToken) })
            {
                var before = direct.Requests.Count;
                var access = new GitHubAccess(direct, _ => token, _ => "", (_, _) =>
                {
                    Assert.Fail("saved");
                    return Task.FromResult(true);
                }, Locks);
                Assert.Equal(expected, await Status(access.Connect(new Account("dana", authKind: kind, clientID: client))));
                Assert.Equal(before + 1, direct.Requests.Count);
            }
        }
        Assert.False(Directory.Exists(Locks));
    }

    // A post rejected with a 401 can be resent once because GitHub did not apply it.
    [Fact]
    public async Task TestAPostIsSentAgainOnceAfterTheRenewal()
    {
        var connection = Github().Connect(account);
        try { await new GitHubClient(connection, connection.Token).PostReview("PR_1", "abc", DraftPost.Event.Comment, "Hi"); }
        catch (AccountStatusException) { }
        var posts = fake.Requests.Where(call => new Uri(call.Url).Host == "api.github.com").ToArray();
        Assert.Equal(["bearer ghu_0", "bearer ghu_1"], posts.Select(x => x.Header("Authorization")));
        Assert.Equal(posts.FirstOrDefault()?.Body, posts.LastOrDefault()?.Body);
        Assert.Equal(1, Renewals);
    }

    [Fact]
    public async Task TestSessionCleanupRenews()
    {
        var readers = SessionCleanup.Readers([account], new TrackedState(), Github());
        var link = new SessionLink(new("octo-org/widgets", 1), AgentKind.Claude, "s", folder.Path, T0, "cli", "");
        await SessionCleanup.Resolve([link], ValueMap<string, SessionCleanup.Item>.Empty, readers, new FakeTransport(_ =>
        {
            Assert.Fail("not as the account");
            return Reply(500, "");
        }));
        Assert.Equal("bearer ghu_1", fake.Requests.LastOrDefault()?.Header("Authorization"));
        Assert.True(world.IsSignedIn);
    }
}

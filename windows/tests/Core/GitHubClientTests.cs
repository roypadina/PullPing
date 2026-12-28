using static PullPing.FakeTransport;
using static PullPing.TestSupport;

namespace PullPing.Tests;

[Collection("GitHub retry delay")]
public sealed class GitHubClientTests
{
    private static HttpReply Response(int code, params (string, string)[] headers) => Reply(code, "", headers);

    [Fact]
    public void TestErrorMapping()
    {
        Assert.Equal(AccountStatus.BadToken, GitHubClient.StatusOf(Response(401), [], false));
        Assert.Equal(AccountStatus.RateLimited(T0), GitHubClient.StatusOf(
            Response(403, ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "1800000000")), [], false));
        Assert.Equal(AccountStatus.RateLimited(T0), GitHubClient.StatusOf(Response(200, ("x-ratelimit-reset", "1800000000")),
            [new("RATE_LIMITED", "API rate limit exceeded")], false));
        Assert.Equal(AccountStatus.Failed("HTTP 403"), GitHubClient.StatusOf(Response(403), [], false));
        Assert.Equal(AccountStatus.SsoRequired, GitHubClient.StatusOf(Response(200),
            [new("FORBIDDEN", "Resource protected by organization SAML enforcement.")], true));

        // GitHub App and fine-grained tokens use permissions.
        static GraphQLError Refused(ValueList<string>? path) => new("FORBIDDEN", "Resource not accessible by integration", path);
        var ci = Refused(["nodes", "statusCheckRollup"]);
        Assert.Equal(AccountStatus.MissingPermission(""), GitHubClient.StatusOf(Response(200), [ci], true));
        Assert.Equal(AccountStatus.MissingPermission(""), GitHubClient.StatusOf(Response(200), [Refused(null)], true));

        // A refresh can fill in commit details separately if it lacks Contents access.
        GraphQLError[] commits =
        [
            Refused(["nodes", "commits", "nodes"]),
            Refused(["nodes", "viewerLatestReview", "commit"]),
            Refused(["nodes", "timelineItems", "nodes", "afterCommit"]),
            Refused(["nodes", "repository", "defaultBranchRef"]),
        ];
        Assert.Null(GitHubClient.StatusOf(Response(200), commits, true));
        Assert.Equal(AccountStatus.MissingPermission(""), GitHubClient.StatusOf(Response(200), [.. commits, ci], true));
        Assert.Equal(AccountStatus.Failed("HTTP 502"), GitHubClient.StatusOf(Response(502), [], false));
        Assert.Equal(AccountStatus.Failed("Boom"), GitHubClient.StatusOf(Response(200), [new("SOMETHING", "Boom")], false));
        Assert.Null(GitHubClient.StatusOf(Response(200), [new("NOT_FOUND", "Could not resolve")], true));
        Assert.Equal(AccountStatus.Offline, GitHubClient.StatusOf(new OfflineException("No connection")));
        Assert.Equal(AccountStatus.Offline, GitHubClient.StatusOf(new OfflineException("Timed out", new TimeoutException())));
        Assert.Equal(AccountStatus.BadToken, GitHubClient.StatusOf(new AccountStatusException(AccountStatus.BadToken)));
        Assert.Equal(StatusCase.Failed, GitHubClient.StatusOf(new UriFormatException()).Case);
    }

    [Fact]
    public async Task TestPermissionWarningAcrossRequests()
    {
        const string denied = "Resource not accessible by integration";
        var commit = $$"""{"type":"FORBIDDEN","message":"{{denied}}","path":["nodes",0,"commits","nodes",0]}""";
        var checks = $$"""{"type":"FORBIDDEN","message":"{{denied}}","path":["nodes",0,"statusCheckRollup"]}""";
        const string sso = """{"type":"FORBIDDEN","message":"Resource protected by organization SAML enforcement."}""";
        (string Error, AccountStatus? Warning)[][] sequences =
        [
            [(commit, null), (checks, AccountStatus.MissingPermission("")), (commit, AccountStatus.MissingPermission("")), (sso, AccountStatus.SsoRequired)],
        ];
        foreach (var sequence in sequences)
        {
            var replies = new Queue<(string Error, AccountStatus? Warning)>(sequence);
            var transport = new FakeTransport(_ =>
            {
                var reply = replies.Dequeue();
                return Reply(200, $$"""{"data":{"nodes":[null]},"errors":[{{reply.Error}}]}""");
            });
            var client = new GitHubClient(transport, "t");
            foreach (var step in sequence)
            {
                await client.Refresh(["PR_1"], since: null);
                Assert.Equal(step.Warning, client.Warning);
            }
        }
    }

    [Fact]
    public async Task TestRetriesGatewayErrorOnce()
    {
        var delay = GitHubClient.RetryDelay;
        GitHubClient.RetryDelay = TimeSpan.Zero;
        try
        {
            const string body = """{"data":{"viewer":{"login":"me","avatarUrl":"https://example.com/a.png"}}}""";
            var first = true;
            var flaky = new FakeTransport(_ =>
            {
                var reply = first ? Reply(502, "") : Reply(200, body);
                first = false;
                return reply;
            });
            var viewer = await new GitHubClient(flaky, "t").Me();
            Assert.Equal("me", viewer.Login);
            Assert.Equal(2, flaky.Requests.Count);
            var down = new FakeTransport(_ => Reply(502, ""));
            var error = await Assert.ThrowsAsync<AccountStatusException>(() => new GitHubClient(down, "t").Me());
            Assert.Equal(AccountStatus.Failed("HTTP 502"), error.Status);
            Assert.Equal(2, down.Requests.Count);
        }
        finally
        {
            GitHubClient.RetryDelay = delay;
        }
    }

    [Fact]
    public async Task TestClientThrowsMappedStatus()
    {
        var client = new GitHubClient(new FakeTransport(_ => Reply(401, """{"message":"Bad credentials"}""")), "t");
        var badToken = await Assert.ThrowsAsync<AccountStatusException>(() => client.Me());
        Assert.Equal(AccountStatus.BadToken, badToken.Status);
        var offline = new GitHubClient(new FakeTransport(_ => throw new OfflineException("Connection lost")), "t");
        var error = await Assert.ThrowsAsync<AccountStatusException>(() => offline.Discover());
        Assert.Equal(AccountStatus.Offline, error.Status);
    }

    [Fact]
    public async Task TestScopes()
    {
        Assert.Equal(["repo", "read:org"], GitHubClient.ScopesOf(Response(200, ("X-OAuth-Scopes", "repo, read:org"))));
        Assert.Empty(GitHubClient.ScopesOf(Response(200, ("X-OAuth-Scopes", "")))!);
        Assert.Null(GitHubClient.ScopesOf(Response(200)));
        Assert.Equal(AccountStatus.MissingScope("repo"), GitHubClient.ScopeStatus(["read:org"]));
        Assert.Equal(AccountStatus.MissingScope("repo"), GitHubClient.ScopeStatus([]));
        Assert.Null(GitHubClient.ScopeStatus(["public_repo"]));
        Assert.Null(GitHubClient.ScopeStatus(null)); // Fine-grained token.

        const string body = """{"data":{"viewer":{"login":"dana","avatarUrl":"https://avatars.githubusercontent.com/u/1"},"rateLimit":{"cost":1,"remaining":4999,"resetAt":"2026-10-29T11:00:00Z"}}}""";
        var client = new GitHubClient(new FakeTransport(_ => Reply(200, body, ("X-OAuth-Scopes", "gist, read:org"))), "t");
        var viewer = await client.Me();
        Assert.Equal("dana", viewer.Login);
        Assert.Equal(["gist", "read:org"], viewer.Scopes);
        Assert.Equal(AccountStatus.MissingScope("repo"), viewer.Status);

        // GitHub App user and installation tokens have no scopes despite the empty header.
        foreach (var token in new[] { "ghu_abc", "ghs_abc" })
        {
            var app = new GitHubClient(new FakeTransport(_ => Reply(200, body, ("X-OAuth-Scopes", ""))), token);
            var appViewer = await app.Me();
            Assert.Equal(AccountStatus.Ok, appViewer.Status);
            Assert.Null(appViewer.Scopes);
        }
    }

    [Fact]
    public void TestErrorPathDecoding()
    {
        const string json = """{"data":null,"errors":[{"type":"FORBIDDEN","path":["nodes",9,"commits","nodes",0],"message":"Resource not accessible by integration"},{"message":"Boom"}]}""";
        var decoded = GraphQLResponse<RateLimitHolder>.FromJson(Json.Parse(json), RateLimitHolder.FromJson);
        Assert.Equal(["nodes", "commits", "nodes"], decoded.Errors?.FirstOrDefault()?.Path);
        Assert.Null(decoded.Errors?.LastOrDefault()?.Path);
    }

    [Fact]
    public async Task TestBatching()
    {
        Assert.Equal([20, 20, 5], Enumerable.Range(0, 45).Chunk(20).Select(x => x.Length));
        Assert.Empty(Array.Empty<int>().Chunk(20));
        static int CountIDs(HttpCall call) => Json.Array(Operation(call).Variables["ids"]).Count;
        var transport = new FakeTransport(request =>
        {
            var nodes = string.Join(",", Enumerable.Repeat("null", CountIDs(request)));
            return Reply(200, $$"""{ "data": { "nodes": [{{nodes}}] } }""");
        });
        var (stamps, dropped) = await new GitHubClient(transport, "t").StampsOf(Enumerable.Range(0, 250).Select(i => $"PR_{i}").ToArray());
        Assert.Empty(stamps);
        Assert.Equal(250, dropped.Count);
        Assert.Equal([100, 100, 50], transport.Requests.Select(CountIDs));
        Assert.Equal(20, GitHubClient.RefreshBatch);
    }
}

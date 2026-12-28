// TestALateCommitListWaitsForTheNextPoll omits URLRequest's cache-policy assertion. WebHttp uses an uncached client for all requests.

using System.Text.Json.Nodes;
using static PullPing.FakeTransport;
using static PullPing.TestSupport;

namespace PullPing.Tests;

[Collection("GitHub retry delay")]
public sealed class CommitDetailsTests : IDisposable
{
    private const string CommitPath = "/repos/octo-org/widgets/pulls/1/commits?per_page=1&page=3";
    private const string ReviewPath = "/repos/octo-org/widgets/pulls/1/reviews/77";
    private const string TeamPath = "/repos/octo-org/widgets/pulls/1/requested_reviewers";
    private const string RepoPath = "/repos/octo-org/widgets";
    private readonly Account account = new("dana");
    private readonly Clock clock = new();
    private readonly StateStore store = new(null);
    private readonly FakeGitHub github = new();
    private readonly Dictionary<string, string> rest = [];
    private readonly FakeTransport transport;
    private readonly Poller poller;
    private readonly TimeSpan retryDelay = GitHubClient.RetryDelay;
    private int restStatus = 200;
    private (string, string)[] restHeaders = [];
    private string restBody = "{}";
    private bool refused = true;
    private bool teamRefused;
    private int commitCount = 3;

    public CommitDetailsTests()
    {
        transport = new(Respond);
        poller = new(transport, _ => "ghu_test", store, () => new AppSettings(), clock: clock);
    }

    public void Dispose() => GitHubClient.RetryDelay = retryDelay;

    private HttpReply Respond(HttpCall request)
    {
        if (request.Method == "GET")
        {
            if (restStatus != 200) return Reply(restStatus, restBody, restHeaders);
            var path = new Uri(request.Url).PathAndQuery;
            return rest.TryGetValue(path, out var body) ? Reply(200, body) : Reply(404, "{}");
        }

        var reply = github.Reply(request);
        if (Operation(request).Name != "Refresh") return reply;
        if (refused) reply = reply with { Body = WithoutCommits(reply.Body, commitCount) };
        if (teamRefused)
        {
            var json = Json.Object(Json.Parse(reply.Body));
            json["errors"] = Json.Parse("""[{"type":"FORBIDDEN","path":["nodes",0,"reviewRequests","nodes",0,"requestedReviewer"],"message":"Resource not accessible by integration"}]""");
            reply = reply with { Body = Json.Bytes(json, JsonStyle.Line) };
        }
        return reply;
    }

    private string[] Asked => transport.Requests.Where(x => x.Method == "GET").Select(x => new Uri(x.Url).AbsolutePath).ToArray();

    private static byte[] WithoutCommits(byte[] body, int count)
    {
        var json = Json.Object(Json.Parse(body));
        var nodes = Json.Array(json["data"]?["nodes"]);
        var errors = new JsonArray();
        for (var index = 0; index < nodes.Count; index++)
        {
            if (nodes[index] is not JsonObject node) continue;

            void Refuse(params string[] path)
            {
                var parts = new JsonArray("nodes", index);
                foreach (var field in path) parts.Add((JsonNode)field);  // `Add<T>` needs reflection, which is off
                errors.Add(new JsonObject
                {
                    ["type"] = "FORBIDDEN",
                    ["path"] = parts,
                    ["message"] = "Resource not accessible by integration",
                });
            }

            node["commits"] = new JsonObject { ["totalCount"] = count, ["nodes"] = new JsonArray((JsonNode?)null) };
            Refuse("commits", "nodes");
            if (node["viewerLatestReview"] is JsonObject viewer) viewer["commit"] = null;
            else node["viewerLatestReview"] = null;
            if (node["latestOpinionatedReviews"] is JsonObject reviews)
                foreach (var review in Json.Array(reviews["nodes"]).OfType<JsonObject>()) review["commit"] = null;
            Refuse("viewerLatestReview", "commit");
            Refuse("repository", "defaultBranchRef");
        }
        json["errors"] = errors;
        return Json.Bytes(json, JsonStyle.Line);
    }

    private void Set(string head, double minute, string author = "bob", string? myReview = null, string state = "OPEN")
    {
        var at = T0.Plus(minute * 60);
        var node = PrNode("PR_1", 1, at, author: author, state: state, head: head);
        if (myReview is not null)
        {
            var review = $$"""{ "fullDatabaseId": "77", "author": { "login": "dana" }, "state": "{{myReview}}", "submittedAt": "{{Iso(T0)}}", "commit": { "oid": "aaa1111" } }""";
            node = node.Replace("\"latestReviews\": { \"nodes\": [] },",
                $"\"latestReviews\": {{ \"nodes\": [] }}, \"latestOpinionatedReviews\": {{ \"nodes\": [{review}] }}, \"viewerLatestReview\": {review},", StringComparison.Ordinal);
        }
        github.Prs["PR_1"] = new(at, node, state);
        github.Involved = ["PR_1"];
        clock.Now = at.Plus(10);
    }

    private Task<PollReport> Poll() => poller.PollAll([account], PollReason.Timer);

    private void Newest(string sha, string login) =>
        rest[CommitPath] = $$"""[{ "sha": "{{sha}}", "author": { "login": "{{login}}" } }]""";

    private TrackedPR? Item => store.State.Prs.GetValueOrDefault("PR_1");

    private AccountResult? Result(PollReport report) => report.Results.GetValueOrDefault(account.Id);

    private static IEnumerable<bool> OwnPushes(PollReport report) =>
        report.Events.Where(x => x.Kind == EventKind.NewCommits).Select(x => x.IsOwn);

    [Fact]
    public async Task TestMyOwnPushIsMine()
    {
        Set("aaa1111", 0, author: "dana");
        await Poll();
        Set("bbb2222", 5, author: "dana");
        Newest("bbb2222", "dana");
        var mine = await Poll();
        Assert.Equal(AccountStatus.Ok, Result(mine)?.Status);
        Assert.Equal([true], OwnPushes(mine));

        Set("ccc3333", 10, author: "dana");
        Newest("ccc3333", "alice");
        var theirs = await Poll();
        var push = theirs.Events.First(x => x.Kind == EventKind.NewCommits);
        Assert.Equal("alice", push.Actor);
        Assert.False(push.IsOwn);
    }

    [Fact]
    public async Task TestMyOwnPushRightBeforeTheMergeIsMine()
    {
        Set("aaa1111", 0, author: "dana");
        await Poll();
        Set("bbb2222", 5, author: "dana", state: "MERGED");
        Newest("bbb2222", "dana");
        Assert.Equal([true], OwnPushes(await Poll()));
    }

    [Fact]
    public async Task TestALateCommitListWaitsForTheNextPoll()
    {
        Set("aaa1111", 0, author: "dana");
        await Poll();
        Set("bbb2222", 5, author: "dana");
        foreach (var late in new[] { "[]", """[{ "sha": "ccc3333", "author": { "login": "alice" } }]""" })
        {
            rest[CommitPath] = late;
            var report = await Poll();
            Assert.Equal(1, Result(report)?.Stats.Held);
            Assert.Empty(report.Events);
        }
        Newest("bbb2222", "dana");
        Assert.Equal([true], OwnPushes(await Poll()));
    }

    [Fact]
    public async Task TestAHeadPastTheListedCommitsIsNotWaitedFor()
    {
        commitCount = 251;
        Set("aaa1111", 0);
        await Poll();
        Set("bbb2222", 5);
        rest["/repos/octo-org/widgets/pulls/1/commits?per_page=1&page=250"] = """[{ "sha": "ccc3333", "author": { "login": "alice" } }]""";
        var report = await Poll();
        Assert.Equal(0, Result(report)?.Stats.Held);
        Assert.Equal(["someone"], report.Events.Where(x => x.Kind == EventKind.NewCommits).Select(x => x.Actor));
    }

    [Fact]
    public async Task TestTheCommitIReviewedIsAskedOnce()
    {
        rest[ReviewPath] = """{ "id": 77, "commit_id": "aaa1111" }""";
        Set("aaa1111", 0, myReview: "CHANGES_REQUESTED");
        await Poll();
        var pr = Assert.IsType<TrackedPR>(Item);
        Assert.Equal("aaa1111", pr.MyReview?.CommitOID);
        Assert.False(Attention.MovedSinceMyReview(pr));

        Set("bbb2222", 5, myReview: "CHANGES_REQUESTED");
        await Poll();
        pr = Assert.IsType<TrackedPR>(Item);
        Assert.True(Attention.MovedSinceMyReview(pr));
        Assert.Single(Asked, x => x.Contains("/reviews/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TestAReviewCommitThatCannotBeReadIsNotMoved()
    {
        Set("aaa1111", 0, myReview: "CHANGES_REQUESTED");
        await Poll();
        var pr = Assert.IsType<TrackedPR>(Item);
        Assert.Null(pr.MyReview?.CommitOID);
        Assert.False(Attention.MovedSinceMyReview(pr));
        Assert.NotEqual(Bucket.ReReview, Attention.BucketOf(pr));

        rest[ReviewPath] = """{ "id": 77, "commit_id": null }""";
        Set("aaa1111", 5, myReview: "CHANGES_REQUESTED");
        await Poll();
        Assert.True(Attention.MovedSinceMyReview(Assert.IsType<TrackedPR>(Item)));
    }

    [Fact]
    public async Task TestTheReviewCommitStaysKnownAfterTheMerge()
    {
        rest[ReviewPath] = """{ "id": 77, "commit_id": "aaa1111" }""";
        Set("aaa1111", 0, myReview: "APPROVED");
        await Poll();
        Set("aaa1111", 5, myReview: "APPROVED", state: "MERGED");
        await Poll();
        Assert.Equal(PRState.Merged, Item?.State);
        Assert.Equal("aaa1111", Item?.MyReview?.CommitOID);
    }

    [Fact]
    public async Task TestAReviewCommitMissedInAnOutageIsAskedAgain()
    {
        GitHubClient.RetryDelay = TimeSpan.Zero;
        rest[ReviewPath] = """{ "id": 77, "commit_id": "aaa1111" }""";
        restStatus = 503;
        Set("bbb2222", 0, myReview: "CHANGES_REQUESTED");
        await Poll();
        Assert.False(Attention.MovedSinceMyReview(Assert.IsType<TrackedPR>(Item)));
        restStatus = 200;
        await Poll();
        Assert.True(Attention.MovedSinceMyReview(Assert.IsType<TrackedPR>(Item)));
    }

    [Fact]
    public async Task TestAnOlderVersionsReviewIsReadOnceMore()
    {
        Set("aaa1111", 0, myReview: "CHANGES_REQUESTED");
        await Poll();
        store.Update(s =>
        {
            var pr = s.Prs["PR_1"];
            s.Prs = s.Prs.SetItem(pr.Id, pr with { MyReview = pr.MyReview is { } review ? review with { CommitUnknown = null } : null });
        });
        int Refreshes() => transport.Requests.Count(x => Operation(x).Name == "Refresh");
        var before = Refreshes();
        await Poll();
        Assert.True(Item?.MyReview?.CommitUnknown);
        await Poll();
        Assert.Equal(before + 1, Refreshes());
    }

    [Fact]
    public async Task TestDefaultBranchIsAskedOncePerRepository()
    {
        rest[RepoPath] = """{ "default_branch": "trunk" }""";
        Set("aaa1111", 0);
        github.Prs["PR_2"] = new(T0, PrNode("PR_2", 2, T0));
        github.Involved = ["PR_1", "PR_2"];
        await Poll();
        Set("aaa1111", 5);
        await Poll();
        Assert.Equal(["trunk", "trunk"], store.State.Prs.Values.Select(x => x.DefaultBranch));
        Assert.Equal([RepoPath], Asked);
    }

    [Fact]
    public async Task TestDefaultBranchIsAskedAgainWhenTheBaseChanged()
    {
        rest[RepoPath] = """{ "default_branch": "main" }""";
        Set("aaa1111", 0);
        await Poll();
        store.Update(s => s.Prs = s.Prs.SetItem("PR_1", s.Prs["PR_1"] with { BaseRef = "master", DefaultBranch = "master" }));
        Set("aaa1111", 5);
        await Poll();
        Assert.Equal("main", Item?.DefaultBranch);
    }

    [Fact]
    public async Task TestAnOutageOrRateLimitHoldsBackOnlyThePushedOne()
    {
        GitHubClient.RetryDelay = TimeSpan.Zero;
        Set("aaa1111", 0, author: "dana");
        github.Prs["PR_2"] = new(T0, PrNode("PR_2", 2, T0));
        github.Involved = ["PR_1", "PR_2"];
        await Poll();
        (int Status, (string, string)[] Headers, string Body)[] troubles =
        [
            (401, [], "{}"), (500, [], "{}"), (502, [], "{}"), (429, [], "{}"),
            (403, [("x-ratelimit-remaining", "0")], "{}"), (403, [("Retry-After", "60")], "{}"),
            (403, [], """{ "message": "You have exceeded a secondary rate limit" }"""),
        ];
        for (var i = 0; i < troubles.Length; i++)
        {
            (restStatus, restHeaders, restBody) = troubles[i];
            Set("bbb2222", (i + 1) * 5, author: "dana");
            github.Prs["PR_2"] = new(clock.Now, PrNode("PR_2", 2, clock.Now, body: $"edit {i}"));
            github.Involved = ["PR_1", "PR_2"];
            var report = await Poll();
            Assert.Equal(AccountStatus.Ok, Result(report)?.Status);
            Assert.Empty(report.Events);
            Assert.Equal("aaa1111", Item?.HeadOID);
            Assert.Equal(clock.Now, store.State.Prs.GetValueOrDefault("PR_2")?.UpdatedAt);
        }
        restStatus = 200;
        Newest("bbb2222", "dana");
        Assert.Equal([true], OwnPushes(await Poll()));
    }

    [Fact]
    public async Task TestAPullRequestIsNotHeldBackForever()
    {
        GitHubClient.RetryDelay = TimeSpan.Zero;
        Set("aaa1111", 0);
        await Poll();
        restStatus = 500;
        Set("bbb2222", 5, state: "MERGED");
        foreach (var (minutes, held) in new[] { (5, 1), (100, 1), (126, 0) })
        {
            clock.Now = T0.Plus(minutes * 60 + 10);
            var report = await Poll();
            Assert.Equal(held, Result(report)?.Stats.Held);
            Assert.Equal(held == 0, report.Events.Any(x => x.Kind == EventKind.NewCommits));
        }
        Assert.Equal(PRState.Merged, Item?.State);
    }

    [Fact]
    public async Task TestAnOldHoldDoesNotShortenTheNextOne()
    {
        GitHubClient.RetryDelay = TimeSpan.Zero;
        Set("aaa1111", 0, author: "dana");
        await Poll();
        restStatus = 500;
        Set("bbb2222", 5, author: "dana");
        await Poll();
        store.Update(s => s.Prs = s.Prs.SetItem("PR_1", s.Prs["PR_1"] with { HeadOID = "bbb2222", UpdatedAt = T0.Plus(300) }));
        await Poll();
        Set("ccc3333", 200, author: "dana");
        var report = await Poll();
        Assert.Equal(1, Result(report)?.Stats.Held);
        Assert.Empty(report.Events);
    }

    [Fact]
    public async Task TestALongOutageIsNotAskedForEveryPullRequest()
    {
        GitHubClient.RetryDelay = TimeSpan.Zero;
        var ids = Enumerable.Range(1, 10).Select(i => $"PR_{i}").ToList();
        void All(string head, double minute)
        {
            clock.Now = T0.Plus(minute * 60);
            for (var i = 0; i < ids.Count; i++) github.Prs[ids[i]] = new(clock.Now, PrNode(ids[i], i + 1, clock.Now, head: head));
            github.Involved = ids;
        }
        All("aaa1111", 0);
        await Poll();
        var before = Asked.Length;
        restStatus = 503;
        All("bbb2222", 5);
        Assert.Equal(10, Result(await Poll())?.Stats.Held);
        Assert.Equal(6, Asked.Length - before);
    }

    [Fact]
    public async Task TestNothingMoreIsAskedAfterARateLimit()
    {
        (restStatus, restHeaders) = (403, [("x-ratelimit-remaining", "0")]);
        Set("aaa1111", 0, myReview: "APPROVED");
        await Poll();
        Assert.Single(Asked);
        Assert.NotNull(Item);
    }

    private void TeamAsked(double minute)
    {
        var at = T0.Plus(minute * 60);
        var node = PrNode("PR_1", 1, at, author: "bob", teams: ["core"]);
        github.Prs["PR_1"] = new(at, node.Replace("""{ "__typename": "Team", "slug": "core" }""", "null", StringComparison.Ordinal));
        github.Involved = ["PR_1"];
        github.Requested = ["PR_1"];
        teamRefused = true;
        clock.Now = at.Plus(10);
    }

    [Fact]
    public async Task TestATeamsReviewRequestIsNoticed()
    {
        refused = false;
        Set("aaa1111", 0);
        await Poll();
        TeamAsked(5);
        rest[TeamPath] = """{ "users": [], "teams": [{ "slug": "core" }] }""";
        var report = await Poll();
        Assert.Equal(AccountStatus.Ok, Result(report)?.Status);
        Assert.Equal(["via team core"], report.Events.Where(x => x.Kind == EventKind.ReviewRequested).Select(x => x.Summary));
        Assert.Equal([TeamPath], Asked);
    }

    [Fact]
    public async Task TestATeamsReviewRequestIsNoticedDuringAnOutage()
    {
        GitHubClient.RetryDelay = TimeSpan.Zero;
        refused = false;
        Set("aaa1111", 0);
        await Poll();
        TeamAsked(5);
        restStatus = 503;
        var during = await Poll();
        Assert.Equal(AccountStatus.Ok, Result(during)?.Status);
        Assert.Equal([PREvent.UnknownTeam], during.Events.Where(x => x.Kind == EventKind.ReviewRequested).Select(x => x.Summary));
        restStatus = 200;
        rest[TeamPath] = """{ "users": [], "teams": [{ "slug": "core" }] }""";
        TeamAsked(10);
        Assert.Empty((await Poll()).Events);
        Assert.Equal(["core"], Item?.RequestedTeams);
    }

    [Fact]
    public async Task TestATeamsReviewRequestIsToldOnce()
    {
        GitHubClient.RetryDelay = TimeSpan.Zero;
        refused = false;
        TeamAsked(0);
        github.Requested = [];
        rest[TeamPath] = """{ "users": [], "teams": [{ "slug": "infra" }] }""";
        await Poll();
        Assert.Equal(["infra"], Item?.RequestedTeams);
        restStatus = 503;
        TeamAsked(5);
        Assert.Equal([PREvent.UnknownTeam], (await Poll()).Events.Select(x => x.Summary));
        restStatus = 200;
        rest[TeamPath] = """{ "users": [], "teams": [{ "slug": "infra" }, { "slug": "core" }] }""";
        TeamAsked(10);
        Assert.Empty((await Poll()).Events);
    }

    [Fact]
    public async Task TestATeamAskedAgainIsNew()
    {
        refused = false;
        var told = new List<ValueList<string>>();
        string[][] requests = [[], ["core"], [], ["core"]];
        for (var i = 0; i < requests.Length; i++)
        {
            clock.Now = T0.Plus(i * 300);
            github.Prs["PR_1"] = new(clock.Now, PrNode("PR_1", 1, clock.Now, author: "bob", teams: requests[i]));
            github.Involved = ["PR_1"];
            github.Requested = i == 0 ? [] : ["PR_1"];
            told.Add((await Poll()).Events.Select(x => x.Summary).ToValueList());
        }
        Assert.Equal([[], ["via team core"], [], ["via team core"]], told);
    }

    [Fact]
    public async Task TestATeamThatShowsAfterTheSearchIsTold()
    {
        refused = false;
        var told = new List<ValueList<string>>();
        (string[] Teams, bool Listed)[] requests = [([], false), ([], true), (["core"], true)];
        for (var i = 0; i < requests.Length; i++)
        {
            var (teams, listed) = requests[i];
            clock.Now = T0.Plus(i * 300);
            github.Prs["PR_1"] = new(clock.Now, PrNode("PR_1", 1, clock.Now, author: "bob", teams: teams));
            github.Involved = ["PR_1"];
            github.Requested = listed ? ["PR_1"] : [];
            told.Add((await Poll()).Events.Select(x => x.Summary).ToValueList());
        }
        Assert.Equal([[], [], ["via team core"]], told);
    }

    [Fact]
    public async Task TestATeamThatStaysHiddenIsSaid()
    {
        refused = false;
        Set("aaa1111", 0);
        await Poll();
        rest[TeamPath] = """{ "users": [], "teams": [{ "slug": "core" }] }""";
        TeamAsked(5);
        await Poll();
        var answer = rest[TeamPath];
        rest.Remove(TeamPath);
        TeamAsked(10);
        var report = await Poll();
        Assert.Equal(AccountStatus.MissingPermission(""), Result(report)?.Status);
        Assert.Equal(["core"], Item?.RequestedTeams);
        rest[TeamPath] = answer;
        TeamAsked(15);
        Assert.Empty((await Poll()).Events);
    }

    [Fact]
    public async Task TestAHiddenReviewerWithoutARefusalIsNotAsked()
    {
        refused = false;
        TeamAsked(0);
        teamRefused = false;
        await Poll();
        Assert.Empty(Asked);
    }

    [Fact]
    public async Task TestATokenWithAccessAsksNothingMore()
    {
        refused = false;
        Set("aaa1111", 0, myReview: "APPROVED");
        await Poll();
        Set("bbb2222", 5, myReview: "APPROVED");
        await Poll();
        Assert.Empty(Asked);
        Assert.Equal("aaa1111", Item?.MyReview?.CommitOID);
    }

    [Fact]
    public async Task TestAClosedPullRequestsReviewIsNotAsked()
    {
        Set("aaa1111", 0, myReview: "APPROVED", state: "MERGED");
        await Poll();
        Assert.DoesNotContain(Asked, x => x.Contains("/reviews/", StringComparison.Ordinal));
    }
}

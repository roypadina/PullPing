using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class PollerTests : IDisposable
{
    private readonly Account account = new Account(login: "dana");
    private readonly FakeGitHub github = new FakeGitHub();
    private readonly Clock clock = new Clock();
    private readonly TestFolder folder = new();
    public void Dispose() => folder.Dispose();

    private readonly StateStore store = new(null);
    private Poller MakePoller(IHttp? transport = null, bool trackIssues = true, bool owned = true, ValueList<string>? watch = null, ValueList<string>? exclude = null)
    {
        watch ??= [];
        exclude ??= [];

        var settings = new AppSettings();
        settings = settings with { TrackIssues = trackIssues };
        settings = settings with { WatchOwnedIssues = owned };
        settings = settings with { WatchedIssueRepos = watch };
        settings = settings with { ExcludedIssueRepos = exclude };
        return new Poller(transport ?? github.Transport, _ => "test-token", store, () => settings, clock: clock);
    }

    // PR_1: mine, CI pending. PR_2: bob's, requests my review.
    private void Seed()
    {
        github.Prs["PR_1"] = new FakeGitHub.PR(UpdatedAt: T0, Node: PrNode("PR_1", number: 1, updatedAt: T0, ci: "PENDING"));
        github.Prs["PR_2"] = new FakeGitHub.PR(UpdatedAt: T0, Node: PrNode("PR_2", number: 2, author: "bob", updatedAt: T0, requested: [Me]));
        github.Involved = ["PR_1", "PR_2"];
        github.Requested = ["PR_2"];
    }

    private async Task<AccountResult> Polled(Poller poller)
    {
        var result = await poller.Poll(account: account);
        return Assert.IsType<AccountResult>(result);
    }

    private string[][] RefreshedIDs() => github.Transport.Requests.Select(FakeTransport.Operation)
        .Where(x => x.Name == "Refresh").Select(x => Json.Texts(x.Variables["ids"]).ToArray()).ToArray();

    [Fact]
    public async Task TestBaselineThenIncrementalPoll()
    {
        Seed();
        var poller = MakePoller();
        var first = await Polled(poller);
        Assert.Equal(AccountStatus.Ok, first.Status);
        Assert.True(first.Stats.Baseline);
        Assert.True(first.Events.Count == 0);  // first sync is silent, even the review request
        Assert.Equal([2, 2, 1, 2], [first.Stats.Changed, first.Stats.New, first.Stats.Batches, first.Stats.Refreshed]);
        Assert.Equal([Role.ReviewRequested], store.State.Prs.Find("PR_2")?.Roles);
        Assert.Equal(T0, store.State.Prs.Find("PR_1")?.LastReadAt);  // baseline = read
        Assert.Equal(Bucket.Review, Attention.BucketOf(store.State.Prs["PR_2"]!));
        // alice comments on PR_2; PR_1 is unchanged but its CI is still pending.
        clock.Now = T0.Plus(180);
        var comment = $$"""{ "__typename": "IssueComment", "id": "IC_1", "createdAt": "{{Iso(T0.Plus(100))}}", "url": null, "body": "Ready?", "author": { "login": "alice" } }""";
        github.Prs["PR_2"] = new FakeGitHub.PR(UpdatedAt: T0.Plus(100), Node: PrNode("PR_2", number: 2, author: "bob", updatedAt: T0.Plus(100), requested: [Me], timeline: comment));
        var report = await poller.PollAll(accounts: [account], reason: PollReason.Timer);
        var result = Assert.IsType<AccountResult>(report.Results.Find(account.Id));
        Assert.False(result.Stats.Baseline);
        Assert.Equal(2, result.Stats.Tracked);
        Assert.Equal(["IC_1"], report.Events.Select(x => x.Id));
        Assert.Equal("PR_2", report.Events.FirstOrDefault()?.PrID);
        Assert.Equal(["PR_1", "PR_2"], RefreshedIDs().Last());
        var since = Json.AsText(FakeTransport.Operation(github.Transport.Requests.Last()).Variables["since"]);
        Assert.Equal(Iso(T0.Plus(-60)), since);  // min watermark − 60 s
        Assert.Equal(1, Attention.Unread(store.State.Prs["PR_2"]!));
    }

    // GitHub refuses part of a refresh (a fine-grained or GitHub App token without a permission): the rest is used, no backoff.
    [Fact]
    public async Task TestMissingPermissionKeepsPartialData()
    {
        Seed();

        var refusing = new FakeTransport(request =>
        {
            var reply = github.Reply(request);
            if (FakeTransport.Operation(request).Name != "Refresh") return reply;
            var json = Json.Object(Json.Parse(reply.Body));
            var nodes = Json.Array(Json.Object(json["data"])["nodes"]);
            var index = nodes.ToList().FindIndex(item => Json.AsText(item?["id"]) == "PR_1");
            if (index < 0) return reply;
            Json.Object(nodes[index])["commits"] = new JsonObject { ["nodes"] = new JsonArray((JsonNode?)null) };
            json["errors"] = new JsonArray(new JsonObject
            {
                ["type"] = "FORBIDDEN",
                ["path"] = new JsonArray("nodes", index, "assignees"),
                ["message"] = "Resource not accessible by integration",
            });
            return reply with { Body = Json.Bytes(json, JsonStyle.Line) };
        });
        var poller = MakePoller(refusing);
        var result = await Polled(poller);
        Assert.Equal(AccountStatus.MissingPermission(""), result.Status);
        Assert.Equal(["PR_1", "PR_2"], store.State.Prs.Keys.ToValueSet());
        var refused = Assert.IsType<TrackedPR>(store.State.Prs.Find("PR_1"));
        Assert.Equal("PR 1", refused.Title);
        Assert.Equal("aaa1111", refused.HeadOID);
        Assert.Equal(CIState.Pending, refused.Ci);  // on the pull request, not the refused commit
        var next = await poller.PollAll(accounts: [account], reason: PollReason.Timer);
        Assert.NotNull(next.Results.Find(account.Id));  // not held back
    }

    // CI completion does not bump updatedAt: a stored pending CI keeps the PR in the changed set.
    [Fact]
    public async Task TestPendingCIIsRefreshedUntilItSettles()
    {
        Seed();
        var poller = MakePoller();
        _ = await poller.Poll(account: account);
        if (github.Prs.TryGetValue("PR_1", out var item)) github.Prs["PR_1"] = item with { Node = PrNode("PR_1", number: 1, updatedAt: T0, ci: "SUCCESS") };
        var second = await Polled(poller);
        Assert.Equal(1, second.Stats.Changed);
        Assert.Equal([EventKind.CiPassed], second.Events.Select(x => x.Kind));
        Assert.Equal("ci:aaa1111:success", second.Events.FirstOrDefault()?.Id);
        var third = await Polled(poller);
        Assert.Equal(0, third.Stats.Changed);
        Assert.Equal(0, third.Stats.Batches);
    }

    // mergeStateStatus is computed lazily after a push and resolving it doesn't bump updatedAt: my PR stays in the changed
    // set while UNKNOWN; someone else's doesn't.
    [Fact]
    public async Task TestUnknownMergeStateIsRefreshedUntilItResolves()
    {
        github.Prs["PR_1"] = new FakeGitHub.PR(UpdatedAt: T0, Node: PrNode("PR_1", number: 1, updatedAt: T0, mergeState: "UNKNOWN"));
        github.Prs["PR_2"] = new FakeGitHub.PR(UpdatedAt: T0, Node: PrNode("PR_2", number: 2, author: "bob", updatedAt: T0, mergeState: "UNKNOWN"));
        github.Involved = ["PR_1", "PR_2"];
        var poller = MakePoller();
        _ = await poller.Poll(account: account);
        if (github.Prs.TryGetValue("PR_1", out var item)) github.Prs["PR_1"] = item with { Node = PrNode("PR_1", number: 1, updatedAt: T0, mergeState: "DIRTY") };
        var second = await Polled(poller);
        Assert.Equal(["PR_1"], RefreshedIDs().Last());
        Assert.Equal("DIRTY", store.State.Prs.Find("PR_1")?.MergeState);
        Assert.Equal([EventKind.Conflicts], second.Events.Select(x => x.Kind));
        var third = await Polled(poller);
        Assert.Equal(0, third.Stats.Batches);
    }

    // State from 0.6.1 has no `autoMerge` / `myReview`: every open pull request is refreshed once, issues aren't.
    [Fact]
    public async Task TestPullRequestsFromBefore070AreRefreshedOnce()
    {
        Seed();
        if (github.Prs.TryGetValue("PR_1", out var item)) github.Prs["PR_1"] = item with { Node = PrNode("PR_1", number: 1, updatedAt: T0) };  // CI settled: only the backfill refreshes it
        github.Prs["I_1"] = new FakeGitHub.PR(UpdatedAt: T0, Node: IssueNode("I_1", number: 3, updatedAt: T0, assignees: [Me]), Issue: true);
        github.Issues = ["I_1"];
        var poller = MakePoller();
        _ = await poller.Poll(account: account);
        Assert.Equal(false, store.State.Prs.Find("PR_1")?.AutoMerge);
        Assert.Null(store.State.Prs.Find("I_1")?.AutoMerge);
        store.Update(state =>
        {
            foreach (var id in state.Prs.Keys)
                state.Prs = state.Prs.SetItem(id, state.Prs[id] with { AutoMerge = null });
        });  // as written by 0.6.1
        var backfill = await Polled(poller);
        Assert.Equal(["PR_1", "PR_2"], RefreshedIDs().Last());
        Assert.Equal([], backfill.Events);
        Assert.Equal(false, store.State.Prs.Find("PR_2")?.AutoMerge);
        var steady = await Polled(poller);
        Assert.Equal(0, steady.Stats.Batches);
    }

    // The search index lags the PR: a team request found by the requested search later, with no PR update, still lands.
    [Fact]
    public async Task TestTeamRequestFoundByALaggingSearchIsRefreshed()
    {
        github.Prs["PR_3"] = new FakeGitHub.PR(UpdatedAt: T0, Node: PrNode("PR_3", number: 3, author: "bob", updatedAt: T0, teams: ["core"]));
        github.Involved = ["PR_3"];
        var poller = MakePoller();
        _ = await poller.Poll(account: account);
        Assert.False(store.State.Prs["PR_3"]!.Roles.Contains(Role.TeamReviewRequested));
        clock.Now = T0.Plus(180);
        github.Requested = ["PR_3"];
        var caughtUp = await Polled(poller);
        Assert.Equal(["PR_3"], RefreshedIDs().Last());
        Assert.Equal(["via team core"], caughtUp.Events.Select(x => x.Summary));
        Assert.True(store.State.Prs["PR_3"]!.Roles.Contains(Role.TeamReviewRequested));
        var steady = await Polled(poller);
        Assert.Equal(0, steady.Stats.Batches);
        github.Requested = [];  // request gone from the search: the role follows
        _ = await Polled(poller);
        Assert.False(store.State.Prs["PR_3"]!.Roles.Contains(Role.TeamReviewRequested));
    }

    [Fact]
    public async Task TestTrackedPRsMissingFromSearchAreStampedOrDropped()
    {
        Seed();
        var poller = MakePoller();
        _ = await poller.Poll(account: account);
        // PR_1 merged (left the open search), PR_2 deleted.
        github.Involved = [];
        github.Requested = [];
        github.Prs["PR_1"] = new FakeGitHub.PR(UpdatedAt: T0.Plus(50), State: "MERGED", Node: PrNode("PR_1", number: 1, updatedAt: T0.Plus(50), state: "MERGED"));
        github.Prs.Remove("PR_2");
        var result = await Polled(poller);
        Assert.Equal(1, result.Stats.Dropped);
        Assert.Equal(["PR_1"], store.State.Prs.Keys.ToValueSet());
        Assert.Equal(PRState.Merged, store.State.Prs.Find("PR_1")?.State);
        Assert.Equal(T0.Plus(50), store.State.Prs.Find("PR_1")?.ClosedAt);
    }

    [Fact]
    public async Task TestIgnoredPRsAreNotTracked()
    {
        Seed();
        store.Update(x => { x.IgnoredIDs = ["PR_2"]; });
        _ = await MakePoller().Poll(account: account);
        Assert.Equal(["PR_1"], store.State.Prs.Keys.ToValueSet());
    }

    [Fact]
    public async Task TestBusyAccountIsSkipped()
    {
        Seed();
        var slow = new FakeTransport(github.Reply, TimeSpan.FromMilliseconds(300));
        var poller = MakePoller(slow);
        var first = poller.Poll(account);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        var skipped = await poller.Poll(account: account);
        Assert.Null(skipped);
        var finished = await first;
        Assert.NotNull(finished);
    }

    [Fact]
    public async Task TestFailureBacksOffTimerPolls()
    {
        Assert.Equal(360, Poller.Backoff(failures: 1, interval: 180));
        Assert.Equal(720, Poller.Backoff(failures: 2, interval: 180));
        Assert.Equal(1800, Poller.Backoff(failures: 9, interval: 180));
        Seed();
        github.Failing = true;
        var poller = MakePoller();
        var failed = await poller.PollAll(accounts: [account], reason: PollReason.Timer);
        Assert.Equal(AccountStatus.Failed("HTTP 500"), failed.Results.Find(account.Id)?.Status);
        clock.Now = T0.Plus(300);  // inside the 360 s backoff
        var skipped = await poller.PollAll(accounts: [account], reason: PollReason.Timer);
        Assert.True(skipped.Results.Count == 0);
        github.Failing = false;
        var manual = await poller.PollAll(accounts: [account], reason: PollReason.Manual);
        Assert.Equal(AccountStatus.Ok, manual.Results.Find(account.Id)?.Status);
        var tooSoon = await poller.PollAll(accounts: [account], reason: PollReason.Manual);
        Assert.True(tooSoon.Results.Count == 0);  // manual refresh at most every 10 s
    }

    [Fact]
    public async Task TestLowRateLimitSkipsRefresh()
    {
        Seed();
        github.Remaining = 120;
        var result = await Polled(MakePoller());
        Assert.Equal(AccountStatus.RateLimited(resetAt: T0.Plus(3600)), result.Status);
        Assert.True(RefreshedIDs().Length == 0);
    }

    [Fact]
    public async Task TestDisabledAccountsAndMissingTokens()
    {
        Seed();
        var disabled = account;
        disabled = disabled with { Enabled = false };
        var none = await MakePoller().PollAll(accounts: [disabled], reason: PollReason.Manual);
        Assert.True(none.Results.Count == 0);
        var noToken = new Poller(github.Transport, _ => null, store, () => new AppSettings());
        var result = await noToken.Poll(account: account);
        Assert.Equal(AccountStatus.BadToken, result?.Status);
    }

    // `ok` = what `saveTokens` answers (false: keychain write failed or account removed).
    private sealed class Saved
    {
        internal List<OAuthTokens> Tokens { get; } = [];
        internal bool Ok { get; init; } = true;
    }

    // GitHub rejects the expired tokens. Only the fake transport sees the refresh request.
    private FakeTransport ExpiringTransport(string refreshReply, ValueSet<string>? rejected = null, Exception? refreshError = null)
    {
        rejected ??= ["bearer gho_old"];
        return new FakeTransport(request =>
        {
            if (request.Url.StartsWith("https://github.com/", StringComparison.Ordinal))
            {
                if (refreshError is not null) throw refreshError;
                return FakeTransport.Reply(200, refreshReply);
            }
            return rejected.Contains(request.Header("Authorization") ?? "")
                ? FakeTransport.Reply(401, """{"message":"Bad credentials"}""")
                : github.Reply(request);
        });
    }

    private Poller ExpiringPoller(FakeTransport transport, Saved saved) => new(
        new GitHubAccess(transport, _ => "gho_old", _ => "ghr_old", (_, tokens) =>
        {
            saved.Tokens.Add(tokens);
            return Task.FromResult(saved.Ok);
        }, folder.Path), store, () => new AppSettings(), clock: clock);

    [Fact]
    public async Task TestExpiredSignInTokenIsRefreshedOnceAndThePollRetried()
    {
        Seed();
        var saved = new Saved();
        var fake = ExpiringTransport("""{"access_token":"gho_new","refresh_token":"ghr_new","expires_in":28800}""");
        var result = await Polled(ExpiringPoller(fake, saved: saved));
        Assert.Equal(AccountStatus.Ok, result.Status);
        Assert.Equal(2, result.Stats.Refreshed);
        Assert.Equal([new OAuthTokens(Access: "gho_new", Refresh: "ghr_new")], saved.Tokens);
        var refreshes = fake.Requests.Where(x => x.Url.StartsWith("https://github.com/", StringComparison.Ordinal)).ToArray();
        Assert.Single(refreshes);
        Assert.Contains("refresh_token=ghr_old", Encoding.UTF8.GetString(refreshes[0].Body!));
        Assert.Equal("bearer gho_new", fake.Requests.LastOrDefault()?.Header("Authorization"));
    }

    // Only the GitHub app an account signed in through can renew its tokens; accounts from before that was stored used today's.
    [Fact]
    public async Task TestRenewalUsesTheAccountsClient()
    {
        Seed();
        foreach (var (clientID, expected) in new[] { ("client-2", "client-2"), (null, GitHubOAuth.ClientID) })
        {
            var fake = ExpiringTransport("""{"access_token":"gho_new","refresh_token":"ghr_new"}""");
            var result = await ExpiringPoller(fake, saved: new Saved()).Poll(account: new Account(login: "dana", authKind: AuthKind.Oauth, clientID: clientID));
            Assert.Equal(AccountStatus.Ok, result?.Status);
            var form = Assert.IsType<byte[]>(fake.Requests.FirstOrDefault(x => x.Url.StartsWith("https://github.com/", StringComparison.Ordinal))?.Body);
            Assert.Contains($"client_id={expected}&", Encoding.UTF8.GetString(form));
        }
    }

    // Any other GitHub error: keep the refresh token, stay "Token rejected".
    [Fact]
    public async Task TestFailedRefreshKeepsBadToken()
    {
        Seed();
        var saved = new Saved();
        var fake = ExpiringTransport("""{"error":"unsupported_grant_type"}""");
        var result = await Polled(ExpiringPoller(fake, saved: saved));
        Assert.Equal(AccountStatus.BadToken, result.Status);
        Assert.True(!saved.Tokens.Any());
        Assert.Equal(1, fake.Requests.Count(x => x.Url.StartsWith("https://github.com/", StringComparison.Ordinal)));
        Assert.Equal(2, fake.Requests.Count);  // one rejected poll, one refresh, no retry
    }

    // A refresh token GitHub rejected is deleted (access token kept as is), so it is not re-sent every poll.
    [Fact]
    public async Task TestRejectedRefreshTokenIsForgotten()
    {
        Seed();
        var saved = new Saved();
        var fake = ExpiringTransport("""{"error":"bad_refresh_token","error_description":"The refresh token passed is incorrect or expired."}""");
        var result = await Polled(ExpiringPoller(fake, saved: saved));
        Assert.Equal(AccountStatus.BadToken, result.Status);
        Assert.Equal([new OAuthTokens(Access: "gho_old", Refresh: "")], saved.Tokens);
        Assert.Equal(2, fake.Requests.Count);  // no retry
    }

    // The refresh request never got an answer: offline (not "Token rejected"), refresh token kept for the next poll.
    [Fact]
    public async Task TestRefreshTransportErrorKeepsRefreshTokenAndReportsOffline()
    {
        Seed();
        var saved = new Saved();
        var fake = ExpiringTransport("", refreshError: new OfflineException("The request timed out."));
        var result = await Polled(ExpiringPoller(fake, saved: saved));
        Assert.Equal(AccountStatus.Offline, result.Status);
        Assert.True(!saved.Tokens.Any());
        Assert.Equal(1, fake.Requests.Count(x => x.Url.StartsWith("https://github.com/", StringComparison.Ordinal)));
        Assert.Equal(2, fake.Requests.Count);
    }

    // The refreshed token is rejected too: one refresh, one retry, then "Token rejected" — no loop.
    [Fact]
    public async Task TestRetryAlsoRejectedRefreshesOnlyOnce()
    {
        Seed();
        var saved = new Saved();
        var fake = ExpiringTransport("""{"access_token":"gho_new","refresh_token":"ghr_new"}""", rejected: ["bearer gho_old", "bearer gho_new"]);
        var result = await Polled(ExpiringPoller(fake, saved: saved));
        Assert.Equal(AccountStatus.BadToken, result.Status);
        Assert.Equal([new OAuthTokens(Access: "gho_new", Refresh: "ghr_new")], saved.Tokens);
        Assert.Equal(1, fake.Requests.Count(x => x.Url.StartsWith("https://github.com/", StringComparison.Ordinal)));
        Assert.Equal(3, fake.Requests.Count);  // rejected poll, refresh, rejected retry
    }

    // Tokens not saved (keychain write failed, or the account was removed meanwhile): reported, no retry poll.
    [Fact]
    public async Task TestUnsavedRefreshSkipsTheRetry()
    {
        Seed();
        var saved = new Saved { Ok = false };
        var fake = ExpiringTransport("""{"access_token":"gho_new","refresh_token":"ghr_new"}""");
        var result = await Polled(ExpiringPoller(fake, saved: saved));
        Assert.Equal(AccountStatus.Failed(Words.Pc("Could not save the renewed GitHub sign-in to the keychain.")), result.Status);
        Assert.Equal(2, fake.Requests.Count);
        Assert.DoesNotContain(fake.Requests, x => x.Header("Authorization") == "bearer gho_new");
    }

    // Personal access tokens (no refresh token): a 401 is final, nothing goes to github.com.
    [Fact]
    public async Task TestBadTokenWithoutRefreshTokenIsNotRefreshed()
    {
        var fake = ExpiringTransport("");
        var result = await Polled(new Poller(fake, _ => "gho_old", store, () => new AppSettings()));
        Assert.Equal(AccountStatus.BadToken, result.Status);
        Assert.Single(fake.Requests);
    }

    // I_1: carol's issue, assigned to me and mentioning me in its body (loud if it weren't a baseline).
    private void SeedIssue(DateTimeOffset? updatedAt = null, string timeline = "")
    {
        var updatedAtValue = (updatedAt ?? T0);
        github.Prs["I_1"] = new FakeGitHub.PR(UpdatedAt: updatedAtValue, Node: IssueNode("I_1", number: 9, author: "carol", updatedAt: updatedAtValue, assignees: [Me], body: "cc @dana", timeline: timeline), Issue: true);
        github.Issues = ["I_1"];
    }

    private string Comment(string id, DateTimeOffset at) => $$"""{ "__typename": "IssueComment", "id": "{{id}}", "createdAt": "{{Iso(at)}}", "url": null, "body": "Any news?", "author": { "login": "alice" } }""";

    [Fact]
    public async Task TestUpgradeFirstPollWithIssuesIsSilentThenTheSwitchDropsThem()
    {
        Seed();
        _ = await Polled(MakePoller());
        store.Update(x => { x.BaselinedIssueAccounts = null; });  // state written by 0.3.0
        SeedIssue();
        clock.Now = T0.Plus(180);
        var upgrade = await Polled(MakePoller());
        Assert.False(upgrade.Stats.Baseline);
        Assert.Equal(1, upgrade.Stats.Issues);
        Assert.True(upgrade.Events.Count == 0);  // assignment and body mention stay quiet on the issue baseline
        var issue = Assert.IsType<TrackedPR>(store.State.Prs.Find("I_1"));
        Assert.True(issue.IsIssue);
        Assert.Equal(clock.Now, issue.LastReadAt);
        Assert.Null(Attention.NeedReasonOf(issue));
        Assert.Equal([account.Id], store.State.BaselinedIssueAccounts);
        // A new comment on the issue notifies.
        clock.Now = T0.Plus(360);
        SeedIssue(updatedAt: T0.Plus(300), timeline: Comment("IC_9", at: T0.Plus(300)));
        var next = await Polled(MakePoller());
        Assert.Equal([EventKind.Comment], next.Events.Select(x => x.Kind));
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(store.State.Prs["I_1"]!));  // assigned to me
        // Track Issues off: not searched, not refreshed, dropped, baseline forgotten.
        clock.Now = T0.Plus(540);
        var sent = github.Transport.Requests.Count;
        var off = await Polled(MakePoller(trackIssues: false));
        Assert.True(off.Events.Count == 0);
        Assert.Null(store.State.Prs.Find("I_1"));
        Assert.NotNull(store.State.Prs.Find("PR_1"));
        Assert.Equal([], store.State.BaselinedIssueAccounts);
        var offRequests = github.Transport.Requests.Skip(sent).Select(FakeTransport.Operation);
        Assert.DoesNotContain(offRequests, x => Json.AsText(x.Variables["q"]) == SearchQueries.Issues);
        Assert.DoesNotContain(offRequests, x => x.Variables["ids"] is JsonArray ids && Json.Texts(ids).Contains("I_1"));  // neither stamped nor refreshed
        // On again: back, silently.
        clock.Now = T0.Plus(720);
        var on = await Polled(MakePoller());
        Assert.True(on.Events.Count == 0);
        Assert.NotNull(store.State.Prs.Find("I_1"));
        Assert.Equal([account.Id], store.State.BaselinedIssueAccounts);
    }

    [Fact]
    public async Task TestNewAccountBaselinesIssuesWithPullRequests()
    {
        Seed();
        SeedIssue();
        var first = await Polled(MakePoller());
        Assert.True(first.Stats.Baseline);
        Assert.True(first.Events.Count == 0);
        Assert.Equal([account.Id], store.State.BaselinedIssueAccounts);
        clock.Now = T0.Plus(180);
        SeedIssue(updatedAt: T0.Plus(100), timeline: Comment("IC_9", at: T0.Plus(100)));
        var next = await Polled(MakePoller());
        Assert.Equal([EventKind.Comment], next.Events.Select(x => x.Kind));
    }

    // Issues in my repositories
    // alice's open issue in `repo`, created `created`, in the watched search.
    private void WatchedIssue(string id, int number, DateTimeOffset created, string repo = "dana/app", DateTimeOffset? updatedAt = null, string author = "alice")
    {
        var updatedAtValue = (updatedAt ?? T0);
        github.Prs[id] = new FakeGitHub.PR(UpdatedAt: updatedAtValue, Node: IssueNode(id, number: number, author: author, updatedAt: updatedAtValue, body: "It crashes.", repo: repo, createdAt: created), Issue: true);
        if (!github.Watched.Contains(id))
        {
            github.Watched.Add(id);
        }
    }

    private ValueList<string> Opened(AccountResult result) => result.Events.Where(x => x.Kind == EventKind.IssueOpened && !x.IsOwn).Select(x => x.PrID).ToValueList();

    // An account baselined before the feature: open issues already there are listed, read and silent; a newer one notifies.
    [Fact]
    public async Task TestUpgradeListsExistingIssuesSilentlyThenANewOneNotifies()
    {
        Seed();
        _ = await Polled(MakePoller(owned: false));  // baselined (pull requests and issues) before watching
        foreach (var (i, Id) in new string[] { "I_1", "I_2", "I_3" }.Select((value, index) => (index, value)))
        {
            WatchedIssue(Id, i + 1, created: T0.Plus(-86_400 * (double)30 - i));
        }
        clock.Now = T0.Plus(180);
        var upgrade = await Polled(MakePoller());
        Assert.Equal(3, upgrade.Stats.Watched);
        Assert.True(!upgrade.Events.Where(x => !x.IsOwn).Any());
        foreach (var id in new[] { "I_1", "I_2", "I_3" })
        {
            var issue = Assert.IsType<TrackedPR>(store.State.Prs.Find(id));
            Assert.True(issue.Watched);
            Assert.Equal(Bucket.IssueWatched, Attention.BucketOf(issue));
            Assert.Null(Attention.NeedReasonOf(issue));
        }
        Assert.Equal(ValueMap.Of(("dana/*", clock.Now)), store.State.WatchedSince?.Find(account.Id));
        Assert.Equal("is:issue is:open archived:false sort:created-desc user:@me", github.Transport.LastWatchedQuery());
        clock.Now = T0.Plus(360);
        WatchedIssue("I_4", 4, created: T0.Plus(300), updatedAt: T0.Plus(300));
        var next = await Polled(MakePoller());
        Assert.Equal(["I_4"], Opened(next));
        Assert.Equal("opened:I_4", next.Events.FirstOrDefault(x => x.PrID == "I_4")?.Id);
        Assert.Equal(NeedReason.ToTriage, Attention.NeedReasonOf(store.State.Prs["I_4"]!));
        Assert.Equal(ValueMap.Of(("dana/*", T0.Plus(180))), store.State.WatchedSince?.Find(account.Id));  // kept, not moved
    }

    // A repository added later: its open issues are silent, a newer one notifies; one opened while PullPing was off still
    // notifies days later; an old one sliding into the newest-500 window stays silent.
    [Fact]
    public async Task TestWatchBaselinePerPattern()
    {
        Seed();
        _ = await Polled(MakePoller());
        clock.Now = T0.Plus(180);
        WatchedIssue("I_7", 7, repo: "octo-org/tools", created: T0.Plus(-86_400));
        var added = await Polled(MakePoller(watch: ["octo-org/*"]));
        Assert.True(Opened(added).Count == 0, "already open when the pattern was added");
        Assert.Equal(ValueMap.Of(("dana/*", T0), ("octo-org/*", T0.Plus(180))), store.State.WatchedSince?.Find(account.Id));
        Assert.True(store.State.Prs["I_7"]!.Watched);
        // The Mac was off for three days; an issue opened on the first one.
        clock.Now = T0.Plus(3 * 86_400);
        WatchedIssue("I_8", 8, repo: "octo-org/tools", created: T0.Plus(86_400), updatedAt: T0.Plus(86_400));
        WatchedIssue("I_9", 9, repo: "octo-org/tools", created: T0.Plus(-40 * 86_400), updatedAt: T0.Plus(86_400));
        var monday = await Polled(MakePoller(watch: ["octo-org/*"]));
        Assert.Equal(["I_8"], Opened(monday));  // I_9 was open before watching began
        Assert.Null(Attention.NeedReasonOf(store.State.Prs["I_9"]!));
    }

    // My own new issue never notifies; the watched search pages like the others.
    [Fact]
    public async Task TestOwnIssueIsSilentAndWatchedSearchPages()
    {
        Seed();
        _ = await Polled(MakePoller());
        clock.Now = T0.Plus(180);
        WatchedIssue("I_1", 1, created: T0.Plus(100), author: "dana");
        github.Prs["I_2"] = new FakeGitHub.PR(UpdatedAt: T0, Node: IssueNode("I_2", number: 2, author: "alice", updatedAt: T0, repo: "dana/app", createdAt: T0.Plus(120)), Issue: true);
        github.WatchedPage2 = ["I_2"];
        var next = await Polled(MakePoller());
        Assert.Equal(["I_2"], Opened(next));
        Assert.Equal(Bucket.IssueMine, Attention.BucketOf(store.State.Prs["I_1"]!));
        var page = github.Transport.Requests.Select(FakeTransport.Operation).Last(x => x.Name == "Page");
        Assert.Equal(IssueWatch.Query(owned: true, extra: []), Json.AsText(page.Variables["q"]));
    }

    // A pattern removed: issues watched only through it go (open ones), one I am part of stays without the flag.
    [Fact]
    public async Task TestRemovedPatternDropsWatchedOnlyIssues()
    {
        Seed();
        _ = await Polled(MakePoller(watch: ["octo-org/*"]));
        clock.Now = T0.Plus(180);
        WatchedIssue("I_1", 1, repo: "octo-org/widgets", created: T0.Plus(-86_400));
        github.Prs["I_2"] = new FakeGitHub.PR(UpdatedAt: T0, Node: IssueNode("I_2", number: 2, author: "alice", updatedAt: T0, assignees: [Me], createdAt: T0.Plus(-86_400)), Issue: true);
        github.Watched.Add("I_2");
        github.Issues = ["I_2"];
        _ = await Polled(MakePoller(watch: ["octo-org/*"]));
        Assert.Equal([true, true], [store.State.Prs.Find("I_1")?.Watched, store.State.Prs.Find("I_2")?.Watched]);
        clock.Now = T0.Plus(360);
        var removed = await Polled(MakePoller(owned: false));
        Assert.True(!removed.Events.Where(x => !x.IsOwn).Any());
        Assert.Null(store.State.Prs.Find("I_1"));
        Assert.Equal(false, store.State.Prs.Find("I_2")?.Watched);
        Assert.Equal(Bucket.IssueAssigned, Attention.BucketOf(store.State.Prs["I_2"]!));
        Assert.False(store.State.IgnoredIDs.Contains("I_1"), "not ignored: watching again brings it back");
        Assert.True(github.Transport.LastWatchedQuery() is null, "nothing to watch: no search");
        Assert.Equal([], store.State.WatchedSince?.Find(account.Id));
    }

    // Two accounts: dana watches dana/*, erin is mentioned in a new issue there. Whichever account refreshes it, the issue is
    // watched (every account's patterns count), and opening it notifies once, from the account that saw it first.
    [Fact]
    public async Task TestWatchedThroughAnyAccount()
    {
        Seed();
        var erin = new Account(login: "erin");
        var other = new FakeGitHub();
        other.Login = "erin";
        var erinPoller = MakePoller(other.Transport);
        _ = await Polled(MakePoller());
        _ = await erinPoller.Poll(account: erin);
        void Issue(double updated)
        {
            other.Prs["I_1"] = new FakeGitHub.PR(UpdatedAt: T0.Plus(updated), Node: IssueNode("I_1", number: 1, author: "alice", updatedAt: T0.Plus(updated), body: "@erin can you look?", repo: "dana/app", createdAt: T0.Plus(100)), Issue: true);
            github.Prs["I_1"] = other.Prs["I_1"];
        }
        Issue(100);
        other.Issues = ["I_1"]; github.Watched = ["I_1"];
        clock.Now = T0.Plus(180);
        var first = await erinPoller.Poll(account: erin);
        Assert.Equal(["I_1"], Opened(Assert.IsType<AccountResult>(first)));  // dana's repository, seen first by erin
        Assert.Equal(true, store.State.Prs.Find("I_1")?.Watched);
        var again = await Polled(MakePoller());
        Assert.True(Opened(again).Count == 0, "once");
        // dana refreshes it, then erin last: still watched.
        Issue(200);
        clock.Now = T0.Plus(360);
        _ = await Polled(MakePoller());
        Assert.Equal(account.Id, store.State.Prs.Find("I_1")?.AccountID);
        Issue(400);
        clock.Now = T0.Plus(540);
        _ = await erinPoller.Poll(account: erin);
        var entry = Assert.IsType<TrackedPR>(store.State.Prs.Find("I_1"));
        Assert.Equal(erin.Id, entry.AccountID);
        Assert.True(entry.Watched);
        Assert.Equal(Bucket.IssueWatched, Attention.BucketOf(entry));
        Assert.Equal(ValueMap.Of(("erin/*", T0)), store.State.WatchedSince?.Find(erin.Id));  // erin's baseline stays its own
    }

    // An issue that comes back is not new again: after Stop Tracking and Reset Ignored, or pruned and found again.
    [Fact]
    public async Task TestIssueComingBackDoesNotNotifyAgain()
    {
        Seed();
        _ = await Polled(MakePoller());
        clock.Now = T0.Plus(600);
        WatchedIssue("I_1", 1, created: T0.Plus(500), updatedAt: T0.Plus(500));
        var opening = await Polled(MakePoller());
        Assert.Equal(["I_1"], Opened(opening));
        store.Update(x => { x.Prs = x.Prs.Remove("I_1"); x.IgnoredIDs = x.IgnoredIDs.Add("I_1"); });  // Stop Tracking
        clock.Now = T0.Plus(1200);
        _ = await Polled(MakePoller());
        Assert.Null(store.State.Prs.Find("I_1"));
        store.Update(x => { x.IgnoredIDs = []; });  // Reset Ignored
        clock.Now = T0.Plus(1800);
        var reset = await Polled(MakePoller());
        Assert.True(Opened(reset).Count == 0);
        Assert.Null(Attention.NeedReasonOf(Assert.IsType<TrackedPR>(store.State.Prs.Find("I_1"))));
        store.Update(x => { x.Prs = x.Prs.Remove("I_1"); });  // pruned
        clock.Now = T0.Plus(2400);
        var found = await Polled(MakePoller());
        Assert.True(Opened(found).Count == 0);
        Assert.NotNull(store.State.Prs.Find("I_1"));
    }

    // A first sync of a big scope refreshes the newest 100 new watched issues; the rest follow on the next poll, silent, and
    // a newer issue in that poll still notifies.
    [Fact]
    public async Task TestFreshWatchedIssuesPerPollAreCapped()
    {
        Seed();
        _ = await Polled(MakePoller());
        var old = (Enumerable.Range(1, 150 - 1 + 1)).Select(x => $"I_{x}");  // newest first, as the search returns them
        foreach (var (i, Id) in old.Select((value, index) => (index, value)))
        {
            WatchedIssue(Id, i + 1, repo: "octo-org/tools", created: T0.Plus(-3600 * (double)i + 1));
        }
        clock.Now = T0.Plus(180);
        var added = await Polled(MakePoller(watch: ["octo-org/*"]));
        Assert.Equal(100, added.Stats.New);
        Assert.True(Opened(added).Count == 0);
        Assert.NotNull(store.State.Prs.Find("I_100"));
        Assert.Null(store.State.Prs.Find("I_101"));
        Assert.Equal(clock.Now, store.State.WatchedSince?.Find(account.Id)?.Find("octo-org/*"));
        clock.Now = T0.Plus(360);
        WatchedIssue("I_151", 151, repo: "octo-org/tools", created: T0.Plus(300), updatedAt: T0.Plus(300));
        github.Watched = ["I_151", .. old];
        var next = await Polled(MakePoller(watch: ["octo-org/*"]));
        Assert.Equal(51, next.Stats.New);
        Assert.Equal(["I_151"], Opened(next));
        Assert.Equal(151, store.State.Prs.Values.Count(x => x.Watched));
        Assert.Equal(["I_151"], store.State.Prs.Values.Where(x => Attention.NeedReasonOf(x) == NeedReason.ToTriage).Select(x => x.Id));
        Assert.Equal(T0.Plus(180), store.State.WatchedSince?.Find(account.Id)?.Find("octo-org/*"));  // kept
    }

    // Track Issues off drops them and forgets when watching began; on again, they come back silently.
    [Fact]
    public async Task TestTrackIssuesOffForgetsTheWatchBaseline()
    {
        Seed();
        _ = await Polled(MakePoller());
        WatchedIssue("I_1", 1, created: T0.Plus(-86_400));
        clock.Now = T0.Plus(180);
        _ = await Polled(MakePoller());
        clock.Now = T0.Plus(360);
        _ = await Polled(MakePoller(trackIssues: false));
        Assert.Null(store.State.Prs.Find("I_1"));
        Assert.Null(store.State.WatchedSince?.Find(account.Id));
        Assert.Null(github.Transport.LastWatchedQuery());
        clock.Now = T0.Plus(540);
        WatchedIssue("I_2", 2, created: T0.Plus(400), updatedAt: T0.Plus(400));  // opened while off
        var on = await Polled(MakePoller());
        Assert.True(!on.Events.Where(x => !x.IsOwn).Any());
        Assert.Equal(true, store.State.Prs.Find("I_1")?.Watched);
        Assert.Equal(ValueMap.Of(("dana/*", clock.Now)), store.State.WatchedSince?.Find(account.Id));
    }

    // Repositories
    private string? DiscoverWatched() => github.Transport.LastWatchedQuery();

    // Excluded Repositories: the search leaves the repository out; a watched issue there I am not part of goes, one assigned
    // to me stays, no longer watched.
    [Fact]
    public async Task TestExcludedRepositoryLeavesTheWatch()
    {
        Seed();
        _ = await Polled(MakePoller(watch: ["octo-org/*"]));
        clock.Now = T0.Plus(180);
        WatchedIssue("I_1", 1, repo: "octo-org/legacy", created: T0.Plus(-86_400));
        github.Prs["I_2"] = new FakeGitHub.PR(UpdatedAt: T0, Node: IssueNode("I_2", number: 2, author: "alice", updatedAt: T0, assignees: [Me], repo: "octo-org/legacy", createdAt: T0.Plus(-86_400)), Issue: true);
        github.Issues = ["I_2"]; github.Watched.Add("I_2");
        _ = await Polled(MakePoller(watch: ["octo-org/*"]));
        Assert.Equal([true, true], [store.State.Prs.Find("I_1")?.Watched, store.State.Prs.Find("I_2")?.Watched]);
        clock.Now = T0.Plus(360);
        github.Watched = [];  // GitHub applies the -repo:
        var excluded = await Polled(MakePoller(watch: ["octo-org/*"], exclude: ["octo-org/legacy"]));
        Assert.Equal("is:issue is:open archived:false sort:created-desc user:@me user:octo-org -repo:octo-org/legacy", DiscoverWatched());
        Assert.True(!excluded.Events.Where(x => !x.IsOwn).Any());
        Assert.Null(store.State.Prs.Find("I_1"));
        Assert.Equal(false, store.State.Prs.Find("I_2")?.Watched);
        Assert.Equal(Bucket.IssueAssigned, Attention.BucketOf(store.State.Prs["I_2"]!));
        Assert.Equal(T0, store.State.WatchedSince?.Find(account.Id)?.Find("octo-org/*"));  // the baseline is not touched
    }

    // Removed from Excluded Repositories: its open issues come back read and silent; one opened after the last poll notifies.
    [Fact]
    public async Task TestReincludedRepositoryComesBackSilently()
    {
        Seed();
        _ = await Polled(MakePoller(watch: ["octo-org/*"]));
        clock.Now = T0.Plus(180);
        WatchedIssue("I_1", 1, repo: "octo-org/legacy", created: T0.Plus(-86_400));
        _ = await Polled(MakePoller(watch: ["octo-org/*"]));
        clock.Now = T0.Plus(360);
        github.Watched = [];
        _ = await Polled(MakePoller(watch: ["octo-org/*"], exclude: ["octo-org/legacy"]));
        Assert.Null(store.State.Prs.Find("I_1"));
        clock.Now = T0.Plus(600);
        github.Watched = ["I_1"];
        WatchedIssue("I_3", 3, repo: "octo-org/legacy", created: T0.Plus(20), updatedAt: T0.Plus(20));  // while excluded
        WatchedIssue("I_2", 2, repo: "octo-org/legacy", created: T0.Plus(500), updatedAt: T0.Plus(500));  // after the last poll
        var back = await Polled(MakePoller(watch: ["octo-org/*"]));
        Assert.Equal(["I_2"], Opened(back));
        foreach (var id in new[] { "I_1", "I_3" })
        {
            var issue = Assert.IsType<TrackedPR>(store.State.Prs.Find(id));
            Assert.True(issue.Watched);
            Assert.Null(Attention.NeedReasonOf(issue));
        }
        Assert.Equal(T0, store.State.WatchedSince?.Find(account.Id)?.Find("octo-org/*"));
    }

    // A muted repository: a new pull request there starts muted (its events still go out, the App keeps them quiet); one of
    // its items unmuted by hand stays unmuted.
    [Fact]
    public async Task TestMutedRepositoryMutesNewItems()
    {
        Seed();
        _ = await Polled(MakePoller());
        store.Update(state =>
        {
            RepoMute.Mute((ValueSet<string>)["Octo-Org/Widgets"], state);
            state.Prs = state.Prs.SetItem("PR_1", state.Prs["PR_1"] with { Muted = false, MutedByRepo = false });
        });
        clock.Now = T0.Plus(180);
        github.Prs["PR_3"] = new FakeGitHub.PR(UpdatedAt: T0.Plus(100), Node: PrNode("PR_3", number: 3, author: "bob", updatedAt: T0.Plus(100), requested: [Me]));
        github.Prs["PR_1"] = new FakeGitHub.PR(UpdatedAt: T0.Plus(100), Node: PrNode("PR_1", number: 1, updatedAt: T0.Plus(100), ci: "SUCCESS"));
        github.Involved = ["PR_1", "PR_2", "PR_3"]; github.Requested = ["PR_2", "PR_3"];
        var next = await Polled(MakePoller());
        var pr3 = Assert.IsType<TrackedPR>(store.State.Prs.Find("PR_3"));
        Assert.Equal([true, true], [pr3.Muted, pr3.MutedByRepo]);
        Assert.Equal([EventKind.ReviewRequested], next.Events.Where(x => x.PrID == "PR_3").Select(x => x.Kind));
        Assert.Null(Attention.NeedReasonOf(pr3));
        Assert.Equal([false, false], [store.State.Prs.Find("PR_1")?.Muted, store.State.Prs.Find("PR_1")?.MutedByRepo]);
        Assert.Equal([true, true], [store.State.Prs.Find("PR_2")?.Muted, store.State.Prs.Find("PR_2")?.MutedByRepo]);
    }
}

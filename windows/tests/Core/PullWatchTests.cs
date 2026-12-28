using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

// Track Pull Requests: open pull requests in Other Repositories, also the ones I have no part in (`TrackedPR.isListOnly`).
public sealed class PullWatchTests : IDisposable
{
    private sealed class Box
    {
        internal AppSettings Settings { get; set; } = new();
        internal ValueList<Automation> Automations { get; set; } = [];
    }

    private readonly Account account = new("dana");
    private readonly Account erin = new("erin");
    private readonly FakeGitHub github = new();
    private readonly FakeGitHub erins = new();
    private readonly Clock clock = new();
    private readonly Box box = new();
    private readonly TestFolder folder = new();
    private readonly StateStore store = new(null);
    private readonly Poller poller;

    public PullWatchTests()
    {
        Configure();
        poller = new Poller(new SwitchTransport(Pick), Token, store, () => box.Settings, () => box.Automations, clock);
    }

    public void Dispose() => folder.Dispose();

    private FakeTransport Pick(string token) => token == "erin-token" ? erins.Transport : github.Transport;
    private static string Token(Account account) => $"{account.Login}-token";

    // One GitHub per token. A delayed refresh lets either account finish first.
    private sealed class SwitchTransport(Func<string, FakeTransport> pick, string? slow = null) : IHttp
    {
        public async Task<HttpReply> Send(HttpCall request)
        {
            var token = request.Header("Authorization")?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            if (token == slow && FakeTransport.Operation(request).Name == "Refresh")
                await Task.Delay(TimeSpan.FromMilliseconds(150));
            return await pick(token).Send(request);
        }
    }

    private void Configure()
    {
        erins.Login = "erin";
        box.Settings = box.Settings with { WatchOwnedIssues = false };
        box.Settings = box.Settings with { WatchedIssueRepos = ["octo-org/*"] };
        box.Settings = box.Settings with { TrackPullRequests = true };
    }

    private static void Reset(TrackedState state)
    {
        state.Prs = [];
        state.IgnoredIDs = [];
        state.BaselinedAccounts = [];
        state.BaselinedIssueAccounts = null;
        state.LastPollAt = [];
        state.WatchedSince = null;
        state.BaselinedDiscussionAccounts = null;
        state.DiscussionsSince = null;
        state.DiscussionsPolledAt = null;
        state.PullsSince = null;
        state.MutedRepos = null;
    }

    private DateTimeOffset At(double minutes) => T0.Plus(minutes * 60);

    // An open pull request in the watched search, by default alice's.
    private void Pull(string id, int number, DateTimeOffset created, DateTimeOffset? updated = null, string author = "alice", string state = "OPEN", string head = "aaa1111", string? ci = null, ValueList<string>? requested = null, string timeline = "", string repo = "octo-org/widgets", bool bot = false, string body = "", FakeGitHub? on = null)
    {
        requested ??= [];
        var server = on ?? github;
        var changedAt = updated ?? created;
        server.Prs[id] = new FakeGitHub.PR(changedAt, PrNode(id, number, changedAt, author, state, head, ci, requested,
            timeline: timeline, repo: repo, createdAt: created, bot: bot, body: body), state);
        server.Pulls.RemoveAll(x => x == id);
        if (state == "OPEN") server.Pulls.Insert(0, id);
    }


    private async Task<AccountResult> Poll(double minutes)
    {
        clock.Now = At(minutes);
        var result = await poller.Poll(account: account);
        return Assert.IsType<AccountResult>(result);
    }

    private IEnumerable<string> Opened(ValueList<PREvent> events) => events.Where(x => x.Kind == EventKind.PullOpened && !x.IsOwn).Select(x => x.PrID);

    private string[] Refreshed(FakeGitHub? github = null) => (github ?? this.github).Transport.Requests
        .Select(FakeTransport.Operation).Where(request => request.Name == "Refresh")
        .SelectMany(request => Json.Texts(request.Variables["ids"])).ToArray();

    // Finding and announcing
    [Fact]
    public async Task TestOffByDefaultAndItsOwnSearch()
    {
        Assert.False(new AppSettings().TrackPullRequests);
        Assert.False(AppSettings.FromJson(Json.Parse("{}")).TrackPullRequests);
        box.Settings = box.Settings with { ExcludedIssueRepos = ["octo-org/legacy"] };
        await Poll(0);
        Assert.Equal("is:pr is:open archived:false sort:created-desc user:octo-org -repo:octo-org/legacy", github.Transport.LastPullsQuery());
        Assert.Equal(6, github.Transport.LastDiscoverQueries().Count);  // one more search
        box.Settings = box.Settings with { TrackIssues = false };
        await Poll(3);
        Assert.True(github.Transport.LastPullsQuery() is not null, "whether or not issues are on");
        box.Settings = box.Settings with { WatchedIssueRepos = [] };
        await Poll(6);
        Assert.True(github.Transport.LastPullsQuery() is null, "an empty list searches nothing");
        Assert.Equal(ValueMap.Of<Guid, ValueMap<string, DateTimeOffset>>((account.Id, [])), store.State.PullsSince);
        box.Settings = box.Settings with { WatchedIssueRepos = ["octo-org/*"] };
        box.Settings = box.Settings with { TrackPullRequests = false };
        await Poll(9);
        Assert.Null(github.Transport.LastPullsQuery());
        Assert.Null(store.State.PullsSince);
    }

    // Turning it on lists what is open quietly; one opened later is announced once and never needs me.
    [Fact]
    public async Task TestTheFirstSyncIsSilentThenANewOneIsAnnounced()
    {
        box.Settings = box.Settings with { TrackPullRequests = false };
        await Poll(0);
        Pull("PR_1", 1, created: At(-600));
        Pull("PR_2", 2, created: At(2));  // since the last poll, but before the switch
        box.Settings = box.Settings with { TrackPullRequests = true };
        var first = await Poll(3);
        Assert.True(!first.Events.Where(x => !x.IsOwn).Any());
        Assert.Equal(2, first.Stats.WatchedPulls);
        Assert.Equal(2, store.State.Prs.Values.Count(x => x.IsListOnly));
        Assert.Equal(ValueMap.Of<Guid, ValueMap<string, DateTimeOffset>>((account.Id, ValueMap.Of<string, DateTimeOffset>(("octo-org/*", At(3))))), store.State.PullsSince);
        Pull("PR_3", 3, created: At(5), body: "Adds a cache.");
        var next = await Poll(6);
        Assert.Equal(["PR_3"], Opened(next.Events));
        var pr = Assert.IsType<TrackedPR>(store.State.Prs.Find("PR_3"));
        var e = Assert.IsType<PREvent>(pr.Events.FirstOrDefault());
        Assert.Equal(["opened:PR_3", "alice", "Adds a cache."], [e.Id, e.Actor, e.Summary]);
        Assert.Equal(NeedReason.Update, Notify.Reason(e, pr: pr, updates: new AppSettings().Updates));
        Assert.True(Notify.Reason(e, pr: pr, updates: new UpdateRules(kinds: [])) is null, "off in the Updates checklist");
        Assert.Null(Attention.NeedReasonOf(pr));
        Assert.Equal(Bucket.Watching, Attention.BucketOf(pr));
        Assert.Equal("New pull request by @alice", Attention.LeadOf(pr)?.Text);
        var again = await Poll(9);
        Assert.True(again.Events.Count == 0, "once");
    }

    [Fact]
    public async Task TestMyOwnAndABotsPullRequestsAreQuiet()
    {
        _ = await poller.PollAll(accounts: [account, erin], reason: PollReason.Timer);
        Pull("PR_1", 1, created: At(1), author: "erin");
        Pull("PR_2", 2, created: At(1), author: "dana");
        Pull("PR_3", 3, created: At(1), author: "renovate", bot: true);
        github.Involved = ["PR_2"];
        box.Settings = box.Settings with { IgnoreBots = true };
        var quiet = await Poll(3);
        Assert.True(!quiet.Events.Where(x => !x.IsOwn).Any());
        Assert.Equal(false, store.State.Prs.Find("PR_2")?.IsListOnly);
        box.Settings = box.Settings with { IgnoreBots = false };
        Pull("PR_4", 4, created: At(4), author: "renovate", bot: true);
        var loud = await Poll(6);
        Assert.Equal(["PR_4"], Opened(loud.Events));  // listed as new
        Assert.True(Notify.Reason(loud.Events[0], pr: store.State.Prs["PR_4"]!, updates: UpdateRules.Everything) is null, "a bot's pops up nowhere, whatever Ignore Bots says");
    }

    // One that asks for my review says that, not that it is new, also when only the list finds it yet.
    [Fact]
    public async Task TestOneThatInvolvesMeHasItsOwnEvent()
    {
        await Poll(0);
        Pull("PR_1", 1, created: At(1), requested: [Me]);
        var result = await Poll(3);
        Assert.Equal([EventKind.ReviewRequested], result.Events.Where(x => !x.IsOwn).Select(x => x.Kind));
        Assert.Equal(false, store.State.Prs.Find("PR_1")?.IsListOnly);
        Assert.Equal(NeedReason.ToReview, Attention.NeedReasonOf(store.State.Prs["PR_1"]!));
    }

    // Cost
    // CI that runs is waited for on a pull request that involves me, not on one that is only on the list.
    [Fact]
    public async Task TestAListOnlyPullRequestIsReadAgainOnlyWhenItChanges()
    {
        Pull("PR_1", 1, created: At(-60), ci: "PENDING");
        github.Prs["PR_2"] = new FakeGitHub.PR(UpdatedAt: T0, Node: PrNode("PR_2", number: 2, updatedAt: T0, ci: "PENDING"));
        github.Involved = ["PR_2"];
        await Poll(0);
        foreach (var minute in new[] { 3.0, 6, 9 })
        {
            await Poll(minute);
        }
        Assert.Equal(1, Refreshed().Count(x => x == "PR_1"));
        Assert.Equal(4, Refreshed().Count(x => x == "PR_2"));  // mine: as before
        Pull("PR_1", 1, created: At(-60), updated: At(10), ci: "SUCCESS");
        await Poll(12);
        Assert.Equal(2, Refreshed().Count(x => x == "PR_1"));
        Assert.Equal(CIState.Success, store.State.Prs.Find("PR_1")?.Ci);
    }

    // CI's end does not change the pull request: a hook that waits for it still gets it, on that one only.
    [Fact]
    public async Task TestAHookWaitsForCI()
    {
        foreach (var n in new[] { 1, 2 })
        {
            Pull($"PR_{n}", n, created: At(-60), ci: "PENDING");
        }
        await Poll(0);
        var hook = new Automation(name: "H", kinds: [EventKind.CiPassed], workingDirectory: folder.Path);
        hook = hook with { Pr = new PRRef(repo: "octo-org/widgets", number: 1) };
        box.Automations = [hook];
        foreach (var n in new[] { 1, 2 })
        {
            Pull($"PR_{n}", n, created: At(-60), ci: "SUCCESS");
        }
        var result = await Poll(3);
        Assert.Equal([EventKind.CiPassed], result.Events.Select(x => x.Kind));
        Assert.Equal(["PR_1"], result.Events.Select(x => x.PrID));
        Assert.Equal(1, Refreshed().Count(x => x == "PR_2"));
    }

    // The same for an update ticked at level Everything, and for a rule that applies there: without them nobody asked for CI.
    [Fact]
    public async Task TestAnUpdateOrARuleWaitsForCI()
    {
        var rule = new Automation(name: "R", kinds: [EventKind.CiFailed], workingDirectory: folder.Path);
        rule = rule with { AppliesTo = [AutomationTarget.Watched] };
        rule = rule with { SessionID = Automation.LinkedSession };
        var other = rule;
        other = other with { AppliesTo = [AutomationTarget.Involved] };
        (string Name, bool Waits, Func<AppSettings, AppSettings> Change, ValueList<Automation> Rules)[] cases =
        [
            ("a rule", true, settings => settings, [rule]),
            ("a rule for others", false, settings => settings, [other]),
            ("ticked", true, settings => settings with { EverythingRepos = ["octo-org/*"], UpdateKinds = settings.UpdateKinds.Add(EventKind.CiFailed) }, []),
            ("ticked, New Items", false, settings => settings with { UpdateKinds = settings.UpdateKinds.Add(EventKind.CiFailed) }, []),
            ("not ticked", false, settings => settings with { EverythingRepos = ["octo-org/*"] }, []),
        ];
        foreach (var (what, waits, change, automations) in cases)
        {
            store.Update(Reset);
            box.Settings = new AppSettings();
            Configure();
            box.Settings = change(box.Settings);
            box.Automations = automations;
            Pull("PR_1", 1, created: At(-60), ci: "PENDING");
            await Poll(0);
            Pull("PR_1", 1, created: At(-60), ci: "FAILURE");
            var result = await Poll(3);
            Assert.Equal(waits ? new[] { EventKind.CiFailed } : Array.Empty<EventKind>(), result.Events.Select(x => x.Kind));
        }
    }

    // A request for my review makes it mine to follow, found by my search or not; once withdrawn it is only on the list again.
    [Fact]
    public async Task TestInvolvedAndBack()
    {
        Pull("PR_1", 1, created: At(-60));
        await Poll(0);
        Pull("PR_1", 1, created: At(-60), updated: At(1), requested: [Me]);
        github.Requested = ["PR_1"];
        var asked = await Poll(3);
        Assert.Equal([EventKind.ReviewRequested], asked.Events.Select(x => x.Kind));
        Assert.Equal(false, store.State.Prs.Find("PR_1")?.IsListOnly);
        Pull("PR_1", 1, created: At(-60), updated: At(4));
        github.Requested = [];
        await Poll(6);
        Assert.Equal(true, store.State.Prs.Find("PR_1")?.IsListOnly);
        github.Involved = ["PR_1"];  // nothing on it changed, but a search of mine has it now
        await Poll(9);
        Assert.Equal(false, store.State.Prs.Find("PR_1")?.IsListOnly);
        box.Settings = box.Settings with { TrackPullRequests = false };
        await Poll(12);
        Assert.NotNull(store.State.Prs.Find("PR_1"));
    }

    // The opening comes first, and Mark as Unread brings it back.
    [Fact]
    public async Task TestOpeningIsFirstAndCanBeUnreadAgain()
    {
        await Poll(0);
        Pull("PR_1", 1, created: At(1), updated: At(2), timeline: $$"""
            { "__typename": "IssueComment", "id": "IC_1", "createdAt": "{{Iso(At(2))}}", "url": "https://github.com/x", "body": "Hi", "author": { "login": "bob" } }
            """);
        var result = await Poll(3);
        Assert.Equal([EventKind.PullOpened, EventKind.Comment], result.Events.Select(x => x.Kind));
        var pr = Assert.IsType<TrackedPR>(store.State.Prs.Find("PR_1"));
        var comment = MakeEvent(EventKind.Comment);
        comment = comment with { At = At(5) };
        pr = pr with { Events = pr.Events.Add(comment) };
        Attention.MarkRead(ref pr, now: At(6));
        Assert.Null(Attention.LeadOf(pr));
        Attention.MarkUnread(ref pr);
        Assert.Equal("New pull request by @alice", Attention.LeadOf(pr)?.Text);
    }

    // Settings saved before the switch get the new kind ticked; one unticked later stays so.
    [Fact]
    public void TestSavedSettingsGainTheKind()
    {
        var old = new AppSettings().ToJson();
        old.Remove("trackPullRequests");
        old["updateKinds"] = new JsonArray("merged");
        var settings = AppSettings.FromJson(Json.Parse(Json.Bytes(old, JsonStyle.Compact)));
        Assert.Equal([EventKind.Merged, EventKind.PullOpened], settings.UpdateKinds);
        settings = settings with { UpdateKinds = [EventKind.Merged] };
        Assert.Equal([EventKind.Merged], AppSettings.FromJson(settings.ToJson()).UpdateKinds);
    }

    // Issues and pull requests share the 100 new ones a poll, the newest of both first.
    [Fact]
    public async Task TestTheCapIsShared()
    {
        box.Settings = box.Settings with { WatchedIssueRepos = [] };
        await Poll(0);
        foreach (var n in Enumerable.Range(1, 80 - 1 + 1))
        {
            Pull($"PR_{n}", n, created: At(-1000 + (double)n));  // the highest number is the newest
            github.Prs[$"I_{n}"] = new FakeGitHub.PR(UpdatedAt: T0, Node: IssueNode($"I_{n}", number: 1000 + n, author: "alice", updatedAt: T0, createdAt: At(-1000 + (double)n)), Issue: true);
            github.Watched.Insert(0, $"I_{n}");
        }
        box.Settings = box.Settings with { WatchedIssueRepos = ["octo-org/*"] };
        var first = await Poll(3);
        Assert.Equal(100, first.Stats.New);
        Assert.Equal(31, store.State.Prs.Values.Where(x => x.IsListOnly).Select(x => x.Number).Min());  // the 50 newest
        Assert.Equal(100, store.State.Prs.Count);
        Assert.True(store.State.Prs.Values.All(x => x.FoundByList == x.IsPullRequest));
        var second = await Poll(6);
        Assert.Equal(60, second.Stats.New);
        Assert.True(!first.Events.Concat(second.Events).Where(x => !x.IsOwn).Any());
    }

    // Clean-up
    [Fact]
    public async Task TestTheyGoWithTheSwitchTheListAndAnExclusion()
    {
        (string Name, Func<AppSettings, AppSettings> Change)[] leave =
        [
            ("off", settings => settings with { TrackPullRequests = false }),
            ("off the list", settings => settings with { WatchedIssueRepos = ["octo-org/other"] }),
            ("excluded", settings => settings with { ExcludedIssueRepos = ["octo-org/widgets"] }),
        ];
        foreach (var (what, change) in leave)
        {
            store.Update(Reset);
            Configure();
            box.Settings = box.Settings with { ExcludedIssueRepos = [] };
            Pull("PR_1", 1, created: At(-60));
            Pull("PR_2", 2, created: At(-60));
            Pull("PR_3", 3, created: At(-60));
            github.Involved = ["PR_2"];  // I wrote there long ago: no role is known, but it is mine to follow
            await Poll(0);
            Assert.Equal(false, store.State.Prs.Find("PR_2")?.IsListOnly);
            Pull("PR_3", 3, created: At(-60), updated: At(1), state: "MERGED");
            await Poll(3);
            Assert.Equal(PRState.Merged, store.State.Prs.Find("PR_3")?.State);  // kept as long as any merged one
            box.Settings = change(box.Settings);
            github.Pulls = [];
            var result = await Poll(6);
            Assert.Equal(["PR_2"], store.State.Prs.Keys.ToValueSet());
            Assert.Equal([], result.Events);
            Assert.True(store.State.IgnoredIDs.Count == 0, what);
        }
        // Off, then on again: listed quietly, though one was opened meanwhile.
        box.Settings = new AppSettings();
        await Poll(7);
        Configure();
        Pull("PR_4", 4, created: At(8));
        var back = await Poll(9);
        Assert.NotNull(store.State.Prs.Find("PR_4"));
        Assert.True(!back.Events.Where(x => !x.IsOwn).Any());
    }

    // GitHub finds a renamed repository by its old name: its pull requests are not dropped and read again on every poll.
    [Fact]
    public async Task TestARenamedRepositoryStays()
    {
        box.Settings = box.Settings with { WatchedIssueRepos = ["octo-org/old"] };
        Pull("PR_1", 1, created: At(-60), repo: "octo-org/new");
        foreach (var minute in new[] { 0.0, 3, 6 })
        {
            await Poll(minute);
        }
        Assert.NotNull(store.State.Prs.Find("PR_1"));
        Assert.Equal(["PR_1"], Refreshed());
    }

    // My own repositories, and the level
    // My Repositories are on the same list: someone else's pull request there is announced, and stays with either account's poll.
    [Fact]
    public async Task TestMyOwnRepositoriesAreWatchedToo()
    {
        box.Settings = box.Settings with { WatchOwnedIssues = true }; box.Settings = box.Settings with { WatchedIssueRepos = [] };
        _ = await poller.PollAll(accounts: [account, erin], reason: PollReason.Timer);
        Assert.Equal("is:pr is:open archived:false sort:created-desc user:@me", github.Transport.LastPullsQuery());
        Assert.Equal(["dana/*"], Assert.IsType<ValueMap<string, DateTimeOffset>>(store.State.PullsSince?.Find(account.Id)).Keys.ToValueSet());
        Pull("PR_1", 1, created: At(1), repo: "Dana/tools");
        var result = await Poll(3);
        Assert.Equal(["PR_1"], Opened(result.Events));
        github.Pulls = [];  // the search lags, or erin polls alone
        clock.Now = At(6);
        _ = await poller.Poll(account: erin);
        Assert.True(store.State.Prs.Find("PR_1") is not null, "dana's repository, whoever polls");
        await Poll(9);
        Assert.NotNull(store.State.Prs.Find("PR_1"));
        box.Settings = box.Settings with { WatchOwnedIssues = false };
        await Poll(12);
        Assert.Null(store.State.Prs.Find("PR_1"));
    }

    // A poll marks the level before its events are judged, on what it brings and on what was there.
    [Fact]
    public async Task TestAPollSetsTheLevel()
    {
        await Poll(0);
        Pull("PR_1", 1, created: At(1));
        await Poll(3);
        Assert.Equal(false, store.State.Prs.Find("PR_1")?.Everything);
        box.Settings = box.Settings with { EverythingRepos = ["octo-org/*"] };
        Pull("PR_1", 1, created: At(1), updated: At(5), timeline: $$"""
            { "__typename": "IssueComment", "id": "IC_1", "createdAt": "{{Iso(At(5))}}", "url": "https://github.com/x", "body": "Hi", "author": { "login": "bob" } }
            """);
        Pull("PR_2", 2, created: At(5));
        var result = await Poll(6);
        ValueMap<string, NeedReason?> Reasons(ValueList<PREvent> events) => events.Where(x => !x.IsOwn).Select(x => (x.Id, Notify.Reason(x, pr: store.State.Prs[x.PrID]!, updates: new AppSettings().Updates))).ToValueMap(x => x.Item1, x => x.Item2);
        Assert.Equal(ValueMap.Of<string, NeedReason?>(("IC_1", NeedReason.Update), ("opened:PR_2", NeedReason.Update)), Reasons(result.Events));
        Assert.Equal(2, store.State.Prs.Values.Count(x => x.Everything));
        box.Settings = box.Settings with { EverythingRepos = [] };
        await Poll(9);
        Assert.True(Reasons(result.Events).TryGetValue("IC_1", out var reason) && reason is null);  // back at New Items
    }

    // Two accounts
    private async Task<PollReport> Both(double minutes)
    {
        clock.Now = At(minutes);
        return await poller.PollAll(accounts: [account, erin], reason: PollReason.Timer);
    }

    // dana finds erin's review request through the list. Whoever stores it first, erin is asked once and keeps it.
    [Fact]
    public async Task TestAReviewRequestForMyOtherAccountIsNotSwallowed()
    {
        _ = await Both(0);
        foreach (var server in new[] { github, erins })
        {
            Pull("PR_1", 1, created: At(1), requested: ["erin"], on: server);
        }
        await Poll(3);
        Assert.Equal(true, store.State.Prs.Find("PR_1")?.IsListOnly);  // dana's, so far
        store.Update(x => { x.Prs = x.Prs.SetItem("PR_1", x.Prs["PR_1"] with { Muted = true }); });
        erins.Requested = ["PR_1"];
        var report = await Both(6);
        Assert.Equal([EventKind.ReviewRequested], report.Events.Where(x => !x.IsOwn).Select(x => x.Kind));
        var pr = Assert.IsType<TrackedPR>(store.State.Prs.Find("PR_1"));
        Assert.Equal(erin.Id, pr.AccountID);
        Assert.Equal([Role.ReviewRequested], pr.Roles);
        Assert.True(pr.Muted, "what I chose on it stays");
        // A later change is erin's to read: dana's poll neither takes it back nor counts erin's comment as news.
        foreach (var server in new[] { github, erins })
        {
            Pull("PR_1", 1, created: At(1), updated: At(8), requested: ["erin"], timeline: $$"""
                { "__typename": "IssueComment", "id": "IC_1", "createdAt": "{{Iso(At(8))}}", "url": "https://github.com/x", "body": "On it", "author": { "login": "erin" } }
                """, on: server);
        }
        var later = await Both(9);
        Assert.True(later.Events.All(x => x.IsOwn));
        Assert.Single(later.Events);
        Assert.Equal(erin.Id, store.State.Prs.Find("PR_1")?.AccountID);
        Assert.Equal(1, Refreshed().Count(x => x == "PR_1"));  // dana read it once
    }

    // Dismissed while it was only on dana's list: erin's review request brings it back.
    [Fact]
    public async Task TestAReviewRequestForMyOtherAccountEndsADismissal()
    {
        _ = await Both(0);
        foreach (var server in new[] { github, erins })
        {
            Pull("PR_1", 1, created: At(1), requested: ["erin"], on: server);
        }
        await Poll(3);
        store.Update(state =>
        {
            var pr = state.Prs["PR_1"];
            Attention.Dismiss(ref pr, At(4));
            state.Prs = state.Prs.SetItem(pr.Id, pr);
        });
        erins.Requested = ["PR_1"];
        _ = await Both(6);
        var pr = Assert.IsType<TrackedPR>(store.State.Prs.Find("PR_1"));
        Assert.Equal(erin.Id, pr.AccountID);
        Assert.False(pr.Hidden);
        Assert.Equal(NeedReason.ToReview, Attention.NeedReasonOf(pr));
    }

    // Both accounts see it through the list only: one reads and announces it; when that account is off, the other goes on.
    [Fact]
    public async Task TestOneAccountReadsAListOnlyPullRequest()
    {
        _ = await Both(0);
        foreach (var server in new[] { github, erins })
        {
            Pull("PR_1", 1, created: At(1), on: server);
        }
        var report = await Both(3);
        Assert.Equal(["PR_1"], Opened(report.Events));
        var owner = Assert.IsType<Guid>(store.State.Prs.Find("PR_1")?.AccountID);
        _ = await Both(6);
        Assert.Equal(owner, store.State.Prs.Find("PR_1")?.AccountID);  // no back and forth
        ValueList<Account> off = [account, erin];
        var ownerIndex = off.FindIndex(x => x.Id == owner);
        off = off.SetItem(ownerIndex, off[ownerIndex] with { Enabled = false });
        clock.Now = At(9);
        var alone = await poller.PollAll(accounts: off, reason: PollReason.Timer);
        Assert.True(!alone.Events.Where(x => !x.IsOwn).Any());
        Assert.NotEqual(owner, store.State.Prs.Find("PR_1")?.AccountID);
        Assert.Equal(true, store.State.Prs.Find("PR_1")?.IsListOnly);
    }

    // erin's token stops working while her account is on: dana goes on with what erin had, and the switch still removes it.
    [Fact]
    public async Task TestAFailingAccountDoesNotFreezeThem()
    {
        _ = await Both(0);
        foreach (var (n, github) in new[] { (1, erins), (2, erins) })
        {
            Pull($"PR_{n}", n, created: At(-60), on: github);
        }
        _ = await Both(3);
        Assert.Equal([erin.Id], store.State.Prs.Values.Select(x => x.AccountID).ToValueSet());
        erins.Failing = true;
        Pull("PR_1", 1, created: At(-60), updated: At(4), head: "bbb2222");
        foreach (var minute in new[] { 6.0, 9, 12, 15, 18 })
        {
            _ = await Both(minute);
        }
        Assert.Equal("bbb2222", store.State.Prs.Find("PR_1")?.HeadOID);
        Assert.Equal(account.Id, store.State.Prs.Find("PR_1")?.AccountID);
        Assert.Equal(erin.Id, store.State.Prs.Find("PR_2")?.AccountID);  // only she sees it
        box.Settings = box.Settings with { TrackPullRequests = false };
        _ = await Both(21);
        Assert.True(store.State.Prs.Count == 0);
    }

    // An account turned on after the switch lists what it finds quietly, also what was opened since.
    [Fact]
    public async Task TestEachAccountStartsQuietly()
    {
        box.Settings = box.Settings with { TrackPullRequests = false };
        _ = await Both(0);
        box.Settings = box.Settings with { TrackPullRequests = true };
        await Poll(3);
        Pull("PR_1", 1, created: At(60), on: erins);
        var report = await Both(120);
        Assert.NotNull(store.State.Prs.Find("PR_1"));
        Assert.True(!report.Events.Where(x => !x.IsOwn).Any());
    }

    // Both read a new one at the same time: whoever stores it last, it stays with the account it involves.
    [Fact]
    public async Task TestParallelPolls()
    {
        foreach (var slow in new[] { "dana", "erin" })
        {
            var store = new StateStore(file: null);
            var poller = new Poller(new SwitchTransport(Pick, $"{slow}-token"), Token, store, () => box.Settings, clock: clock);
            github.Pulls = [];
            erins.Pulls = [];
            erins.Requested = [];
            clock.Now = At(0);
            _ = await poller.PollAll(accounts: [account, erin], reason: PollReason.Timer);
            foreach (var server in new[] { github, erins })
            {
                Pull("PR_1", 1, created: At(1), requested: ["erin"], on: server);
            }
            erins.Requested = ["PR_1"];
            clock.Now = At(3);
            var report = await poller.PollAll(accounts: [account, erin], reason: PollReason.Timer);
            Assert.Equal(1, report.Events.Count(x => !x.IsOwn && x.Kind == EventKind.ReviewRequested));
            Assert.Equal(erin.Id, store.State.Prs.Find("PR_1")?.AccountID);
            Assert.Equal([Role.ReviewRequested], store.State.Prs.Find("PR_1")?.Roles);
        }
    }

    // One account's refresh takes longer than the other's whole poll.

    // No automations by surprise
    private TrackedPR ListOnly(string id = "PR_1", Func<TrackedPR, TrackedPR>? change = null)
    {
        var pr = new TrackedPR(Id: id, AccountID: account.Id, FirstTrackedAt: T0);
        pr = pr with { Repo = "octo-org/widgets" }; pr = pr with { Number = 1 }; pr = pr with { AuthorLogin = "alice" }; pr = pr with { HeadOID = "b2" }; pr = pr with { FoundByList = true };
        pr = change?.Invoke(pr) ?? pr;
        return pr;
    }

    private PREvent MakeEvent(EventKind kind) => new PREvent(Id: $"e-{kind}", PrID: "PR_1", Kind: kind, Actor: "bob", At: At(1), Summary: "", Url: null, IsOwn: false);

    [Fact]
    public void TestWhatIsListOnly()
    {
        Assert.True(ListOnly().IsListOnly);
        Assert.False(ListOnly(change: x => x with { FoundByList = false }).IsListOnly);
        Assert.False(ListOnly(change: x => x with { Roles = [Role.Mentioned] }).IsListOnly);
        Assert.False(ListOnly(change: x => x with { MyReview = new MyReview(State: "COMMENTED", CommitOID: "b2", SubmittedAt: T0) }).IsListOnly);
        Assert.False(ListOnly(change: x => x with { IsIssue = true }).IsListOnly);
    }

    [Fact]
    public void TestNoEventStartsOrOffersAnything()
    {
        foreach (var mode in new[] { RunMode.Auto, RunMode.Ask })
        {
            foreach (var background in new BackgroundAction?[] { null, BackgroundAction.Review, BackgroundAction.Summarize })
            {
                var rule = new Automation(name: "All", kinds: RawValue.All<EventKind>().ToValueSet(), workingDirectory: folder.Path);
                rule = rule with { Mode = mode };
                rule = rule with { Background = background };
                (int Started, int Other) Plan(TrackedPR pr, Automation rule)
                {
                    var p = AutomationMatcher.Plan(events: RawValue.All<EventKind>().Select(MakeEvent).ToArray(), prs: ValueMap.Of<string, TrackedPR>((pr.Id, pr)), automations: [rule], runs: [], settingsEnabled: true, paused: false, accounts: [account], now: At(2), background: true);
                    return (p.Auto.Count + p.Offers.Count, p.Queued.Count + p.Limited.Count + p.Skipped.Count + p.Failed.Count + p.HeadsUp.Count);
                }
                Assert.True(Plan(ListOnly(), rule) == (0, 0), $"{mode} {background}");
                Assert.Equal(1, Plan(ListOnly(change: x => x with { Roles = [Role.Commenter] }), rule).Started);  // one I have a part in, as before
                rule = rule with { Pr = new PRRef(repo: "octo-org/widgets", number: 1) };
                Assert.Equal(1, Plan(ListOnly(), rule).Started);  // a hook on this one is my own choice
            }
        }
        // By hand, everything stays possible.
        var manual = new Automation(name: "All", kinds: [EventKind.Comment], workingDirectory: folder.Path);
        Assert.Single(AutomationMatcher.Applicable([manual], pr: ListOnly()));
        Assert.Null(manual.Refusal(pr: ListOnly()));
    }

    [Fact]
    public void TestNoHandlerButtonsCatchUpOrStack()
    {
        var handler = Automation.DefaultHandler();
        handler = handler with { Kinds = [] };
        Assert.Null(handler.HandlerEvent(events: [MakeEvent(EventKind.PullOpened), MakeEvent(EventKind.Comment)], pr: ListOnly()));
        Assert.NotNull(handler.HandlerEvent(events: [MakeEvent(EventKind.Comment)], pr: ListOnly(change: x => x with { Roles = [Role.Commenter] })));
        ValueMap<string, SeenHead>? heads = [];
        _ = CatchUp.Missed(heads: ref heads, prs: ValueMap.Of<string, TrackedPR>(("PR_1", ListOnly())), automations: [], runs: [], busy: (ValueSet<string>)[], events: [], accounts: [account], sessions: [], now: At(0));
        Assert.Equal([], heads);  // its wait for a missed review starts when it involves me
        TrackedPR Branch(string id, string head, string @base, ValueSet<Role>? roles = null)
        {
            roles ??= [];
            return ListOnly(id, x => x with { HeadRef = head, BaseRef = @base, DefaultBranch = "main", Roles = roles });
        }
        var bottom = Branch("PR_1", "a", @base: "main", [Role.ReviewRequested]);
        Assert.True(Stacks.Keys(ValueMap.Of<string, TrackedPR>(("PR_1", bottom), ("PR_2", Branch("PR_2", "b", @base: "a")))).Count == 0);
        Assert.Equal(2, Stacks.Keys(ValueMap.Of<string, TrackedPR>(("PR_1", bottom), ("PR_2", Branch("PR_2", "b", @base: "a", [Role.Commenter])))).Count);
    }

    // The phone gets what also alerts on the Mac, not every comment of a busy repository.
    [Fact]
    public void TestPhone()
    {
        var settings = new AppSettings();
        settings = settings with { NtfyTopic = "t" };
        settings = settings with { PhoneOthers = RawValue.All<EventKind>().ToValueSet() };
        Assert.True(settings.PushesToPhone(MakeEvent(EventKind.PullOpened), pr: ListOnly(), now: At(2)));
        Assert.False(settings.PushesToPhone(MakeEvent(EventKind.Comment), pr: ListOnly(), now: At(2)));
        Assert.True(settings.PushesToPhone(MakeEvent(EventKind.Comment), pr: ListOnly(change: x => x with { Roles = [Role.Commenter] }), now: At(2)));
        settings = settings with { UpdateKinds = [] };
        Assert.False(settings.PushesToPhone(MakeEvent(EventKind.PullOpened), pr: ListOnly(), now: At(2)));
    }

    // A state file from before loads, and the new fields survive a round trip.
    [Fact]
    public void TestStateFile()
    {
        var state = new TrackedState();
        state.Prs = state.Prs.SetItem("PR_1", ListOnly());
        state.PullsSince = ValueMap.Of((account.Id, ValueMap.Of(("octo-org/*", T0))));
        var data = StateStore.Encode(state);
        Assert.Equal(state, StateStore.Decode(data));
        var json = Json.Object(Json.Parse(data));
        var prs = Json.Object(json["prs"]);
        Json.Object(prs["PR_1"]).Remove("foundByList");
        json.Remove("pullsSince");
        var old = StateStore.Decode(Json.Bytes(json, JsonStyle.Compact));
        Assert.Equal(false, old.Prs.Find("PR_1")?.IsListOnly);
    }
}

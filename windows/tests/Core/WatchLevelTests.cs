using static PullPing.TestSupport;

namespace PullPing.Tests;

// Level Everything (`IssueWatch.everything`): which repositories have it, what it lets alert, and what lights the menu-bar dot.
public sealed class WatchLevelTests
{
    private AppSettings Settings(Func<AppSettings, AppSettings>? change = null)
    {
        var s = new AppSettings();
        s = change?.Invoke(s) ?? s;
        return s;
    }

    // "widgets": tracked only because it is watched.
    private TrackedPR Pull(string id = "P", Func<TrackedPR, TrackedPR>? change = null)
    {
        var pr = new TrackedPR(Id: id, AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        pr = pr with { Repo = "octo-org/widgets" }; pr = pr with { AuthorLogin = "alice" }; pr = pr with { FoundByList = true };
        pr = change?.Invoke(pr) ?? pr;
        return pr;
    }

    private PREvent MakeEvent(EventKind kind, Func<PREvent, PREvent>? change = null)
    {
        var e = new PREvent(Id: $"E-{kind.Raw()}", PrID: "P", Kind: kind, Actor: "bob", At: T0, Summary: "", Url: null, IsOwn: false);
        if (new EventKind[] { EventKind.CiPassed, EventKind.CiFailed }.Contains(kind))
        {
            e = e with { Actor = "CI" }; e = e with { Bot = true };
        }
        e = change?.Invoke(e) ?? e;
        return e;
    }

    // Which repositories
    [Fact]
    public void TestTheMostSpecificEntryDecides()
    {
        var s = Settings(x => x with { WatchedIssueRepos = ["octo-org/*", "octo-org/quiet", "acme/loud", "acme/*", "dana/busy"], EverythingRepos = ["octo-org/*", "acme/loud", "gone/repo"], EverythingInMine = true, ExcludedIssueRepos = ["octo-org/legacy", "dana/old"] });
        foreach (var (repo, expected) in new[] { ("Octo-Org/Widgets", true), ("octo-org/quiet", false), ("acme/loud", true), ("acme/other", false), ("octo-org/legacy", false), ("dana/tools", true), ("Dana/busy", false), ("dana/old", false), ("dana-x/tools", false), ("gone/repo", false), ("else/where", false) })
        {
            Assert.Equal(expected, IssueWatch.Everything(repo, s, logins: ["Dana", "erin"]));
        }
        var off = s;
        off = off with { WatchOwnedIssues = false };
        Assert.False(IssueWatch.Everything("dana/tools", off, logins: ["dana"]), "my repositories are not watched");
        Assert.False(IssueWatch.Everything("octo-org/widgets", Settings(x => x with { WatchedIssueRepos = ["octo-org/*"] }), logins: []), "New Items is the default");
    }

    [Fact]
    public void TestTheStoreFollowsAChange()
    {
        var store = new StateStore(file: null);
        store.Update(state =>
        {
            state.Prs = state.Prs.SetItem("A", Pull("A", x => x with { Repo = "octo-org/widgets" }));
            state.Prs = state.Prs.SetItem("B", Pull("B", x => x with { Repo = "dana/tools" }));
        });
        IEnumerable<string> Marked() => store.State.Prs.Where(x => x.Value.Everything).Select(x => x.Key).Order(StringComparer.Ordinal);
        store.ApplyLevels(Settings(x => x with { WatchedIssueRepos = ["octo-org/*"], EverythingRepos = ["octo-org/*"] }), logins: ["dana"]);
        Assert.Equal(["A"], Marked());
        store.ApplyLevels(Settings(x => x with { EverythingInMine = true }), logins: ["dana"]);
        Assert.Equal(["B"], Marked());
        store.ApplyLevels(Settings(), logins: ["dana"]);
        Assert.Equal([], Marked());
    }

    // What alerts
    // Every kind, on what I only watch: at New Items only the opening, at Everything what is ticked, never a bot's.
    [Fact]
    public void TestKindByLevelByActor()
    {
        var issue = Pull();
        var discussion = Pull();
        issue = issue with { IsIssue = true };
        issue = issue with { Watched = true };
        issue = issue with { FoundByList = false };
        discussion = discussion with { IsDiscussion = true };
        discussion = discussion with { Watched = true };
        discussion = discussion with { FoundByList = false };
        ValueSet<EventKind> ticked = [EventKind.PullOpened, EventKind.DiscussionOpened, EventKind.Comment, EventKind.ReviewApproved, EventKind.Merged, EventKind.NewCommits, EventKind.CiFailed, EventKind.Labeled];
        var updates = new UpdateRules(kinds: ticked);
        foreach (var foreachItem in new[] { Pull(), issue, discussion })
        {
            var item = foreachItem;
            // What has a reason of its own aside; an issue or discussion has no reviews, pushes or CI.
            IEnumerable<EventKind> kinds = item.IsPullRequest ? RawValue.All<EventKind>().Where(x => !new EventKind[] { EventKind.Mentioned, EventKind.Assigned, EventKind.Reminder, EventKind.ReviewRequested, EventKind.ReviewReminder, EventKind.IssueOpened }.Contains(x)) : [EventKind.Comment, EventKind.Closed, EventKind.Reopened, EventKind.Retitled, EventKind.Labeled, EventKind.Answered, EventKind.DiscussionOpened];
            foreach (var kind in kinds)
            {
                var comment = item.IsIssue && kind == EventKind.Comment;  // on a watched issue: New comments, as before, at both levels
                foreach (var everything in new[] { false, true })
                {
                    item = item with { Everything = everything };
                    var opening = new EventKind[] { EventKind.PullOpened, EventKind.DiscussionOpened }.Contains(kind);
                    NeedReason? expected = comment ? NeedReason.NewComments : ticked.Contains(kind) && (opening || everything) ? NeedReason.Update : null;
                    Assert.Equal(expected, Notify.Reason(MakeEvent(kind), pr: item, updates: updates));
                    Assert.True(Notify.Reason(MakeEvent(kind, x => x with { IsOwn = true }), pr: item, updates: updates) is null, "mine");
                    Assert.Equal(comment ? NeedReason.NewComments : null, Notify.Reason(MakeEvent(kind, x => x with { App = true }), pr: item, updates: updates));
                    if (!new EventKind[] { EventKind.CiPassed, EventKind.CiFailed }.Contains(kind))
                    {
                        Assert.Equal(comment ? NeedReason.NewComments : null, Notify.Reason(MakeEvent(kind, x => x with { Bot = true }), pr: item, updates: updates));
                    }
                    var withEvent = item;
                    withEvent = withEvent with { Events = [MakeEvent(kind)] };
                    if (!comment)
                    {
                        Assert.True(Attention.NeedReasonOf(withEvent) is null, "an update never needs me");
                    }
                }
            }
        }
    }

    // The repository's own checklist, and an item I have a part in but is not mine.
    [Fact]
    public void TestTheChecklistOfTheRepository()
    {
        var updates = new UpdateRules(kinds: [EventKind.Merged], byRepo: ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/widgets", [EventKind.Comment])));
        var pr = Pull(change: x => x with { Everything = true });
        Assert.Equal(NeedReason.Update, Notify.Reason(MakeEvent(EventKind.Comment), pr: pr, updates: updates));
        Assert.Null(Notify.Reason(MakeEvent(EventKind.Merged), pr: pr, updates: updates));
        var followed = Pull(change: x => x with { Everything = true, FoundByList = false, Roles = [Role.Commenter] });
        Assert.Equal(NeedReason.Update, Notify.Reason(MakeEvent(EventKind.Comment), pr: followed, updates: updates));  // every event there, also where I wrote
        Assert.True(Notify.Reason(MakeEvent(EventKind.Comment), pr: Pull(change: x => x with { FoundByList = false, Roles = [Role.Commenter] }), updates: updates) is null, "New Items: as before");
        Assert.Equal(NeedReason.Mentioned, Notify.Reason(MakeEvent(EventKind.Mentioned), pr: pr, updates: updates));  // my turn comes first
    }

    // Who did it is read for pushes, merges and labels too, without Ignore Bots silencing them.
    [Fact]
    public void TestBotsAreKnown()
    {
        var node = $$"""
            { "__typename": "MergedEvent", "id": "M", "createdAt": "{{Iso(T0)}}", "actor": { "__typename": "Bot", "login": "merge-bot" } },
            { "__typename": "LabeledEvent", "id": "L", "createdAt": "{{Iso(T0)}}", "actor": { "__typename": "User", "login": "bob" }, "label": { "name": "x" } }
            """;
        var raw = RawPR.FromJson(Json.Parse(PrNode("P", number: 1, author: "alice", updatedAt: T0, head: "new", timeline: node)));
        var snapshot = GitHubClient.SnapshotOf(raw);
        snapshot = snapshot with { HeadAuthorLogin = "dependabot[bot]" };
        var old = Pull(change: x => x with { HeadOID = "old", LastSeenAt = T0.Plus(-60) });
        var events = EventEngine.Diff(old: old, snapshot: snapshot, me: Me, accountID: old.AccountID, inRequestedSearch: false, inReviewedSearch: false, ignoreBots: true, foundByList: true, now: T0).Events;
        Assert.Equal(ValueMap.Of<EventKind, bool?>((EventKind.Merged, true), (EventKind.Labeled, null), (EventKind.NewCommits, true)), events.Select(x => (x.Kind, x.App)).ToValueMap(x => x.Item1, x => x.Item2));
        Assert.True(events.All(x => !x.IsOwn && x.Bot == null), "rules on merges and pushes start as before");
    }

    // The dot
    [Fact]
    public void TestWhatLightsTheDot()
    {
        var updates = new UpdateRules(kinds: [EventKind.Comment]);
        bool Lights(ValueList<EventKind> kinds, Func<TrackedPR, TrackedPR>? change = null)
        {
            var pr = Pull(change: item => item with { Events = kinds.Select(kind => MakeEvent(kind)).ToValueList() });
            return Attention.LightsDot(change?.Invoke(pr) ?? pr, updates, T0.Plus(60));
        }

        Assert.False(Lights([EventKind.Comment, EventKind.PullOpened]), "New Items: never, as in 0.16.0's first change");
        Assert.True(Lights([EventKind.Comment], item => item with { Everything = true }));
        Assert.True(Lights([EventKind.Comment, EventKind.Labeled], item => item with { Everything = true }));
        Assert.False(Lights([EventKind.Labeled, EventKind.Merged], item => item with { Everything = true }), "not ticked");
        Assert.False(Lights([EventKind.Comment], item => item with { Everything = true, LastReadAt = T0.Plus(1) }), "read");
        Assert.False(Lights([EventKind.Comment], item => item with { Everything = true, Muted = true }));
        Assert.True(Lights([EventKind.Reminder]), "a reminder I set");
        Assert.True(Lights([EventKind.Labeled], item => item with { Roles = [Role.Commenter] }), "one I have a part in: anything new");
        TrackedPR Discussion(TrackedPR item) => item with { IsDiscussion = true, Watched = true };
        Assert.True(Lights([EventKind.Closed], Discussion), "discussions and issues at New Items: as before");
        Assert.False(Lights([EventKind.Closed], item => Discussion(item) with { Everything = true }));
        Assert.True(Lights([EventKind.IssueOpened], item => item with { IsIssue = true, Watched = true, Everything = true }), "a new issue has a reason of its own");
    }

    // Old files and the scenario
    // Files from before have no level: nothing changes for anyone who picks none.
    [Fact]
    public void TestOldFiles()
    {
        var old = AppSettings.FromJson(Json.Parse("""{"watchedIssueRepos":["octo-org/*"],"trackPullRequests":true}"""));
        Assert.Equal([true, false], [old.EverythingRepos.Count == 0, old.EverythingInMine]);
        var state = new TrackedState();
        state.Prs = state.Prs.SetItem("P", Pull());
        var json = Json.Object(Json.Parse(StateStore.Encode(state)));
        Json.Object(Json.Object(json["prs"])["P"]).Remove("everything");
        Assert.Equal(state, StateStore.Decode(Json.Bytes(json, JsonStyle.Compact)));
    }

    [Fact]
    public void TestTheScenario()
    {
        var pr = Pull();
        Assert.Equal(Scenario.NewPullRequest, Scenario.Derive(events: [MakeEvent(EventKind.PullOpened), MakeEvent(EventKind.Comment)], pr: pr));
        Assert.Equal(Scenario.NewPullRequest, Scenario.Derive(events: [], pr: pr));  // a run by hand
        Assert.Equal(Scenario.General, Scenario.Derive(events: [MakeEvent(EventKind.Comment)], pr: pr));
        Assert.Equal(Scenario.Comments, Scenario.Derive(events: [MakeEvent(EventKind.PullOpened), MakeEvent(EventKind.Mentioned)], pr: Pull(change: x => x with { Roles = [Role.Mentioned] })));
        Assert.Equal(Scenario.General, Scenario.Derive(events: [], pr: Pull(change: x => x with { FoundByList = false })));
        Assert.Contains("Do not post anything on GitHub.", Scenario.NewPullRequest.BuiltIn);
        Assert.True(Text.Count(Scenario.NewPullRequest.BuiltIn) <= ScenarioText.MaxTaskLength);
    }
}

// `pullping repos watch|unwatch`.
public sealed class ReposWatchTests : IDisposable
{
    private readonly TestFolder dir = new();
    private readonly AutomationStore store;
    private readonly Prefs prefs = Prefs.Memory();

    public ReposWatchTests()
    {
        dir.Folder("clones");
        store = new AutomationStore(dir["automations.json"], repair: false);
    }

    private Dictionary<string, string> EnvironmentForCommand() => dir.Env(("PWD", dir.Path), ("PULLPING_REQUESTS", dir["requests"]));

    public void Dispose() => dir.Dispose();

    private AppSettings Saved => prefs.Settings;
    private CliResult Repos(params string[] line) => AutomationCLI.Run(["repos", .. line], store, EnvironmentForCommand(), T0, prefs: prefs);
    private CliResult Run(params string[] args) => AutomationCLI.Run(["settings", .. args], store, EnvironmentForCommand(), T0, prefs: prefs);

    [Fact]
    public void TestWatchAndUnwatch()
    {
        Assert.Equal("""
            Watching octo-org/widgets: what is new, on issues.
            note: pull requests are not followed (pullping settings set trackPullRequests true)
            note: discussions are not followed (pullping settings set trackDiscussions true)
            """, Repos("watch", "Octo-Org/Widgets").Output);
        Assert.Equal([["octo-org/widgets"], []], [Saved.WatchedIssueRepos, Saved.EverythingRepos]);
        Assert.True(prefs.Changed, "the app is told");
        foreach (var key in new[] { "trackPullRequests", "trackDiscussions" })
        {
            Run("set", key, "true");
        }
        Assert.Equal("Watching acme/*: every event ticked for it, on issues and pull requests and discussions.", Repos("watch", "acme/*", "--everything").Output);
        Assert.Equal([["octo-org/widgets", "acme/*"], ["acme/*"]], [Saved.WatchedIssueRepos, Saved.EverythingRepos]);
        _ = Repos("watch", "octo-org/widgets", "--everything");
        Assert.Equal(["acme/*", "octo-org/widgets"], Saved.EverythingRepos);
        _ = Repos("watch", "acme/*");
        Assert.Equal([["octo-org/widgets", "acme/*"], ["octo-org/widgets"]], [Saved.WatchedIssueRepos, Saved.EverythingRepos]);  // watch says the level
        Assert.Equal("No longer watching octo-org/widgets.", Repos("unwatch", "OCTO-ORG/widgets").Output);
        Assert.Equal([["acme/*"], []], [Saved.WatchedIssueRepos, Saved.EverythingRepos]);
        Assert.Equal("octo-org/widgets was not watched.", Repos("unwatch", "octo-org/widgets").Output);
    }

    [Fact]
    public void TestRefusals()
    {
        foreach (var bad in new string[][] { ["watch"], ["unwatch"], ["watch", "octo-org"], ["watch", "a/b", "c/d"], ["watch", "a/b,c/d"], ["unwatch", "a/b", "--everything"] })
        {
            var result = AutomationCLI.Run(["repos", .. bad], store: store, env: EnvironmentForCommand(), now: T0, prefs: prefs);
            Assert.Equal(2, result.Status);
        }
        Run("set", "watchedIssueRepos", string.Join(",", Enumerable.Range(1, IssueWatch.MaxRepos).Select(x => $"octo-org/r{x}")));
        var full = Repos("watch", "octo-org/one-more", "--everything");
        Assert.Equal(1, full.Status);
        Assert.True(full.Error.Contains("at most 20 entries"), full.Error);
        Assert.Equal([], Saved.EverythingRepos);  // all or nothing
        _ = Repos("exclude", "octo-org/r1");
        Assert.Contains("octo-org/r1 is in Excluded Repositories, which wins", Repos("watch", "octo-org/r1").Output);
    }
}

using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>
/// The agent's button: on every card an agent can handle, closed and open, in each state. Left out: what the drawn windows and their buttons say to a screen reader,
/// the widths and lines of a crowded row, and the pictures. They need the window (1U1, 1U2).
/// </summary>
public sealed class AgentStepTests
{
    /// <summary>
    /// Every state an item's agent can be in: PR_2 resumes a linked session, PR_9's run waits, PR_13 has a review in the background, the rest start one. Handle with
    /// Agent covers pull requests and issues, not discussions (its default).
    /// </summary>
    private static Store AgentStore(StoreFixture world, bool handler = true)
    {
        var store = Fixtures.SampleStore(world.Seams);
        store.MutateAutomationFile(x =>
        {
            x.Enabled = true;
            x.FindSessions = false;
            x.Targets = [new("terminal", "Terminal", Launcher.Console)];
            x.Handler = x.Handler with { Enabled = handler, Agent = AgentKind.Claude };
            if (!handler) return;
            var prs = store.Tracked.Prs;
            x.SetLink(Link(world, prs["PR_2"]));
            var rule = new Automation("Re-review", [prs["PR_9"].Events[^1].Kind], world.Work) { Mode = RunMode.Auto, DelayMinutes = 120 };
            x.Automations = x.Automations.Add(rule);
            x.QueuedRuns = [new(rule.Id, prs["PR_9"].Events[^1], Delay: new(world.Clock.Now, rule.Name, prs["PR_9"].Ref))];
            x.Runs = [new(Automation.HandlerID, "PR_13", "manual:qa", world.Clock.Now, true, "") { RunID = Guid.NewGuid().Lower(), Background = BackgroundAction.Review, Status = BackgroundStatus.Running }];
        });
        return store;
    }

    private static SessionLink Link(StoreFixture world, TrackedPR pr) => new(pr.Ref, AgentKind.Claude, "11111111-2222-4333-8444-555555555555", world.Work, world.Clock.Now, "qa", "");

    [Fact]
    public void TheStepFollowsWhatTheMenuWouldDo() => On(world =>
    {
        var store = AgentStore(world);
        AgentStep? Step(string id) => store.AgentStepOf(store.Tracked.Prs[id]);
        Assert.Equal(("Handle with Agent", "Handle", "Start a new Claude session on this pull request, in Terminal"), (Step("PR_3")?.Title, Step("PR_3")?.Short, Step("PR_3")?.Help));
        Assert.Equal(("Resume Session", "Resume the Claude session linked to this pull request, in Terminal"), (Step("PR_2")?.Title, Step("PR_2")?.Help));
        Assert.Equal((AgentStep.States.Starts, "Run Now"), (Step("PR_9")!.State, Step("PR_9")!.Title));
        Assert.StartsWith("Starts ", Step("PR_9")!.Words);
        Assert.NotNull(Step("PR_9")!.Cancel);
        Assert.Equal(AgentStep.States.Running, Step("PR_13")!.State);
        Assert.Equal("Review in Background is running", Step("PR_13")!.Line);
        Assert.Null(Step("PR_13")!.Run);  // it runs already
        Assert.Equal("Handle with Agent", Step("I_1")?.Title);
        Assert.Null(Step("D_1"));  // not for discussions until asked for
        foreach (var pr in store.Tracked.Prs.Values) Assert.True(store.AgentStepOf(pr) is not null == store.AgentMenuShown(pr), pr.Id);
        var off = AgentStore(world, handler: false);
        Assert.All(off.Tracked.Prs.Values, x => Assert.Null(off.AgentStepOf(x)));  // Handle with Agent off: everything as before
        return Task.CompletedTask;
    });

    /// <summary>New: a card that did not change is equal, so a screen draws it only once.</summary>
    [Fact]
    public void AStepThatDidNotChangeIsEqual() => On(world =>
    {
        var store = AgentStore(world);
        foreach (var pr in store.Tracked.Prs.Values)
        {
            Assert.Equal(store.AgentStepOf(pr), store.AgentStepOf(pr));
            Assert.Equal(store.HandlerActions(pr, null, null), store.HandlerActions(pr, null, null));
        }
        return Task.CompletedTask;
    });

    /// <summary>A pull request that is only on the watch list: no button on its card or notification, its menu still starts one.</summary>
    [Fact]
    public void AListOnlyPullRequestOffersNothing() => On(world =>
    {
        var store = AgentStore(world);
        var pr = store.Tracked.Prs["PR_3"] with { FoundByList = true, Roles = [], MyReview = null };
        Assert.True(pr.IsListOnly);
        Assert.Null(store.AgentStepOf(pr));
        Assert.Null(store.Handler.HandlerEvent(pr.Events, pr));
        Assert.True(store.AgentMenuShown(pr));
        Assert.Equal("Handle with Agent", store.AgentStepOf(pr with { Roles = [Role.ReviewRequested] })?.Title);
        return Task.CompletedTask;
    });

    /// <summary>
    /// News on a pull request that is only on the watch list stays in the lists; one I have a part in, a watched discussion and a due reminder light the dot.
    /// </summary>
    [Fact]
    public void AListOnlyPullRequestDoesNotLightTheTrayDot() => On(world =>
    {
        var store = AgentStore(world);
        var one = store.Tracked.Prs["PR_3"] with { FoundByList = true, Roles = [], MyReview = null, IsDiscussion = false, LastReadAt = null };
        (int Dot, int Lists) Count(EventKind kind = EventKind.Comment, Func<TrackedPR, TrackedPR>? change = null)
        {
            var pr = one with { Events = [new($"x-{kind}", "PR_3", kind, "carol", store.Now.Plus(-60), "", one.Url, false)] };
            pr = change?.Invoke(pr) ?? pr;
            store.Mutate(x => x.Prs = ValueMap.Of<string, TrackedPR>(("PR_3", pr)));
            return (store.NewCount, store.SignalsIn(Scope.All).Values.Sum(x => x.New));
        }
        Assert.Equal((0, 1), Count());
        Assert.Equal((0, 1), Count(EventKind.PullOpened));
        Assert.Equal((1, 1), Count(change: x => x with { Roles = [Role.Commenter] }));
        Assert.Equal((1, 1), Count(change: x => x with { IsDiscussion = true }));
        Assert.Equal((1, 1), Count(EventKind.Reminder));
        return Task.CompletedTask;
    });

    /// <summary>The pill says it already, as for a new issue.</summary>
    [Fact]
    public void ANewPullRequestIsSaidOnce() => On(world =>
    {
        var pr = AgentStore(world).Tracked.Prs["PR_3"];
        pr = pr with { Events = [new("opened:PR_3", "PR_3", EventKind.PullOpened, "carol", world.Clock.Now, "", pr.Url, false)] };
        Assert.Null(pr.NewsBeside([new("New pull request by @carol", "", LookRole.News)]));
        Assert.NotNull(pr.NewsBeside([]));
        return Task.CompletedTask;
    });

    [Fact]
    public void ShorterStatus()
    {
        Assert.Equal(["Re-review requested", "Re-review"], TrackedPR.Shorter("Re-review requested by @carol"));
        Assert.Equal(["New issue"], TrackedPR.Shorter("New issue by @dave"));
        Assert.Equal(["CI failed"], TrackedPR.Shorter("CI failed: test (macos-14)"));
        Assert.Equal(["Team docs-team", "Team"], TrackedPR.Shorter("Requested from team docs-team"));
        Assert.Empty(TrackedPR.Shorter("Conflicts with base"));
    }

    private static NotificationContent Content(Store store, TrackedPR pr, ValueList<PanelAction> actions, string account = "@dana") =>
        NotificationText.Content(new(pr, [pr.Events[^1]], true, account, actions), PanelCommands.None, store.Now);

    /// <summary>The agent's button leads a notification, closed too; Open stands beside it. Without an agent Open leads.</summary>
    [Fact]
    public void NotificationLeadsWithTheAgent() => On(world =>
    {
        var store = AgentStore(world);
        var pr = store.Tracked.Prs["PR_2"];
        var linked = Content(store, pr, store.HandlerActions(pr, null, null));
        Assert.Equal(("Resume Session", "Resume", true), (linked.Primary?.Title, linked.Primary?.Short, linked.Primary?.Prominent));
        Assert.Equal("Resume the Claude session linked to this pull request, in Terminal", linked.Primary?.Tip);
        Assert.DoesNotContain(linked.Actions, x => x.Prominent);  // one filled button
        Assert.Contains(linked.Actions, x => x.Title == "Open");
        var plain = Content(store, pr, []);
        Assert.Equal(("Open", null), (plain.Primary?.Title, plain.Primary?.Short));
        Assert.DoesNotContain(plain.Actions, x => x.Title == "Open");
        Assert.All([linked.Primary!, .. linked.Actions, .. plain.Actions], x => Assert.NotEmpty(x.Tip));
        return Task.CompletedTask;
    });

    /// <summary>What a crowded row drops first is in the chevron's menu too, and the agent's button stays in front (Swift: `test_crowdedRowsKeepTheAgentWhole`, its words).</summary>
    [Fact]
    public void WhatACrowdedRowDropsIsInTheMenu() => On(world =>
    {
        var store = AgentStore(world);
        const string account = "@aleksandra-wisniewska-kowalczyk";
        var pr = store.Tracked.Prs["PR_2"];
        var linked = Content(store, pr, store.HandlerActions(pr, null, null), account);
        Assert.Equal(["Resume Session Without Showing", "New Session"], linked.Actions.Where(x => x.InMenu).Select(x => x.Title));
        Assert.Contains(linked.Actions, x => x.Title == "More agent options");
        var one = store.Tracked.Prs["PR_1"];
        store.MutateAutomationFile(x => x.SetLink(Link(world, one)));
        const string offer = "Run Review every payment change";
        var run = new PanelAction(Guid.NewGuid(), offer, new("offer", () => { })) { Quiet = new("quiet", () => { }) };
        Assert.Equal(offer, Content(store, one, [run, .. store.HandlerActions(one, null, null)], account).Primary?.Title);
        return Task.CompletedTask;
    });

    /// <summary>What the checks and reviews say, where the item is open.</summary>
    [Fact]
    public void ChecksInWords() => On(world =>
    {
        var store = AgentStore(world);
        IEnumerable<string> Checks(string id) => Content(store, store.Tracked.Prs[id], []).Pills.Select(x => x.Text);
        Assert.Equal(["1 of 2 checks failed"], Checks("PR_2"));
        Assert.Empty(Checks("PR_1"));  // ready to merge: its sentence says both
        Assert.Equal(["Checks passed"], Checks("PR_10"));
        Assert.Equal(["Checks running"], Checks("PR_3"));
        Assert.Empty(Checks("I_1"));  // an issue has none
        return Task.CompletedTask;
    });
}

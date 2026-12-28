using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>The notice for an automatic run that its rule's runs per pull request stopped, and the head commit on run records.</summary>
public sealed class LimitNoticeTests
{
    private const string PrID = RunWorld.PrID;
    private const double Hour = 3600;

    private static RunRecord Ran(Automation a, StoreFixture world, string e = "old", string prID = PrID, double ago = Hour, bool ok = true, string detail = "", string? head = null) =>
        new(a.Id, prID, e, world.Clock.Now.Plus(-ago), ok, detail, Head: head);
    private static ValueList<FakeNotifications.NoteCall> Notices(StoreFixture world) => world.Notifications.Notes.Where(x => x.Actions.Count > 0).ToValueList();

    [Fact]
    public void TwoStoppedRunsGiveOneNoticeAndRunAnywayStartsOne() => On(async world =>
    {
        var a = world.Rule("Review") with { MaxRunsPerPR = 1 };
        var store = world.MakeStore(configure: x => { x.Automations = [a]; x.Runs = [Ran(a, world)]; });
        store.Edit(x => x with { HeadOID = "a1" });
        store.NoPopups();
        await world.Check(store, world.Event("rr1"));
        await world.Check(store, world.Event("rr2"));
        var notice = Assert.Single(Notices(world));
        Assert.Equal("Review reached its limit", notice.Title);
        Assert.Contains("already ran 1 time on this pull request", notice.Text);
        Assert.Equal(["Run Anyway", "Open Settings"], notice.Actions.Select(x => x.Title));
        Assert.Contains("the limit of this rule. Change Runs per pull request in Settings › Rules.", notice.Text);
        Assert.Empty(world.Launcher.Plans);

        Assert.Single(await world.Capture(store, notice.Actions[0].Run.Run));
        var run = store.Saved().Runs[^1];
        Assert.Equal(("rr1", "a1"), (run.EventID, run.Head));
        Assert.Empty(world.Failures);
        await world.Check(store, world.Event("rr3"));
        Assert.Single(Notices(world));  // no second notice after Run Anyway
        notice.Actions[1].Run.Run();
        Assert.Equal((SettingsPages.Rules, "Limits"), world.Windows.Settings[^1]);
    });

    /// <summary>The rule follows the default: the notice and the activity line say so, and its button goes to Automations, Limits.</summary>
    [Fact]
    public void TheNoticeSaysWhenTheDefaultStoppedIt() => On(async world =>
    {
        var a = world.Rule("Review");
        var store = world.MakeStore(configure: x =>
        {
            x.Automations = [a];
            x.SetLimit(Limit.MaxRunsPerPR, 2);
            x.Runs = [Ran(a, world, "old1"), Ran(a, world, "old2")];
        });
        store.NoPopups();
        await world.Check(store, world.Event("rr1"));
        var notice = Assert.Single(Notices(world));
        Assert.Contains("already ran 2 times on this pull request, the default for all rules. Change Runs per pull request in Settings › Automations.", notice.Text);
        notice.Actions[1].Run.Run();
        Assert.Equal((SettingsPages.Automations, "Limits"), world.Windows.Settings[^1]);
        Assert.Equal(["not started: it already ran 2 times on this pull request (Runs per pull request: the default)"], (await store.Lines()).Where(x => x.Contains("not started")));
        Assert.Empty(world.Launcher.Plans);
        // A higher default lets the next one start; no rule was touched.
        store.MutateAutomationFile(x => x.SetLimit(Limit.MaxRunsPerPR, 5));
        Assert.Single(await world.Capture(store, () => _ = world.Check(store, world.Event("rr2"))));
        Assert.Null(store.Saved().Automations[0].MaxRunsPerPR);
    });

    /// <summary>Clicks have no limit until Handle with Agent gets one; then the click says so and starts nothing.</summary>
    [Fact]
    public void HandleWithAgentsOwnLimit() => On(async world =>
    {
        var store = world.MakeStore(handler: true, configure: x =>
        {
            x.SetLimit(Limit.MaxRunsPerPR, 1);
            x.Handler = x.Handler with { WorkingDirectory = world.Work };
            x.Runs = [Ran(x.Handler, world, "manual:1"), Ran(x.Handler, world, "manual:2")];
        });
        Assert.Single(await world.Capture(store, () => store.RunHandler(PrID, Store.HandlerMode.New, null)));
        store.ClickedRuns = [];
        store.MutateAutomationFile(x => x.Handler = x.Handler.WithOwn(Limit.MaxRunsPerPR, 2));
        store.RunHandler(PrID, Store.HandlerMode.New, null);
        Assert.Equal(["Handle with Agent didn't run: Already ran 2 times on this pull request (Runs per pull request: Handle with Agent)"], world.Failures);
        Assert.Single(world.Launcher.Plans);
    });

    /// <summary>The editor: a new rule follows the default, a changed default is no conflict, and a number out of range is not saved.</summary>
    [Fact]
    public void TheRuleEditorFollowsTheDefaultOrKeepsItsOwn() => On(world =>
    {
        var store = world.MakeStore();
        var editing = new RuleEditing();
        editing.Add();
        var id = editing.Selected!.Value;
        var draft = editing.Draft(id, store)!;
        editing.Edit(draft with { Rule = draft.Rule with { Name = "New", Kinds = [EventKind.Comment] } });
        Assert.True(editing.Save(id, store));
        Assert.Null(store.Rules[0].MaxRunsPerPR);
        Assert.Equal(10, store.Rules[0].LimitOf(Limit.MaxRunsPerPR));

        draft = editing.Draft(id, store)!;
        Assert.False((draft with { Rule = draft.Rule.WithOwn(Limit.MinutesBetweenRuns, 0) }).Valid);
        draft = draft with { Rule = draft.Rule.WithOwn(Limit.MinutesBetweenRuns, 7) };
        Assert.True(draft.Valid);
        editing.Edit(draft);
        store.MutateAutomationFile(x => x.SetLimit(Limit.MaxRunsPerPR, 4));
        Assert.True(editing.Save(id, store));  // the default changed, the rule did not
        Assert.Equal((4, 7), (store.Rules[0].LimitOf(Limit.MaxRunsPerPR), store.Rules[0].LimitOf(Limit.MinutesBetweenRuns)));
        Assert.Equal([Limit.MaxRunsPerPR, Limit.MinutesBetweenRuns, Limit.HoursWaiting], store.Rules[0].ShownLimits);
        Assert.Equal([Limit.MaxRunsPerPR, Limit.HoursWaiting, Limit.BackgroundMinutes], store.Handler.ShownLimits);
        return Task.CompletedTask;
    });

    /// <summary>A push minutes after a run: one activity line that says until when it waits, then one run, once.</summary>
    [Fact]
    public void ARunHeldByTheCooldownSaysSoAndStartsOnce() => On(async world =>
    {
        var a = world.Rule("Review");
        var ran = world.Clock.Now.Plus(-300);
        var store = world.MakeStore(configure: x => { x.Automations = [a]; x.Runs = [Ran(a, world, ago: 300, head: "a1")]; });
        store.Edit(x => x with { HeadOID = "b2" });
        store.NoPopups();
        async Task<ValueList<string>> Said() => (await store.Lines()).Where(x => x.Contains("waits until") || x.Contains("dropped") || x.Contains("not started")).ToValueList();
        await world.Check(store, world.Event("rr1"));
        world.Pass(1);
        await world.Check(store, world.Event("rr2"));
        await world.Check(store);
        var line = $"waits until {Ages.Time(ran.Plus(600))}: this rule ran here less than 10 minutes ago";
        Assert.Equal([line, line], await Said());  // one per event, none dropped
        Assert.Equal(["rr2"], store.Saved().QueuedRuns.Select(x => x.Event.Id));
        Assert.Empty(world.Launcher.Plans);

        store.MutateAutomationFile(x => x.Runs = [x.Runs[0] with { At = world.Clock.Now.Plus(-660) }]);
        Assert.Single(await world.Capture(store, () => _ = world.Check(store)));
        await world.Check(store);
        Assert.Single(world.Launcher.Plans);
        Assert.Empty(store.Saved().QueuedRuns);
        Assert.Equal(2, (await Said()).Count);  // no dropped line for the one that started
        Assert.Empty(world.Failures);
    });

    /// <summary>Every pull request fails for the same reason: a line for each, one notice.</summary>
    [Fact]
    public void FailedStartsGiveOneNoticeForOneErrorAndRunAnywayStartsOne() => On(async world =>
    {
        var a = world.Rule("Review");
        var store = world.MakeStore(configure: x => x.Automations = [a]);
        var other = new TrackedPR("PR_other", store.Pr().AccountID, world.Clock.Now) { Repo = store.Pr().Repo, Number = 999, HeadOID = "a1", Roles = store.Pr().Roles };
        store.Mutate(x => x.Prs = x.Prs.SetItem(PrID, x.Prs[PrID] with { HeadOID = "a1" }).SetItem(other.Id, other));
        store.MutateAutomationFile(x => x.Runs = new[] { PrID, other.Id }.SelectMany(id => Enumerable.Range(1, 3).Select(i => Ran(a, world, $"f{i}", id, ok: false, detail: "Ghostex did not answer", head: "a1"))).ToValueList());
        store.NoPopups();
        await world.Check(store, world.Event("rr"), world.Event("rr", prID: other.Id));
        await world.Check(store, world.Event("rr2"));
        var notice = Assert.Single(Notices(world));
        Assert.Equal("Review can't start", notice.Title);
        Assert.Contains("3 starts failed, the last with: Ghostex did not answer", notice.Text);
        Assert.Equal(3, (await store.Lines()).Count(x => x.StartsWith("not started: 3 starts failed here", StringComparison.Ordinal)));
        Assert.Empty(world.Launcher.Plans);
        Assert.Single(await world.Capture(store, notice.Actions[0].Run.Run));
        Assert.Empty(world.Failures);
    });

    /// <summary>The push waits for the first review; nothing posted 30 minutes later, its rule runs again once.</summary>
    [Fact]
    public void APushDuringTheFirstReviewWaitsThirtyMinutes() => On(async world =>
    {
        var review = world.Rule("Review");
        var again = world.Rule("Re-review", linked: true) with { Kinds = [EventKind.NewCommits], MyReview = MyReviewCondition.NotApproved };
        var store = world.MakeStore(configure: x => { x.Automations = [review, again]; x.Runs = [Ran(review, world, ago: 1200, head: "a1")]; });
        store.MutateAutomationFile(x => x.SetLink(world.Link(store)));
        store.Edit(x => x with { HeadOID = "b2", MyReview = null, Roles = [Role.ReviewRequested], IsDraft = false, State = PRState.Open });
        await world.Check(store, world.Event("head:b2", EventKind.NewCommits));
        await world.Check(store);
        Assert.Equal("head:b2", Assert.Single(store.Saved().QueuedRuns).Event.Id);
        Assert.NotNull(store.Saved().QueuedRuns[0].HeadsUp);
        Assert.Empty(world.Launcher.Plans);
        store.MutateAutomationFile(x => x.QueuedRuns = [x.QueuedRuns[0] with { FirstReview = world.Clock.Now.Plus(-1900), HeadsUp = world.Clock.Now.Plus(-1850) }]);
        Assert.Single(await world.Capture(store, () => _ = world.Check(store)));
        await world.Check(store);
        Assert.Single(world.Launcher.Plans);
        Assert.Equal(review.Id, store.Saved().Runs[^1].AutomationID);
        Assert.Empty(store.Saved().QueuedRuns);
        Assert.Equal(["waits for the first review here to end, 24 hours at most"], (await store.Lines()).Where(x => x.Contains("waits") || x.Contains("dropped") || x.Contains("not started")));
        Assert.Empty(world.Failures);
    });

    /// <summary>A push nobody handled, 31 minutes ago: one line, one run, once.</summary>
    [Fact]
    public void AMissedRunIsCaughtUpOnce() => On(async world =>
    {
        var store = StoreCatchUpTests.OnlyOne(world, world.Rule("Review"), "b2");
        await world.Check(store);
        Assert.True(store.Saved().Heads![PrID].Done);  // the first check starts nothing old
        store.MutateAutomationFile(x => x.Heads = x.Heads!.SetItem(PrID, new("b2", world.Clock.Now.Plus(-1860), false)));
        Assert.Single(await world.Capture(store, () => _ = world.Check(store)));
        await world.Check(store);
        Assert.Single(world.Launcher.Plans);
        Assert.Equal(["missed earlier, starting now"], (await store.Lines()).Where(x => x.Contains("missed earlier")));
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void AStackRunRecordsEachPullRequestsHead() => On(async world =>
    {
        var a = world.Rule("Review");
        var store = world.MakeStore(configure: x => x.Automations = [a]);
        var other = new TrackedPR("PR_other", store.Pr().AccountID, world.Clock.Now) { Repo = store.Pr().Repo, Number = 999, HeadOID = "b2" };
        store.Mutate(x => x.Prs = x.Prs.SetItem(PrID, x.Prs[PrID] with { HeadOID = "a1" }).SetItem(other.Id, other));
        var e = world.Event("rr1");
        await world.Capture(store, () => store.Run(a, PrID, e, auto: true, also: [new(a, other, e)]), runs: 2);
        Assert.Equal(["a1", "b2"], store.Saved().Runs.TakeLast(2).Select(x => x.Head));
        // Both pull requests count as reviewed at their head: the next reminder is a day away.
        foreach (var id in new[] { PrID, other.Id })
        {
            var pr = store.Tracked.Prs[id] with { Roles = [Role.ReviewRequested], Events = [], IsDraft = false, State = PRState.Open, Muted = false, SnoozedUntil = null };
            var next = Reminders.NextReminder(pr, new AppSettings(), world.Clock.Now, store.Saved().Automations, store.Saved().Runs);
            Assert.True((next ?? world.Clock.Now) > world.Clock.Now.Plus(23 * Hour), id);
        }
    });
}

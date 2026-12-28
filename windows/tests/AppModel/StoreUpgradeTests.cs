namespace PullPing.Tests;

/// <summary>Upgrade from 0.14.1, the Store's side (scenario V-02 of `StoreUpgradeQATests`). Needs part 2: its steps of `Handle` are what is tested.</summary>
public sealed class StoreUpgradeTests
{
    [Fact]
    public void Test_V02_theFirstCheckAfterTheUpdateStartsNothingAndShowsNothingFromA014RulesFile() => MainThread.Run(async () =>
    {
        using var fixture = new StoreFixture();
        // The file 0.14.1 itself wrote, its folders and agents moved into the test folder: a Claude run would link a Claude session, and the next resume
        // reads ~/.claude.
        var old = new AutomationStore(fixture.Folder.Write(Fixture.Read("v0141-automations"), "automations.json"), repair: false).Load();
        Assert.Null(old.Heads);  // 0.14.1 kept no heads
        old.Automations = old.Automations.Select(x => x with { WorkingDirectory = fixture.Work, Agent = AgentKind.Codex }).ToValueList();
        old.Sessions = old.Sessions.Select(x => x with { Cwd = fixture.Work, Agent = AgentKind.Codex }).ToValueList();
        old.Handler = old.Handler with { Agent = AgentKind.Codex };
        old.RepoFolders = old.RepoFolders with { Roots = [] };
        Assert.Equal(9, old.Automations.Count);

        var store = fixture.MakeStore();
        store.AutomationStore.Replace(old);
        store.Reload();
        var now = fixture.Clock.Now;
        store.Mutate(state =>
        {
            var asked = state.Prs[StoreFixture.PrID] with
            {
                HeadOID = "b2", HeadRef = null, MyReview = null, Roles = [Role.ReviewRequested], IsDraft = false, State = PRState.Open, Muted = false, Hidden = false, SnoozedUntil = null,
            };
            var moved = new TrackedPR("PR_moved", asked.AccountID, asked.FirstTrackedAt)
            {
                Repo = asked.Repo, Number = 999, HeadOID = "d4", Title = "Moved after my review", MyReview = new("COMMENTED", "c3", now.Plus(-86_400)),
            };
            state.Prs = ValueMap.Of((asked.Id, asked), (moved.Id, moved));
        });
        var nothing = new PollReport([], [], now, now, false);

        await store.Handle(nothing);
        var first = store.AutomationStore.Load().Heads ?? [];
        store.MutateAutomationFile(x => x.Heads = x.Heads?.ToValueMap(y => y.Key, y => y.Value with { Since = now.Plus(-1860) }));
        await store.Handle(nothing);
        await Task.Delay(200);  // a run would start from a task of its own

        var file = store.AutomationStore.Load();
        Assert.Equal([StoreFixture.PrID, "PR_moved"], first.Keys.ToValueSet());  // both pull requests are seen
        Assert.Empty(fixture.Launcher.Plans);
        Assert.Equal((0, 0, 0, 0), (file.QueuedRuns.Count, file.WaitingRuns.Count, file.StackRuns.Count, file.Deliveries.Count));
        Assert.Equal(old.Runs.Count, file.Runs.Count);
        Assert.Empty(fixture.Notifications.Notes);  // no limit notice, no failure
        Assert.Empty(fixture.Notifications.Shown);
        Assert.All(file.Heads!.Values, x => Assert.True(x.Done));
        Assert.Equal(old.Automations.Select(x => x.Id), file.Automations.Select(x => x.Id));

        // The same setup does start: one commit that is not a baseline, 31 minutes old.
        store.MutateAutomationFile(x => x.Heads = x.Heads!.SetItem(StoreFixture.PrID, new("b2", now.Plus(-1860), false)));
        fixture.Launcher.Installed = [Launcher.Terminal];  // the old file names the Mac's
        var plans = await fixture.Capture(store, () => _ = store.Handle(nothing));
        Assert.Single(plans);  // else these rules cannot start at all
        Assert.Empty(fixture.Failures);
    });
}

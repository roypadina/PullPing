using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>The app's side of `Automation.AppliesTo`: buttons, menus, runs by hand, and links of a discussion beside an issue of its number.</summary>
public sealed class StoreAppliesToTests
{
    private static (Store Store, TrackedPR Item, PREvent Event) WithDiscussion(StoreFixture world)
    {
        var store = world.MakeStore(handler: true, configure: x => x.Automations = [world.Rule("Everything") with { Kinds = RawValue.All<EventKind>().ToValueSet(), Mode = RunMode.Ask }]);
        var number = store.Pr().Number;
        var d = new TrackedPR("D_1", store.Pr().AccountID, world.Clock.Now.Plus(-3600))
        {
            IsDiscussion = true, Repo = "octo-org/widgets", Number = number, Title = "How do I resize a widget?", Url = new($"https://github.com/octo-org/widgets/discussions/{number}"),
        };
        store.SetTracked(x => x.Prs = x.Prs.SetItem(d.Id, d));
        return (store, d, world.Event("e", EventKind.DiscussionOpened, d.Id));
    }

    [Fact]
    public void ADiscussionHasNoAgentButtonsUntilAskedFor() => On(async world =>
    {
        var (store, d, e) = WithDiscussion(world);
        ValueList<PanelAction> Buttons() => store.AgentButtons(d, [e], [], world.Clock.Now).Actions;
        ValueList<string> Menu(TrackedPR pr) => store.HandlerSections(pr).SelectMany(x => x.Items).Select(x => x.Title).ToValueList();
        void Background(bool on) => store.MutateAutomationFile(x => x.Background = x.Background with { Enabled = on });
        Assert.Empty(Buttons());
        Assert.Empty(store.HandlerActions(d, e, null));
        Assert.Empty(Menu(d));
        Assert.False(store.AgentMenuShown(d));
        Background(true);
        Assert.Equal(["Draft a Reply in Background"], Menu(d));  // in the menu, for a click
        Assert.Empty(Buttons());  // never on the pop-up
        Background(false);
        Assert.Empty(store.AutomationsFor(d));
        Assert.Equal("Everything does not apply to discussions", store.RunBlocked(store.Rules[0], d));
        Assert.True(store.AgentMenuShown(store.Pr()));
        Assert.NotEmpty(Menu(store.Pr()));
        Assert.NotEmpty(store.AutomationsFor(store.Pr()));
        // A click that was still on screen, or a rule changed since.
        store.Run(store.Rules[0], d.Id, e);
        store.Run(store.Rules[0], d.Id, null);
        store.RunHandler(d.Id, Store.HandlerMode.New, e);
        const string no = "Everything didn't run: Everything does not apply to discussions";
        Assert.Equal([no, no, "Handle with Agent didn't run: Handle with Agent does not apply to discussions"], world.Failures);
        Assert.Empty(world.Launcher.Plans);
        Assert.Empty(store.Saved().Runs);

        world.Notifications.Notes.Clear();
        store.MutateAutomationFile(x =>
        {
            x.Handler = x.Handler with { AppliesTo = x.Handler.AppliesTo.Add(AutomationTarget.Discussions), Enabled = false };
            x.Automations = [x.Automations[0] with { AppliesTo = x.Automations[0].AppliesTo.Add(AutomationTarget.Discussions) }];
        });
        Background(true);
        Assert.Equal(store.HandlerSections(d).Count > 0, store.AgentMenuShown(d));  // never an empty menu
        Background(false);
        store.SetEnabled(Automation.HandlerID, true);
        Assert.NotEmpty(Buttons());
        Assert.True(store.AgentMenuShown(d));
        Assert.Equal($"PullPing: octo-org/widgets discussion #{d.Number}", Assert.Single(await world.Capture(store, () => store.Run(store.Rules[0], d.Id, e))).Title);
        Assert.Empty(world.Failures);
    });

    /// <summary>The clock drops the link of a closed item, not the one of the open item with the same number.</summary>
    [Fact]
    public void TheClockDropsTheRightLink() => On(world =>
    {
        var (store, d, _) = WithDiscussion(world);
        foreach (var closed in new[] { "D_1", "I_same" })
        {
            var i = new TrackedPR("I_same", d.AccountID, world.Clock.Now) { IsIssue = true, Repo = d.Repo, Number = d.Number, Url = new($"https://github.com/octo-org/widgets/issues/{d.Number}") };
            store.SetTracked(x =>
            {
                x.Prs = ValueMap.Of<string, TrackedPR>((d.Id, d), (i.Id, i));
                x.Prs = x.Prs.SetItem(closed, x.Prs[closed] with { State = PRState.Closed, ClosedAt = world.Clock.Now.Plus(-7200) });
            });
            store.MutateAutomationFile(x =>
            {
                foreach (var item in new[] { d, i }) x.SetLink(new(item.Ref, AgentKind.Codex, $"for-{item.Id}", world.Work, world.Clock.Now, "cli", ""));
            });
            store.Tick();
            Assert.Equal([closed == "D_1" ? "for-I_same" : "for-D_1"], store.Links.Select(x => x.SessionID));
        }
        return Task.CompletedTask;
    });
}

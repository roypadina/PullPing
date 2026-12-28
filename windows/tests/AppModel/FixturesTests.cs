namespace PullPing.Tests;

/// <summary>The example world gives the Mac's lists and the panel of docs/screenshots/status-panel.png.</summary>
public sealed class FixturesTests
{
    private static readonly DateTimeOffset Now = TestSupport.T0;
    private readonly Store store = Fixtures.SampleStore(at: Now);

    private ValueList<string> Sections(Filter filter) => filter.Sections(store.PrsIn(Scope.All, filter)).Select(x => $"{x.Title}: {string.Join(" ", x.Prs.Select(y => y.Id))}").ToValueList();

    /// <summary>The assertions about sections and badges of the Mac's `ScreenshotRenderTests`.</summary>
    [Fact]
    public void EveryListHasItsSections()
    {
        Assert.Equal(["To Review: PR_3 PR_9 PR_13", "Your Pull Requests: PR_2 PR_1", "Mentions, Assigned & Reminders: PR_15 D_1 I_1", "Issues in Watched Repositories: I_5", "Waiting for My Reply: I_6"], Sections(Filter.NeedsMe));
        Assert.Equal(["Your Turn: PR_2 PR_1", "Waiting on Others: PR_11 PR_12 PR_10", "Drafts: PR_4"], Sections(Filter.MyPRs));
        Assert.Equal(["Needs Your Review: PR_3 PR_9", "Team Requests: PR_13", "Reviewed: PR_8 PR_14"], Sections(Filter.Reviews));
        Assert.Equal(["Assigned to Me: I_4", "Opened by Me: I_1", "In Watched Repositories: I_5 I_6"], Sections(Filter.Issues));
        Assert.Equal(["Started by Me: D_1", "Taking Part: D_3", "In Watched Repositories: D_2"], Sections(Filter.Discussions));
        Assert.Equal([": PR_15 PR_5 PR_6"], Sections(Filter.Watching));
        Assert.Equal([": I_2 I_3 PR_7"], Sections(Filter.Closed));
        Assert.Equal(["Muted: PR_6", "Dismissed: PR_16"], Sections(Filter.MutedHidden));
        Assert.True(Filter.MyPRs.Sections(store.PrsIn(Scope.All, Filter.MyPRs))[^1].Collapsed, "Drafts start collapsed");
        var map = store.SignalsIn(Scope.All);
        Assert.Equal([10, 2, 3, 3, 1, 0, 0, 0], RawValue.All<Filter>().Select(x => x.SignalOf(map).Needs));
        Assert.Equal([8, 2, 2, 2, 2, 2, 1, 0], RawValue.All<Filter>().Select(x => x.SignalOf(map).New));  // PR_6 muted, PR_16 dismissed: no dot
        Assert.Equal("New issue by @dave", Attention.LeadOf(store.Tracked.Prs["I_5"])?.Text);
        Assert.Null(Attention.LeadOf(store.Tracked.Prs["I_6"]));  // read: no chip
        Assert.True(SpinWait.SpinUntil(() => store.Activity.Count > 0, 5000));  // it comes from the log's own thread
    }

    /// <summary>docs/screenshots/status-panel.png: the Personal account.</summary>
    [Fact]
    public void ThePanelOfTheScreenshot()
    {
        store.PanelAccount = new Scope(Fixtures.Personal.Id).Key;
        var segments = AccountSegment.All(store);
        Assert.Equal(["All 10", "Personal 7", "Work 3"], segments.Select(x => x.Title));
        Assert.Equal([false, true, false], segments.Select(x => x.Chosen));

        var summary = LookSummary.Of(store, store.PanelScope);
        Assert.Equal("7 of 12 need you", summary.Headline);
        Assert.Equal("1 to fix · 5 your turn · 1 ready", summary.Legend);
        Assert.Equal("2 min ago · 7 new", summary.Status);

        var chips = FilterChip.All(store);
        Assert.Equal(["7 Need Me", "5 Mine", "2 Reviews", "3 Issues"], chips.Take(4).Select(x => $"{x.Count} {x.Words}"));
        Assert.Equal(Filter.NeedsMe, chips.Single(x => x.Chosen).Filter);

        var rows = PanelList.Rows(store);
        Assert.Equal([("To Review", 1), ("Your Pull Requests", 2), ("Mentions, Assigned & Reminders", 2)], rows.Take(3).Select(x => (x.Title, x.Rows.Count)));
        Assert.Null(PanelList.Empty(store));
        var first = rows[0].Rows[0];
        Assert.Equal(("Stream large uploads in chunks", "25m", "Pull request · octo-org/widgets #125", "Review what changed since your review"), (first.Title, first.Age, first.PlaceLine, first.Step));
        Assert.Equal([("Re-review · 2 pushes", true, false), ("CI passed", false, true)], first.Pills.Select(x => (x.Text, x.Filled, x.IconOnly)));
        Assert.True(first.Unread);
        Assert.Equal("Dismiss", first.Dismiss?.Title);
        var approved = rows[1].Rows[1];
        Assert.Equal("Pull request · octo-org/widgets #123 · alice approved", approved.PlaceLine);
        Assert.Equal((LookRole.Ready, RowSize.Roomy), (approved.Role, approved.Size));
        Assert.Null(approved.Step);  // only the list's first row says what to do
    }

    /// <summary>A screen draws a row again only when it changed.</summary>
    [Fact]
    public void ARowThatDidNotChangeIsEqual()
    {
        var before = PanelList.Rows(store);
        Assert.Equal(before, PanelList.Rows(store));
        store.SetTracked(x => x.Prs = x.Prs.SetItem("PR_2", x.Prs["PR_2"] with { Title = "Another title" }));
        var after = PanelList.Rows(store);
        Assert.NotEqual(before, after);
        Assert.Equal(before[0], after[0]);
    }

    [Fact]
    public void TheMenusFollowTheState()
    {
        var pr = Menus.Row(store, ["PR_1"]);
        Assert.Equal(["Open in Browser", "Mark as Read", "Dismiss", "Remind Me", "Mute", "Mute octo-org/widgets", "Snooze Notifications", "Run Automation", "", "Stop Tracking"], pr.Select(x => x.Title));
        Assert.Equal("Ctrl+Shift+O", pr[0].Key);
        Assert.Equal(["Unmute"], Menus.Row(store, ["PR_6"]).Where(x => x.Title is "Mute" or "Unmute").Select(x => x.Title));
        Assert.False(Menus.Main(store).Single(x => x.Title == "Stop Tracking").Enabled);  // nothing is selected
        Assert.DoesNotContain(Menus.Tray(store), x => x.Title.StartsWith("Paused until", StringComparison.Ordinal));
        store.Settings = store.Settings with { PausedUntil = Now.Plus(3600) };
        Assert.Contains(Menus.Tray(store), x => x.Title == $"Paused until {Ages.Time(Now.Plus(3600))}");
        var map = store.SignalsIn(Scope.All);
        var filters = Menus.Filters(RawValue.All<Filter>(), map, Filter.Reviews, ["octo-org/widgets"], null, _ => { }, _ => { });
        Assert.Equal(RawValue.All<Filter>().Select(x => x.Title), filters.Select(x => x.Title));  // one repository: no Repository submenu
        Assert.Equal(RawValue.All<Filter>().Select(x => x.SignalOf(map).Needs), filters.Select(x => x.Count));
        Assert.Equal("Reviews", filters.Single(x => x.Checked).Title);
    }

    [Fact]
    public void TheLongStoreHasSixtyOpenItems()
    {
        var all = Fixtures.LongStore(at: Now);
        Assert.Equal(60, all.Tracked.Prs.Values.Count(x => x.State == PRState.Open && !x.Hidden && !x.Muted));
        Assert.Contains(PanelList.Rows(all).SelectMany(x => x.Rows), x => x.Size == RowSize.Dense);
    }

    [Fact]
    public void EveryReasonHasItsPlaceInSettings()
    {
        Assert.Equal(RawValue.All<NeedReason>().ToValueSet().Except([NeedReason.Reminder, NeedReason.WaitingReply]), NeedReason.NotifyOrder.ToValueSet());  // a reminder you set is not a setting
        Assert.Equal(Attention.Counted.ToValueSet().Except([NeedReason.Reminder]), NeedReason.CountOrder.ToValueSet());
        foreach (var kind in RawValue.All<EventKind>()) Assert.NotEqual("", kind.Verb);
    }
}

/// <summary>Settings, Rules: what is typed and not saved, beside the stored rules. (Swift's `RuleEditingTests`; its last test types into the Repositories page.)</summary>
public sealed class RuleEditingTests
{
    private readonly Store store = new(new StateStore(null), [], new());
    private readonly RuleEditing editing = new();
    private readonly Guid id;

    public RuleEditingTests()
    {
        var rule = new Automation("Fix failing CI", [EventKind.CiFailed], "{worktree_dir}");
        store.MutateAutomationFile(x => x.Automations = [rule]);
        id = rule.Id;
    }

    private void Rename(string name)
    {
        var draft = editing.Draft(id, store)!;
        editing.Edit(draft with { Rule = draft.Rule with { Name = name } });
    }
    private void Theirs(string name) => store.MutateAutomationFile(x => x.Automations = [x.Automations[0] with { Name = name }]);

    [Fact]
    public void AnEditIsKeptUntilSaved()
    {
        Rename("Fix it");
        editing.Selected = Automation.HandlerID;  // another rule, and back
        Assert.Equal("Fix it", editing.Draft(id, store)?.Rule.Name);
        Assert.Equal("Fix failing CI", store.Rules[0].Name);
        Assert.True(editing.Save(id, store));
        Assert.Equal("Fix it", store.Rules[0].Name);
        Assert.Empty(editing.Drafts);
    }

    [Fact]
    public void TypedBackIsNoEdit()
    {
        Rename("Fix it");
        Rename("Fix failing CI");
        Assert.Empty(editing.Drafts);
    }

    [Fact]
    public void AChangeFromTheCommandLineIsNotOverwritten()
    {
        Rename("Mine");
        Theirs("Theirs");
        Assert.False(editing.Save(id, store));
        Assert.Equal("Theirs", store.Rules[0].Name);
        Assert.Equal("Mine", editing.Draft(id, store)?.Rule.Name);
        editing.Reload(id, store);
        Assert.Equal("Theirs", editing.Draft(id, store)?.Rule.Name);
        Rename("Mine");
        Theirs("Theirs again");
        Assert.True(editing.Save(id, store, anyway: true));
        Assert.Equal("Mine", store.Rules[0].Name);
    }

    [Fact]
    public void ARuleRemovedMeanwhileKeepsItsEdits()
    {
        Rename("Mine");
        store.RemoveAutomation(id);
        Assert.Equal(["Mine"], editing.Rules(store).Select(x => x.Name));
        Assert.False(editing.Save(id, store));
        editing.Reload(id, store);
        Assert.True(editing.Save(id, store));
        Assert.Equal(["Mine"], store.Rules.Select(x => x.Name));
    }

    /// <summary>The list's switch saves at once: no conflict with an unsaved edit, and Save does not turn it back.</summary>
    [Fact]
    public void TheSwitchAndAnUnsavedEdit()
    {
        Rename("Fix it");
        editing.SetEnabled(id, false, store);
        Assert.Equal((false, "Fix failing CI"), (store.Rules[0].Enabled, store.Rules[0].Name));
        Assert.True(editing.Save(id, store));
        Assert.Equal((false, "Fix it"), (store.Rules[0].Enabled, store.Rules[0].Name));
    }

    [Fact]
    public void ANewRuleIsStoredOnlyWhenSaved()
    {
        editing.Add();
        var added = editing.Selected!.Value;
        Assert.Equal((2, 1), (editing.Rules(store).Count, store.Rules.Count));
        Assert.False(editing.Draft(added, store)!.Valid);
        editing.Revert(added);
        Assert.Single(editing.Rules(store));
    }

    /// <summary>Handle with Agent with no kinds stored means every kind: shown ticked, and that alone is no edit.</summary>
    [Fact]
    public void TheHandlersEveryKind()
    {
        store.MutateAutomationFile(x => x.Handler = x.Handler with { Kinds = [] });
        var draft = editing.Draft(Automation.HandlerID, store)!;
        Assert.Equal(AutomationCLI.Kinds.ToValueSet(), draft.Rule.Kinds);
        Assert.False(draft.Changed);
    }
}

/// <summary>What the pop-up on screen does when something changes, without a window. (The rules one by one: `PopupStyleTests`.)</summary>
public sealed class NotificationPanelsTests
{
    private static readonly DateTimeOffset Now = TestSupport.T0;
    private readonly FakePanels panels = new();
    private readonly Store store;

    public NotificationPanelsTests()
    {
        store = new(new StateStore(null), [Fixtures.Personal], new(), seams: new() { Clock = new Clock(), Notifications = panels });
        panels.Store = store;
    }

    private static PopupRequest Popup(string id, bool alert = false, PopupCase one = PopupCase.Review)
    {
        var sample = Fixtures.Sample(one, Now, id);
        return new(sample.Pr, sample.Events, alert, null, 8, []);
    }
    private ValueList<string> Rows => panels.Current!.Rows.Select(x => x.Pr.Id).ToValueList();

    [Fact]
    public void TheSecondItemMakesAGroupNewestFirst()
    {
        panels.Show(Popup("A"));
        panels.Show(Popup("B"));
        panels.Show(Popup("C"));
        Assert.Equal(["C", "B", "A"], Rows);
        Assert.Equal(["open A", "shut A", "open digest", "update digest"], panels.Calls);
        panels.Show(Popup("A"));  // news about one that is there moves it up
        Assert.Equal(["A", "C", "B"], Rows);
        panels.Dismiss("C");
        Assert.Equal(["A", "B"], Rows);
    }

    [Fact]
    public void ABannerGoesAndAnAlertStays()
    {
        panels.Show(Popup("A"));
        panels.Pass(8);
        Assert.Null(panels.Current);
        panels.Show(Popup("B", alert: true));
        panels.Pass(60);
        Assert.Equal("B", panels.Current?.Pr.Id);
    }

    [Fact]
    public void ChangesWaitWhileThePointerIsOnIt()
    {
        panels.Show(Popup("A"));
        panels.Hover(panels.Current!, true);
        panels.Show(Popup("B"));
        panels.Pass(8);  // the hide timer from before
        Assert.Equal("A", panels.Current?.Pr.Id);
        panels.Hover(panels.Current!, false);
        Assert.Equal(["B", "A"], Rows);
    }

    /// <summary>"The pointer left" can get lost.</summary>
    [Fact]
    public void TheyWaitTenSecondsAtMost()
    {
        panels.Show(Popup("A"));
        panels.Hover(panels.Current!, true);
        panels.Show(Popup("B"));
        panels.Pass(NotificationPanels.HoldLimit);
        Assert.Equal(["B", "A"], Rows);
    }

    [Fact]
    public void APreviewSetsTheRealOneAside()
    {
        panels.Show(Popup("A"));
        panels.Preview(PopupCase.Fix, AlertStyle.Capsule);
        Assert.True(panels.IsPreviewShowing);
        panels.Show(Popup("B"));  // anything real ends the preview
        Assert.False(panels.IsPreviewShowing);
        Assert.Equal(["B", "A"], Rows);
        Assert.Contains("return A", panels.Calls);
    }

    [Fact]
    public void ARunLineGoesAndAFailureStays()
    {
        panels.Show(Popup("A", alert: true));
        Assert.False(panels.SetRun("B", new(RunLine.Phases.Running, "Review started")));  // no pop-up shows it
        Assert.True(panels.SetRun("A", new(RunLine.Phases.Running, "Review started")));
        panels.Pass(NotificationPanels.RunDismissSeconds);
        Assert.Null(panels.Current);
        panels.Show(Popup("A", alert: true));
        panels.SetRun("A", new(RunLine.Phases.Running, "Review started"));
        panels.SetRun("A", new(RunLine.Phases.Failed, "No such folder"));
        panels.Pass(60);
        Assert.Equal("No such folder", panels.Current?.Run?.Text);
    }

    /// <summary>A button's own change applies at once though the pointer is on it, and what waited comes after.</summary>
    [Fact]
    public void CloseWorksUnderThePointer()
    {
        panels.Show(Popup("A"));
        panels.Hover(panels.Current!, true);
        panels.Show(Popup("B"));
        panels.Content(panels.Current!).Close!.Run!.Run();
        Assert.Equal("B", panels.Current?.Pr.Id);
    }

    [Fact]
    public void WhatWasDoneElsewhereGoes()
    {
        var popup = Popup("A", alert: true);
        panels.Show(popup);
        panels.DropStaleReviews(new Dictionary<string, TrackedPR> { ["A"] = popup.Pr });
        Assert.NotNull(panels.Current);
        panels.DropStaleReviews(new Dictionary<string, TrackedPR> { ["A"] = popup.Pr with { State = PRState.Merged, Roles = [Role.Reviewer] } });
        Assert.Null(panels.Current);
    }
}

public sealed class UndoStackTests
{
    [Fact]
    public void AnActionThatRegistersItsOppositeGoesBackAndForth()
    {
        var stack = new UndoStack();
        var on = false;
        void Set(bool value) { on = value; stack.Register("Switch", () => Set(!value)); }
        Set(true);
        Assert.Equal(("Undo Switch", false), (stack.UndoTitle, stack.CanRedo));
        stack.Undo();
        Assert.Equal((false, false, true), (on, stack.CanUndo, stack.CanRedo));
        stack.Redo();
        Assert.Equal((true, true, false), (on, stack.CanUndo, stack.CanRedo));
        stack.Undo();
        Set(true);
        Assert.False(stack.CanRedo);  // something new: there is nothing to do again
    }
}

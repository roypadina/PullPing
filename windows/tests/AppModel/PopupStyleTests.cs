namespace PullPing.Tests;

/// <summary>
/// Pop-up styles: what is on screen, and what the group's rows say. Pure, no windows. Not here: which rows are open and how high they are
/// (`PDNoticeBlock`, `RowsOpen`) belongs to the card, so those lines of the Swift tests are for the window's package; `test_renderStyles` makes pictures.
/// </summary>
public sealed class PopupStyleTests
{
    private static readonly DateTimeOffset Now = TestSupport.T0;
    private static NotificationContent Content(PanelModel model) => NotificationText.Content(model, PanelCommands.None, Now);
    private static PanelAction Handle => new(Automation.HandlerID, "Handle with Agent", new("handle", () => { }));

    /// <summary>
    /// One item: its own pop-up in its case's style. A second (item or message) folds both into the group; later ones join it. The preview never counts (it steps
    /// aside). Only one is ever on screen, so none can move another.
    /// </summary>
    [Fact]
    public void Test_placement()
    {
        Assert.Equal(NotificationPanels.Placements.Own, NotificationPanels.Placement(null));
        Assert.Equal(NotificationPanels.Placements.Own, NotificationPanels.Placement(NotificationPanels.PreviewID));
        Assert.Equal(NotificationPanels.Placements.NewGroup, NotificationPanels.Placement("PR_1"));
        Assert.Equal(NotificationPanels.Placements.NewGroup, NotificationPanels.Placement("note:x"));
        Assert.Equal(NotificationPanels.Placements.IntoGroup, NotificationPanels.Placement(NotificationPanels.GroupID));
        Assert.True(NotificationPanels.IsItemPanel("PR_1", note: false));
        foreach (var (id, note) in new[] { (NotificationPanels.PreviewID, false), (NotificationPanels.GroupID, false), ("note:x", true) })
            Assert.False(NotificationPanels.IsItemPanel(id, note), id);
    }

    /// <summary>
    /// The frame depends on the style and the screen only. On Windows it stands at the lower right, so the edge that stays is the bottom one; the card fits a small
    /// screen.
    /// </summary>
    [Fact]
    public void Test_frameFitsAndTheEdgeStays()
    {
        foreach (var work in new[] { (X: 0.0, Y: 0.0, Width: 1470.0, Height: 919.0), (X: -1280.0, Y: 40.0, Width: 1280.0, Height: 520.0) })
            foreach (var style in RawValue.All<AlertStyle>())
            {
                var frame = NotificationPanels.Frame(style, work);
                // The card; the transparent room around it for the shadow may reach past the screen's edge.
                const double inset = NotificationPanels.Inset, margin = NotificationPanels.Margin;
                var (left, right, top, bottom) = (frame.X + inset, frame.X + frame.Width - inset, frame.Y, frame.Y + frame.Height - inset);
                Assert.Equal((work.X + work.Width - margin, work.Y + work.Height - margin), (right, bottom));
                Assert.True(left >= work.X && top >= work.Y, $"{style} inside {work}");
                Assert.True(bottom - top <= work.Height - 2 * margin);
            }
    }

    /// <summary>The group's rows say what their item's own pop-up would.</summary>
    [Fact]
    public void Test_groupRows()
    {
        var six = Content(Fixtures.SampleGroup(Now));
        Assert.Equal(6, six.Rows.Count);
        Assert.Equal("6 updates", six.State);
        Assert.Equal(5, NotificationPanels.MaxRows);  // "+1 more"
        Assert.Equal("acme/api #214", six.Rows[0].Place);
        Assert.Equal("riley · now", six.Rows[0].Who);
        Assert.Equal("jordan · 4 min", six.Rows[2].Who);
        Assert.Equal(6, six.Rows.Select(x => x.Id).Distinct().Count());
        Assert.Equal("1 update", Content(Fixtures.SampleGroup(Now, 1)).State);
        Assert.Equal("3 h", PopupText.Age(Now, Now.Plus(3 * 3600)));
    }

    /// <summary>"Close All" runs every row's ✕ (the rows under "+N more" too).</summary>
    [Fact]
    public void Test_closeAllRunsEveryRowsClose()
    {
        List<string> closed = [];
        var model = Fixtures.SampleGroup(Now);
        var rows = NotificationText.Content(model, PanelCommands.None with { Close = closed.Add }, Now).Rows;
        Assert.Equal(6, rows.Count);
        Assert.All(rows, x => Assert.NotNull(x.Close?.Run));
        foreach (var row in rows) row.Close!.Run!.Run();
        Assert.Equal(model.Rows.Select(x => x.Pr.Id), closed);
    }

    /// <summary>While the pointer is on the pop-up, changes wait for it to leave; the pop-up's own buttons act at once.</summary>
    [Fact]
    public void Test_hoverHolds()
    {
        Assert.True(NotificationPanels.Holds(hovering: true, acting: false));
        Assert.False(NotificationPanels.Holds(hovering: true, acting: true));
        Assert.False(NotificationPanels.Holds(hovering: false, acting: false));
    }

    /// <summary>The words come from the event the title is about (the lead), not the latest; the rest read "+N more".</summary>
    [Fact]
    public void Test_textFollowsTheLead()
    {
        var model = Fixtures.TextScenarios(Now).Single(x => x.Name == "coalesced").Model;
        Assert.Equal(EventKind.CiPassed, model.Events[^1].Kind);  // the latest is not the lead
        var c = Content(model);
        Assert.Equal("Mentioned", c.State);
        Assert.Equal("@dana can you OK the migration? It runs on live data tonight.", c.Quote);
        Assert.Equal("jordan mentioned you in a comment", c.Context);
        Assert.Equal(["CI passed", "riley pushed 4e1d0aa"], c.Others);
        Assert.Equal("jordan · 2 min", c.Who);
        Assert.Equal("3 updates", c.StateDetail);
    }

    /// <summary>Urgent rows start (and stay) open: a fix, an offer to answer, a message. The rest wait for a click.</summary>
    [Fact]
    public void Test_urgentStartsExpanded()
    {
        var group = Fixtures.SampleGroup(Now);  // review, fix, direct, ready, update (Run offer), comments
        group.Rows = group.Rows.Insert(0, Fixtures.Sample(PopupCase.Note, Now, "note:x"));
        Assert.Equal([true, false, true, false, false, true, false], Content(group).Rows.Select(x => x.Urgent));
        var row = Content(group).Rows[1];
        Assert.Equal("Close", row.Close?.Title);  // every row can be dropped
        Assert.True(row.Actions.Any(x => x is { Title: "Snooze", Menu: not null }) && row.Actions.Any(x => x.Title == "Dismiss"), "the item's own actions");
    }

    /// <summary>
    /// A run started or failed on an item: its pop-up shows the run line instead of its buttons and opens to show it; a group row starts open and a failed row keeps
    /// the group up; a running line ends only if no newer line replaced it.
    /// </summary>
    [Fact]
    public void Test_runLine()
    {
        var model = Fixtures.Sample(PopupCase.Comments, Now);
        model.Actions = [Handle];
        Assert.Null(Content(model).Progress);
        var starting = new RunLine(RunLine.Phases.Starting, "Starting Handle with Agent…");
        NotificationPanels.Apply(starting, model);
        Assert.Equal(starting, Content(model).Progress);
        Assert.True(model.Pinned, "a Capsule or Island opens to show it");

        var running = new RunLine(RunLine.Phases.Running, "Agent running · Handle with Agent in Windows Terminal");
        Assert.True(NotificationPanels.DismissesRun(running, running));
        Assert.False(NotificationPanels.DismissesRun(running, null), "a failure cleared it: stays");
        Assert.False(NotificationPanels.DismissesRun(running, new RunLine(RunLine.Phases.Running, running.Text)), "a newer run");

        var group = Fixtures.SampleGroup(Now, 3);
        group.Alert = false;
        foreach (var one in group.Rows) (one.Alert, one.Actions) = (false, []);
        var row = group.Rows[2];
        Assert.False(NotificationPanels.IsUrgent(row), "a plain row starts closed");
        Assert.True(NotificationPanels.Apply(new(RunLine.Phases.Running, "Agent running"), row));
        Assert.True(NotificationPanels.IsUrgent(row), "its group row starts open");
        Assert.Equal([false, false, true], Content(group).Rows.Select(x => x.Progress is not null));  // only that item's row
        Assert.False(NotificationPanels.StaysUp(group), "running: the hide timer may still take it");
        NotificationPanels.Apply(new(RunLine.Phases.Failed, "no terminal · Couldn't start Handle with Agent"), row);
        Assert.True(NotificationPanels.StaysUp(group), "a failure stays until closed");

        // An offer to answer keeps its Run button: a started run doesn't replace it, a failure does.
        var offer = Fixtures.Sample(PopupCase.Update, Now);
        Assert.True(NotificationPanels.HasOffer(offer));
        Assert.False(NotificationPanels.Apply(new(RunLine.Phases.Running, "Agent running"), offer));
        Assert.Null(offer.Run);
        Assert.True(NotificationPanels.Apply(new(RunLine.Phases.Failed, "no terminal"), offer));

        // A click on the Run button answers the offer: it leaves the model, so the run's line can show.
        var panels = new FakePanels();
        var asked = Fixtures.Sample(PopupCase.Update, Now);
        panels.Show(new(asked.Pr, asked.Events, true, null, 8, asked.Actions));
        var shown = panels.Current!;
        var run = panels.Content(shown).Primary;
        Assert.StartsWith("Run ", run?.Title, StringComparison.Ordinal);
        run!.Run!.Run();
        Assert.False(NotificationPanels.HasOffer(shown), "the clicked offer is gone");
    }

    /// <summary>The hide timer leaves alerts, pinned pop-ups and a group with an alert or an offer row; a group of banners hides.</summary>
    [Fact]
    public void Test_staysUp()
    {
        var group = Fixtures.SampleGroup(Now);
        group.Alert = false;
        foreach (var one in group.Rows) one.Alert = false;
        Assert.True(NotificationPanels.StaysUp(group), "the update row offers Run Deploy Preview");
        group.Rows = group.Rows.RemoveAll(x => x.Actions.Count > 0);
        Assert.False(NotificationPanels.StaysUp(group), "banners only");
        group.Rows[0].Alert = true;
        Assert.True(NotificationPanels.StaysUp(group));
        var offer = Fixtures.Sample(PopupCase.Update, Now);
        offer.Alert = false;
        Assert.False(NotificationPanels.StaysUp(offer), "a single one relies on its pin");
        offer.Pinned = true;
        Assert.True(NotificationPanels.StaysUp(offer));
        Assert.Equal([AlertStyle.Hairline, AlertStyle.Capsule, AlertStyle.Island], AlertStyle.PerCase);
    }

    /// <summary>Every sample really is its case, so Preview and the pictures show what they say.</summary>
    [Fact]
    public void Test_samplesMatchTheirCase()
    {
        foreach (var one in RawValue.All<PopupCase>().Where(x => x != PopupCase.Note))
        {
            var model = Fixtures.Sample(one, Now);
            Assert.Equal(one, Notify.CaseOf(model.Events, model.Pr));
        }
    }

    /// <summary>A pop-up about news is titled by its event. (Swift: `ScreenshotRenderTests.test_updatePopupIsTitledByItsEvent`.)</summary>
    [Fact]
    public void Test_updatePopupIsTitledByItsEvent()
    {
        var pr = Fixtures.SampleStore(at: Now).Tracked.Prs["PR_7"];
        var c = Content(new(pr, [new("m", pr.Id, EventKind.Merged, "alice", Now, "", null, false)], false, null));
        Assert.Equal(("Merged", "alice merged it", "Nothing to do"), (c.State, c.Quote, c.Next));
    }
}

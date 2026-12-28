using static PullPing.TestSupport;

namespace PullPing.Tests;

// Scenario prompts (`Scenario`) and Handle with Agent's menu (`HandlerMenuModel`).
public sealed class ScenarioTests
{
    private PREvent MakeEvent(EventKind kind, string summary = "") => new PREvent(Id: $"E-{kind.Raw()}", PrID: "P", Kind: kind, Actor: "alice", At: T0, Summary: summary, Url: null, IsOwn: false);

    private TrackedPR Pr(ValueSet<Role> roles, Func<TrackedPR, TrackedPR>? change = null)
    {
        var p = new TrackedPR(Id: "P", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        p = p with { Roles = roles };
        p = p with { AuthorLogin = roles.Contains(Role.Author) ? Me : "bob" };
        p = p with { HeadOID = "h2" };
        p = change?.Invoke(p) ?? p;
        return p;
    }

    // Every row of the taxonomy: each `NeedReason` maps to one scenario, only a Remind Me reminder to `general`.
    [Fact]
    public void TestEveryReasonMapsToItsScenario()
    {
        (NeedReason? Reason, Scenario Scenario)[] expected = [(NeedReason.ToReview, Scenario.Review), (NeedReason.TeamToReview, Scenario.Review), (NeedReason.ReReview, Scenario.ReReview), (NeedReason.ChangesRequested, Scenario.ChangesRequested), (NeedReason.NewComments, Scenario.Comments), (NeedReason.Mentioned, Scenario.Comments), (NeedReason.CiFailed, Scenario.CiFailed), (NeedReason.Conflicts, Scenario.Conflicts), (NeedReason.ReadyToMerge, Scenario.ReadyToMerge), (NeedReason.Assigned, Scenario.Assigned), (NeedReason.ToTriage, Scenario.IssueTriage), (NeedReason.Reminder, Scenario.General), (NeedReason.WaitingReply, Scenario.General), (NeedReason.Update, Scenario.General), (null, Scenario.General)];
        Assert.Equal(RawValue.All<NeedReason>().ToValueSet(), expected.Select(x => x.Reason).OfType<NeedReason>().ToValueSet());
        foreach (var (reason, scenario) in expected)
        {
            Assert.Equal(scenario, Scenario.Of(reason));
        }
        Assert.Equal(RawValue.All<Scenario>().Count, RawValue.All<Scenario>().Select(x => x.Label).ToValueSet().Count);
        Assert.True(RawValue.All<Scenario>().All(x => x.BuiltIn.Any() && Text.Count(x.BuiltIn) <= ScenarioText.MaxTaskLength));
    }

    [Fact]
    public void TestDerive()
    {
        var mine = Pr([Role.Author], x => x with { ReviewDecision = "CHANGES_REQUESTED", Ci = CIState.Failure });
        // The event handed over beats the pull request's state.
        Assert.Equal(Scenario.Comments, Scenario.Derive(events: [MakeEvent(EventKind.Mentioned)], pr: mine));
        // Several events: the highest priority (CI failed outranks a new comment).
        Assert.Equal(Scenario.CiFailed, Scenario.Derive(events: [MakeEvent(EventKind.Comment), MakeEvent(EventKind.CiFailed)], pr: mine));
        Assert.Equal(Scenario.ChangesRequested, Scenario.Derive(events: [MakeEvent(EventKind.ReviewChangesRequested), MakeEvent(EventKind.Comment)], pr: mine));
        // No event (a menu, pullping run): what the pull request needs now.
        Assert.Equal(Scenario.Of(Attention.NeedReasonOf(mine)), Scenario.Derive(events: [], pr: mine));
        Assert.NotEqual(Scenario.General, Scenario.Derive(events: [], pr: mine));
        // An update on my own pull request asks nothing: the task is still what the pull request needs, as before 0.15.0.
        foreach (var kind in new[] { EventKind.CiPassed, EventKind.NewCommits, EventKind.Reopened, EventKind.ReviewDismissed, EventKind.Labeled })
        {
            Assert.Equal(Scenario.ChangesRequested, Scenario.Derive(events: [MakeEvent(kind)], pr: mine));
        }
        // Events that ask nothing fall back to the state; nothing at all is general.
        Assert.Equal(Scenario.General, Scenario.Derive(events: [MakeEvent(EventKind.Labeled)], pr: Pr([Role.Reviewer])));
        Assert.Equal(Scenario.Review, Scenario.Derive(events: [MakeEvent(EventKind.ReviewRequested)], pr: Pr([Role.ReviewRequested])));
        Assert.Equal(Scenario.Review, Scenario.Derive(events: [MakeEvent(EventKind.ReviewRequested, summary: "via team core")], pr: Pr([Role.TeamReviewRequested])));
    }

    // A new issue in a repository I watch: its event, or an item still to triage, picks the New issue task.
    [Fact]
    public void TestIssueTriage()
    {
        var watched = Pr([], x => x with { IsIssue = true, Watched = true, Events = [this.MakeEvent(EventKind.IssueOpened)] });
        Assert.Equal(Scenario.IssueTriage, Scenario.Derive(events: [MakeEvent(EventKind.IssueOpened)], pr: watched));
        Assert.Equal(Scenario.IssueTriage, Scenario.Derive(events: [], pr: watched));
        Assert.Equal("New issue", Scenario.IssueTriage.Label);
        Assert.Contains("Do not comment, label, assign or close anything on GitHub: draft the reply and wait for my OK.", Scenario.IssueTriage.BuiltIn);
        Assert.Contains("`gh issue view {pr_number} --repo {repo} --comments`", Scenario.IssueTriage.BuiltIn);
    }

    [Fact]
    public void TestTaskTextOverrides()
    {
        var file = new AutomationFile();
        Assert.Equal(Scenario.Review.BuiltIn, file.TaskText(Scenario.Review));
        file.ScenarioPrompts = ValueMap.Of<string, string>(("review", "Mine"), ("ciFailed", "  \n"));
        Assert.Equal("Mine", file.TaskText(Scenario.Review));
        Assert.Equal(Scenario.CiFailed.BuiltIn, file.TaskText(Scenario.CiFailed));  // blank = built-in
    }

    // The default console can open without taking focus. Windows Terminal is the second target.
    private readonly LaunchTarget main = new LaunchTarget(Id: "main", Name: "Main", Launcher: Launcher.Console);
    private readonly LaunchTarget terminal = new LaunchTarget(Id: "terminal", Name: "Windows Terminal", Launcher: Launcher.WindowsTerminal);
    private static IEnumerable<string> Titles(ValueList<HandlerMenuSection> sections) =>
        sections.Select(section => (section.Title is { } title ? $"[{title}] " : "") + string.Join(" | ", section.Items.Select(item => item.Title)));

    [Fact]
    public void TestMenuWithALinkedSession()
    {
        var two = HandlerMenuModel.Sections(targets: [main, terminal], linked: "1a2b3c4d", earlier: null);
        Assert.Equal(["[Main] Resume Session (1a2b…) | Resume Without Prompt | New Session", "[Windows Terminal] Resume Session | Resume Without Prompt | New Session", "[Open Without Showing] Resume Session | New Session"], Titles(two));
        // Open Without Showing: the default target's choices again, nothing else differs.
        Assert.Equal([new HandlerChoice.Resume(Target: "main", Prompt: true), new HandlerChoice.New(Target: "main")], two[2].Items.Select(x => x.Choice));
        Assert.Equal([OpenFocus.Show, OpenFocus.Show, OpenFocus.Show, OpenFocus.Show, OpenFocus.Show, OpenFocus.Show, OpenFocus.Keep, OpenFocus.Keep], two.SelectMany(x => x.Items).Select(x => x.Focus));
        Assert.Equal([new HandlerChoice.Resume(Target: "terminal", Prompt: true), new HandlerChoice.Resume(Target: "terminal", Prompt: false), new HandlerChoice.New(Target: "terminal")], two[1].Items.Select(x => x.Choice));
        var one = HandlerMenuModel.Sections(targets: [main], linked: "1a2b3c4d", earlier: null);
        Assert.Equal(["Resume Session (1a2b…) | Resume Without Prompt | New Session", "[Open Without Showing] Resume Session | New Session"], Titles(one));
        // A custom command default can't open without showing: no section.
        var custom = new LaunchTarget(Id: "custom", Name: "Custom", Launcher: Launcher.Custom, CustomCommand: "x {script}");
        Assert.Equal(2, Titles(HandlerMenuModel.Sections(targets: [custom, main], linked: "1a2b3c4d", earlier: null)).Count());
    }

    [Fact]
    public void TestMenuWithoutASession()
    {
        Assert.Equal(["Handle in Main | Handle in Windows Terminal", "[Open Without Showing] Handle with Agent", "Find Earlier Session…"], Titles(HandlerMenuModel.Sections(targets: [main, terminal], linked: null, earlier: null)));
        var one = HandlerMenuModel.Sections(targets: [main], linked: null, earlier: null);
        Assert.Equal(["Handle with Agent", "[Open Without Showing] Handle with Agent", "Find Earlier Session…"], Titles(one));
        Assert.Equal([new HandlerChoice.Handle(Target: "main"), new HandlerChoice.Handle(Target: "main"), new HandlerChoice.FindEarlier()], one.SelectMany(x => x.Items).Select(x => x.Choice));
        // A found, unlinked session: Resume Earlier per target, no Resume Without Prompt (nothing linked yet).
        Assert.Equal(["[Main] Resume Earlier Session (9f8e…, 2 hr. ago) | New Session", "[Windows Terminal] Resume Earlier Session (9f8e…, 2 hr. ago) | New Session", "[Open Without Showing] Resume Earlier Session (9f8e…, 2 hr. ago) | New Session", "Find Earlier Session…"], Titles(HandlerMenuModel.Sections(targets: [main, terminal], linked: null, earlier: "9f8e…, 2 hr. ago")));
        // One that only mentions the item: New Session first, then that one by its name.
        Assert.Equal(["New Session | Resume “Widget cache” (9f8e…, 2 hr. ago)", "[Open Without Showing] New Session | Resume “Widget cache” (9f8e…, 2 hr. ago)", "Find Earlier Session…"], Titles(HandlerMenuModel.Sections(targets: [main], linked: null, earlier: "“Widget cache” (9f8e…, 2 hr. ago)", weak: true)));
    }

    // The defaults tell a new session to look for an earlier one and hand off: not after a click on New Session.
    [Fact]
    public void TestPromptForAClickOnNewSession()
    {
        foreach (var prompt in new[] { Automation.DefaultHandlerPrompt, Automation.HandlerPrompt14, Automation.HandlerPrompt07, Automation.LegacyHandlerPrompt })
        {
            Assert.Contains("session resume", prompt);
            var fresh = Automation.PromptForNewSession(prompt);
            Assert.False(fresh.Contains("session find") || fresh.Contains("session resume"), fresh);
            Assert.Equal(prompt.Split("\n", StringSplitOptions.RemoveEmptyEntries).Length - 1, fresh.Split("\n", StringSplitOptions.RemoveEmptyEntries).Length);
        }
        Assert.Equal("Look at {pr_url}.\n{task}", Automation.PromptForNewSession("Look at {pr_url}.\n{task}"));
        Assert.StartsWith("I chose a new session for this: do not look", Automation.PromptForNewSession("Try `pullping session resume --pr {pr_url}` first. {task}"));
    }
}

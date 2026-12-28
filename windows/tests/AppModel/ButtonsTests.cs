using static PullPing.Tests.RunWorld;

namespace PullPing.Tests;

/// <summary>
/// The buttons that open without showing (Swift: `ButtonsQATests`). Left out: the guide page of the Mac app and its change log (there is no guide window here), and
/// what the skill says, which `PluginTests` compare with the Mac's.
/// </summary>
public sealed class ButtonsTests
{
    private const string PrID = RunWorld.PrID;

    [Fact]
    public void U01EyeButtonFollowsOnlyTheFirstRunButtonAndRunsItsKeepTwin() => On(world =>
    {
        var ran = new List<string>();
        PanelAction Action(string title, bool quiet) => new(Guid.NewGuid(), title, new($"{title}.run", () => ran.Add($"{title}.run"))) { Quiet = quiet ? new($"{title}.quiet", () => ran.Add($"{title}.quiet")) : null };
        var chevron = new PanelAction(Automation.HandlerMenuActionID, "More agent options", new("none", () => { })) { Menu = new("menu", () => []) };
        var pr = world.MakeStore().Pr();
        ValueList<NotificationAction> Buttons(params ValueList<PanelAction> actions)
        {
            var content = NotificationText.Content(new(pr, [pr.Events[^1]], true, "@dana", actions), PanelCommands.None with { Run = (_, _, act) => act.Run() }, world.Clock.Now);
            return [content.Primary!, .. content.Actions];  // the row as drawn: the agent's button leads
        }
        ValueList<ValueList<NotificationAction>> built =
            [Buttons(Action("A", true), Action("B", true), chevron), Buttons(Action("A", false), Action("B", true)), Buttons(Action("A", true))];
        var eyes = built.Select(x => x.Where(y => y.Title.EndsWith(" Without Showing", StringComparison.Ordinal)).ToList()).ToList();
        Assert.Equal([1, 0, 1], eyes.Select(x => x.Count));
        Assert.Equal("A Without Showing", eyes[0][0].Title);
        Assert.Equal(built[0].FindIndex(x => x.Title == "A") + 1, built[0].IndexOf(eyes[0][0]));  // right after A
        eyes[0][0].Run!.Run();
        Assert.Equal(["A.quiet"], ran);
        return Task.CompletedTask;
    });

    [Fact]
    public void U02EveryOpenWithoutShowingMenuItemKeepsAndTheSameItemAboveShows() => On(async world =>
    {
        var store = world.MakeStore(targets: [StoreFixture.Target("console", Launcher.Console), StoreFixture.Target("second", Launcher.Console)], handler: true);
        store.MutateAutomationFile(x => x.SetLink(world.Link(store)));
        var sections = store.HandlerSections(store.Pr());
        Assert.NotEmpty(sections.First(x => x.Title == OpenFocus.Keep.Title).Items);
        foreach (var section in sections)
            foreach (var item in section.Items)
            {
                // Two clicks in one second on one session are one delivery, and a click while a run goes on starts nothing.
                world.Pass(1);
                store.MutateAutomationFile(x => x.Deliveries = []);
                store.ClickedRuns = [];
                var plan = Assert.Single(await world.Capture(store, () => store.Perform(item.Choice, PrID, null, focus: item.Focus)));
                await Until(() => store.Launching.Count == 0);
                var keep = section.Title == OpenFocus.Keep.Title;
                Assert.True(plan.Focus == (keep ? OpenFocus.Keep : OpenFocus.Show), $"{section.Title} / {item.Title}");
            }
        Assert.Empty(world.Failures);
    });

    [Fact]
    public void U03RunAutomationKeepSectionListsOnlyRulesThatOpenASupportedSession() => On(world =>
    {
        ValueList<Automation> rules =
            [world.Rule("Console rule"), world.Rule("Second rule", "second"), world.Rule("Background rule", null) with { Background = BackgroundAction.Review }, world.Rule("Custom rule", "custom"), world.Rule("Tabs rule", "tabs")];
        var store = world.MakeStore(
            targets: [StoreFixture.Target("console", Launcher.Console), StoreFixture.Target("second", Launcher.Console), StoreFixture.Target("custom", Launcher.Custom), StoreFixture.Target("tabs", Launcher.WindowsTerminal)],
            configure: x => x.Automations = rules);
        var applicable = store.AutomationsFor(store.Pr());
        Assert.Equal(rules.Select(x => x.Name), applicable.Select(x => x.Name));
        Assert.Equal(["Console rule", "Second rule"], store.Keepable(applicable).Select(x => x.Name));
        return Task.CompletedTask;
    });

    /// <summary>The focus commands of the guide that agents read work as written.</summary>
    [Fact]
    public void C04GuideFocusCommandsWorkAsWritten()
    {
        using var folder = new TestFolder();
        var store = new AutomationStore(folder["automations.json"]);
        CliResult Cli(params string[] args) => AutomationCLI.Run(args, store, folder.Env(("PWD", folder.Path)), DateTimeOffset.UtcNow);
        var guide = Cli("setup", "guide").Output;
        var commands = guide.Split('\n').Select(x => x.Trim()).Where(x => x.StartsWith("pullping automations focus", StringComparison.Ordinal))
            .Select(x => x.Split('#')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..]).ToList();
        Assert.Equal(["keep", "show"], commands.Select(x => x[^1]));
        Assert.Contains("`pullping automations focus` prints the choice", guide);
        Assert.Contains("--focus", guide);
        foreach (var args in commands) Assert.Equal((0, ""), (Cli(args).Status, Cli(args).Error));
        Assert.StartsWith("Automatic runs: ", Cli("automations", "focus").Output);
    }
}

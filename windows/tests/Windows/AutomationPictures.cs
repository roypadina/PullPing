using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PadinaDesign;
using PullPing.App;

namespace PullPing.Tests;

public sealed class AutomationPictures
{
    private const int PageWidth = 940, PageHeight = 660;
    private static readonly DateTimeOffset Now = new(2031, 4, 12, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task Automations()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            WpfHost.Save("automations-default", () => Page(Sample(empty: true), SettingsPages.Automations), PageWidth, 0);
            WpfHost.Save("automations-populated", () =>
            {
                var page = Page(Sample(), SettingsPages.Automations);
                AfterLoad(page, () => Click(page, "Show scenario prompts"));
                return page;
            }, PageWidth, 0);
            WpfHost.Save("automations-off", () =>
            {
                var store = Sample();
                store.SetAutomationsEnabled(false);
                return Page(store, SettingsPages.Automations);
            }, PageWidth, PageHeight);
        });
    }

    [Fact]
    public async Task Sheets()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            WpfHost.Save("open-with-add", () =>
            {
                var store = Sample();
                return OpenWithSheet.Make(store, AutomationsText.NewTarget(store.AutomationFile, store.Terminals), () => { });
            }, OpenWithSheet.Width, 0);
            WpfHost.Save("open-with-edit-custom", () =>
            {
                var store = Sample();
                return OpenWithSheet.Make(store, store.AutomationFile.Targets.Last(), () => { });
            }, OpenWithSheet.Width, 0);
            WpfHost.Save("open-with-remove", () =>
            {
                var target = Sample().AutomationFile.Targets.Last();
                return Removal(AutomationsText.RemoveTargetTitle(target), AutomationsText.RemoveTargetText(1));
            }, 420, 0);
            WpfHost.Save("prompt-scenario", () => PromptSheet.Make(Sample(), Scenario.General, null, () => { }), PromptSheet.Width, PromptSheet.Height);
            WpfHost.Save("prompt-note", () => PromptSheet.Make(Sample(), null, AutomationFile.PromptNotes[0], () => { }), PromptSheet.Width, PromptSheet.Height);
        });
    }

    [Fact]
    public async Task Rules()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            WpfHost.Save("rules-handler", () => Page(Sample(empty: true), SettingsPages.Rules), PageWidth, PageHeight);
            WpfHost.Save("rules-ask", () => Page(Sample(), SettingsPages.Rules), PageWidth, PageHeight);
            WpfHost.Save("rules-automatic", () =>
            {
                var store = Sample();
                store.Editing.Selected = store.Rules[1].Id;
                var page = Page(store, SettingsPages.Rules);
                AfterLoad(page, () =>
                {
                    var pane = LiveFocus.Descendants(page).OfType<PDPane>().Single();
                    var mode = LiveFocus.Descendants(pane).OfType<PDGroup>().Single(x => x.Tag is "Mode");
                    pane.ScrollToVerticalOffset(mode.TransformToAncestor((Visual)pane.Content).Transform(new Point()).Y - 4);
                });
                return page;
            }, PageWidth, PageHeight);
            WpfHost.Save("rules-new", () =>
            {
                var store = Sample();
                store.Editing.Add();
                return Page(store, SettingsPages.Rules);
            }, PageWidth, PageHeight);
            WpfHost.Save("rules-conflict", () =>
            {
                var store = Sample();
                var rule = store.Rules[0];
                var draft = new RuleDraft(rule);
                store.Editing.Edit(draft with { Rule = rule with { Name = "Investigate failed checks" } });
                store.SaveAutomation(rule with { Name = "Fix checks on pushes" });
                var page = Page(store, SettingsPages.Rules);
                AfterLoad(page, () => Click(page, "Save"));
                return page;
            }, PageWidth, PageHeight);
            WpfHost.Save("rules-remove", () => Removal(RuleText.RemoveTitle(Sample().Rules[0]), RuleText.RemoveText), 420, 0);
            WpfHost.Save("rules-many", () =>
            {
                var store = Sample();
                store.MutateAutomationFile(file => file.Automations = file.Automations.AddRange(Enumerable.Range(1, 100)
                    .Select(i => new Automation($"Watch review {i}", [EventKind.ReviewRequested], Automation.DefaultDirectory, createdAt: Now))));
                var page = Page(store, SettingsPages.Rules);
                AfterLoad(page, () =>
                {
                    var list = LiveFocus.Descendants(page).OfType<SettingsRows<Guid, RuleRow>>().Single();
                    Assert.True(list.Items.Count > 100);
                    Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1));
                });
                return page;
            }, PageWidth, PageHeight);
            WpfHost.Save("rules-off", () =>
            {
                var store = Sample();
                store.SetAutomationsEnabled(false);
                return Page(store, SettingsPages.Rules);
            }, PageWidth, PageHeight);
        });
    }

    [Fact]
    public async Task DraftKeepsTheTextBoxWhileTypingAndSurvivesReopeningSettings()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var store = Sample();
            var settings = Page(store, SettingsPages.Rules);
            var root = new Border { Child = settings };
            using var source = new HwndSource(new HwndSourceParameters("Rules")
            {
                Width = PageWidth, Height = PageHeight, WindowStyle = unchecked((int)0x80000000),
                PositionX = -32000, PositionY = -32000,
            }) { RootVisual = root };
            await Idle();
            var name = NameField();
            name.Text = "Investigate failed checks";
            name.CaretIndex = 11;
            await Idle();
            Assert.Same(name, NameField());
            Assert.Equal(11, name.CaretIndex);

            settings.Go(SettingsPages.Automations);
            settings.Go(SettingsPages.Rules);
            await Idle();
            Assert.Equal("Investigate failed checks", NameField().Text);
            root.Child = Page(store, SettingsPages.Rules);
            await Idle();
            Assert.Equal("Investigate failed checks", NameField().Text);
            Assert.Equal("Fix failing CI", store.Rules[0].Name);

            TextBox NameField() => LiveFocus.Descendants(root).OfType<TextBox>().Single(x => AutomationProperties.GetName(x) == "Name");
            async Task Idle() => await root.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        });
    }

    private static Store Sample(bool empty = false)
    {
        var store = Fixtures.SampleStore(at: Now);
        store.MutateAutomationFile(file =>
        {
            file.Enabled = true;
            file.RepoFolders = file.RepoFolders with { Roots = empty ? [] : ["~/Code", "~/Code/כלים"] };
            if (empty) return;
            var pr = store.Prs.First(x => x.IsPullRequest);
            var ask = new Automation("Fix failing CI", [EventKind.CiFailed], Automation.DefaultDirectory, createdAt: Now)
            {
                Scope = AutomationScope.Mine
            };
            var auto = new Automation("Answer review feedback · תיקון משוב על בקשת משיכה", [EventKind.ReviewChangesRequested, EventKind.ReviewCommented],
                Automation.DefaultDirectory, createdAt: Now)
            {
                Mode = RunMode.Auto, DelayMinutes = 20, Source = "cli"
            };
            var background = new Automation("Triage assigned issues", [EventKind.Assigned], Automation.DefaultDirectory, createdAt: Now)
            {
                Background = BackgroundAction.Triage, Mode = RunMode.Auto, AppliesTo = [AutomationTarget.Issues]
            };
            var hook = new Automation("Review hook", [EventKind.ReviewApproved], Automation.DefaultDirectory, createdAt: Now)
            {
                Pr = pr.Ref, Mode = RunMode.Auto, SessionID = "1a2b3c4d", Source = "cli"
            };
            file.Automations = [ask, auto, background, hook];
            file.Targets = [LaunchTarget.BuiltIn, new("custom", "Project terminal", Launcher.Custom, "wt.exe {script}")];
            file.Background = file.Background with { Enabled = true };
            file.RepoFolders = file.RepoFolders with { Overrides = file.RepoFolders.Overrides.SetItem("octo-org/widgets", "~/Code/widgets") };
            file.Sessions = [new(pr.Ref, AgentKind.Claude, "1a2b3c4d", "~/Code/widgets", Now.AddHours(-2), "cli", "")];
            file.Runs =
            [
                new(ask.Id, pr.Id, "sample1", Now.AddMinutes(-15), true, "Default terminal", ask.Name),
                new(auto.Id, pr.Id, "sample2", Now.AddMinutes(-3), false, "Working directory does not exist: ~/Code/widgets", auto.Name)
            ];
            file.ScenarioPrompts = file.ScenarioPrompts.SetItem(Scenario.General.Raw(), "Explain what changed in {pr_url}, then wait for my OK.");
        });
        return store;
    }

    private static PDSettings Page(Store store, string open)
    {
        var owner = new Window();
        var pages = SettingsPages.All.Select(page => new PDPage(page.Title, AppIcons.Of(page.Glyph), () => page.Title switch
        {
            SettingsPages.Automations => AutomationsPage.Make(store, owner),
            SettingsPages.Rules => RulesPage.Make(store, owner),
            _ => new Border(),
        })).ToArray();
        return new PDSettings(pages, open);
    }

    private static void AfterLoad(FrameworkElement page, Action action) => page.Loaded += (_, _) =>
        page.Dispatcher.BeginInvoke(DispatcherPriority.Background, action);

    private static void Click(FrameworkElement root, string name) => LiveFocus.Descendants(root).OfType<PDButton>()
        .Single(x => AutomationProperties.GetName(x) == name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static PDSetupSheet Removal(string title, string text) => new(title, text, null,
        [new PDButton("Cancel", () => { }, "Close and change nothing (Esc)").Cancel().Default(),
            new PDButton("Remove", () => { }, text, PDButtonKind.Danger)]);
}

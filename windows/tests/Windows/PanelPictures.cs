using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PadinaDesign;
using PullPing.App;

namespace PullPing.Tests;

public sealed class PanelPictures
{
    private static readonly DateTimeOffset Now = new(2026, 4, 3, 16, 35, 0, TimeSpan.Zero);

    [Fact]
    public async Task InboxAndRows()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            Save("panel-needs-me", () => new StatusPanelView(Personal()));
            Save("panel-details", () => new StatusPanelView(Personal(), initiallyOpen: ["PR_9"]));
            Save("panel-drafts", () =>
            {
                var store = Personal();
                store.PanelFilter = Filter.MyPRs;
                return new StatusPanelView(store, offset: 500);
            });
            Save("panel-slim-accounts", () => new StatusPanelView(Fixtures.SampleStore(at: Now), offset: 170));
            Save("panel-scrolled", () =>
            {
                var store = Fixtures.LongStore(at: Now);
                var example = store.Tracked.Prs["PR_9"];
                store.SetTracked(state =>
                {
                    for (var i = 0; i < 90; i++)
                    {
                        var id = $"PR_PAGE_{i}";
                        state.Prs = state.Prs.SetItem(id, example with
                        {
                            Id = id,
                            Number = 300 + i,
                            Events = example.Events.Select(e => e with { Id = $"{e.Id}-{i}", PrID = id }).ToValueList()
                        });
                    }
                });
                return new StatusPanelView(store, offset: 170);
            });
            Save("panel-long-names", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                store.Accounts = [Fixtures.Personal with { Label = "Personal account for the northern coastal research project" },
                    Fixtures.Work with { Label = "קבוצת עבודה לפרויקט המחקר לאורך החוף הצפוני" }];
                store.SetTracked(state =>
                {
                    var first = PanelList.Rows(store).First().Rows[0].Id;
                    state.Prs = state.Prs.SetItem(first, state.Prs[first] with
                    {
                        Title = "שיפור התצוגה של קבצים מצורפים בהודעות ארוכות עם שמות תיקיות בעברית ובאנגלית"
                    });
                });
                return new StatusPanelView(store) { LayoutTransform = new ScaleTransform(1.25, 1.25) };
            });
        });
    }

    [Fact]
    public async Task FiltersAndScopes()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            (Filter Filter, string State)[] filters =
            [
                (Filter.MyPRs, "mine"), (Filter.Reviews, "reviews"), (Filter.Issues, "issues"),
                (Filter.Discussions, "discussions"), (Filter.Watching, "watching"),
                (Filter.Closed, "closed"), (Filter.MutedHidden, "muted")
            ];
            foreach (var (filter, state) in filters)
                Save($"panel-{state}", () =>
                {
                    var store = Fixtures.SampleStore(at: Now);
                    store.PanelFilter = filter;
                    return new StatusPanelView(store);
                });
            Save("panel-per-account", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                store.Settings = store.Settings with { InboxLayout = InboxLayout.PerAccount };
                store.PanelAccount = new Scope(Fixtures.Work.Id).Key;
                return new StatusPanelView(store);
            });
            Save("panel-repository", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                store.PanelRepoChoice = "octo-org/widgets";
                return new StatusPanelView(store);
            });
        });
    }

    [Fact]
    public async Task EmptyAndAccountErrors()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            Save("panel-no-accounts", () => new StatusPanelView(new Store(new StateStore(null), [], new AppSettings())));
            Save("panel-first-load", () => new StatusPanelView(FirstLoad()));
            Save("panel-first-load-error", () =>
            {
                var store = FirstLoad();
                store.Statuses = store.Statuses.SetItem(Fixtures.Personal.Id, AccountStatus.BadToken);
                return new StatusPanelView(store);
            });
            Save("panel-stale", () =>
            {
                var store = WaitingOnly();
                store.Offline = true;
                return new StatusPanelView(store);
            });
            Save("panel-clear", () => new StatusPanelView(WaitingOnly()));
            Save("panel-empty-filter", () =>
            {
                var store = WaitingOnly();
                store.PanelFilter = Filter.Discussions;
                return new StatusPanelView(store);
            });
            Save("panel-empty-repository", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                store.PanelFilter = Filter.Discussions;
                store.PanelRepoChoice = "octo-org/gadgets";
                return new StatusPanelView(store);
            });
            Save("panel-account-error", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                store.Statuses = store.Statuses.SetItem(Fixtures.Work.Id, AccountStatus.BadToken);
                return new StatusPanelView(store);
            });
        });
    }

    [Fact]
    public async Task AgentStates()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            Save("panel-agent", () =>
            {
                var store = Personal();
                var review = store.Tracked.Prs["PR_9"];
                var linked = store.Tracked.Prs["PR_2"];
                var rule = new Automation("Review", [EventKind.NewCommits], "", "Review this pull request")
                    { Mode = RunMode.Auto, DelayMinutes = 10 };
                store.MutateAutomationFile(file =>
                {
                    file.Enabled = true;
                    file.Handler = file.Handler with { Enabled = true };
                    file.Automations = [rule];
                    file.QueuedRuns = [new(rule.Id, review.Events[^1], Until: Now.Plus(600), Delay: new(Now, rule.Name, review.Ref))];
                    file.Sessions = [new(linked.Ref, AgentKind.Claude, "linked-session", @"C:\Work\widgets", Now, "ui", "")];
                });
                return new StatusPanelView(store, initiallyOpen: [review.Id]);
            });
            Save("panel-agent-progress", () =>
            {
                var store = Personal();
                store.MutateAutomationFile(file =>
                {
                    file.Enabled = true;
                    file.Handler = file.Handler with { Enabled = true };
                });
                var run = new ClickedRun("Claude", "Windows Terminal", Launcher.WindowsTerminal, Automation.HandlerID, null, "", AgentKind.Claude, null, Now);
                store.ClickedRuns = store.ClickedRuns.SetItem("PR_9", run.RunsAt(Now))
                    .SetItem("PR_2", run)
                    .SetItem("PR_1", run with { Phase = new ClickedRun.Phases.Finished(Now.Plus(-60)) });
                return new StatusPanelView(store);
            });
        });
    }

    [Fact]
    public async Task DismissUndo()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() => Save("panel-undo", () =>
            {
                var store = Personal();
                store.SetDismissed(["PR_2"], true);
                return new StatusPanelView(store);
            }));
    }

    [Fact]
    public async Task TrayAndRowMenus()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            WpfHost.Save("tray-menu", () => MenuPreview(PanelMenu.Tray(Fixtures.SampleStore(at: Now))), 350, 490);
            WpfHost.Save("tray-paused", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                store.Settings = store.Settings with { PausedUntil = Now.Plus(3600) };
                return MenuPreview(PanelMenu.Tray(store));
            }, 350, 520);
            WpfHost.Save("tray-pause-options", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                return MenuPreview(PanelMenu.Tray(store).First(entry => entry.Items is not null).Items!);
            }, 350, 230);
            WpfHost.Save("panel-selection-menu", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                return MenuPreview(Menus.Row(store, ["PR_2", "PR_9"]));
            }, 350, 370);
            WpfHost.Save("panel-row-menu", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                return MenuPreview(Menus.Row(store, ["PR_2"]));
            }, 350, 390);
            WpfHost.Save("panel-more", () =>
            {
                var store = Fixtures.SampleStore(at: Now);
                var scope = store.PanelScope;
                return MenuPreview(PullPing.Menus.Filters(FilterChip.Shown(store), store.SignalsIn(scope), store.PanelFilter,
                    store.ReposIn(scope), null, _ => { }, _ => { }));
            }, 350, 400);
        });
    }

    private static Store FirstLoad()
    {
        var store = Fixtures.SampleStore(at: Now);
        store.Accounts = [Fixtures.Personal];
        store.SetTracked(state => { state.Prs = []; state.LastPollAt = []; });
        store.Syncing = true;
        return store;
    }

    private static Store Personal()
    {
        var store = Fixtures.SampleStore(at: Now);
        store.PanelAccount = new Scope(Fixtures.Personal.Id).Key;
        return store;
    }

    private static Store WaitingOnly()
    {
        var store = Personal();
        store.SetTracked(state =>
        {
            var waiting = state.Prs["PR_10"];
            state.Prs = ValueMap<string, TrackedPR>.Empty.SetItem(waiting.Id, waiting);
        });
        return store;
    }

    private static FrameworkElement MenuPreview(ValueList<MenuEntry> entries)
    {
        // Popup HWNDs cannot be painted into WpfHost's bitmap. Give the same menu rows a surface for pictures.
        var menu = PanelMenu.Make(entries);
        var items = menu.Items.OfType<UIElement>().ToArray();
        menu.Items.Clear();
        return PD.Box(PD.V(0, items), PDColor.Surface, PDRadius.Quote, 0, 5, PDColor.Stroke)
            .Margin(8, 8, 8, 8);
    }

    private static void Save(string state, Func<FrameworkElement> page) =>
        WpfHost.Save(state, page, StatusPanelView.PanelWidth, StatusPanelView.PanelHeight);
}

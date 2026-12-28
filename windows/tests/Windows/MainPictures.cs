using System.Windows;
using System.Windows.Threading;
using PadinaDesign;
using PullPing.App;

namespace PullPing.Tests;

public sealed class MainPictures
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 14, 42, 0, TimeSpan.Zero);
    private static Store Sample() => Fixtures.SampleStore(at: Now);

    [Fact]
    public async Task MainWindowStates()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Sample();
            store.SelectedID = "PR_1";
            Save("main-unified", store);

            store.Settings = store.Settings with { InboxLayout = InboxLayout.PerAccount };
            store.SelectedIDs = [];
            Save("main-per-account", store);

            store.Settings = store.Settings with { InboxLayout = InboxLayout.Unified };
            store.SelectedIDs = ["PR_1", "PR_2", "PR_3"];
            Save("main-selection", store);

            store.SelectedIDs = [];
            store.Selection = new(Scope.All, Filter.MyPRs);
            Save("main-drafts", store);
            store.Selection = new(Scope.All, Filter.NeedsMe);
            store.RepoChoice = "octo-org/widgets";
            Save("main-repository", store, width: MainWindow.LeastWidth, height: MainWindow.LeastHeight);
            Save("main-search", store, query: "sync worker");

            store.RepoChoice = "";
            store.Offline = true;
            store.Statuses = store.Statuses.SetItem(Fixtures.Work.Id, AccountStatus.BadToken);
            Save("main-offline", store);

            var notice = new JustDismissed([store.Tracked.Prs["PR_1"]]);
            WpfHost.Save("main-undo", () => MainLists.UndoBar(store, notice), 380, 72);
        });
    }

    [Fact]
    public async Task EmptyLists()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Sample();
            Save("main-no-selection", store);
            Save("main-no-results", store, query: "unmatched search");
            store.Selection = new(Scope.All, Filter.MyPRs);
            store.RepoChoice = "octo-org/docs";
            Save("main-repository-empty", store);

            var empty = new Store(new StateStore(null), [], new());
            Save("main-no-accounts", empty);
            empty.Accounts = [Fixtures.Personal];
            empty.Syncing = true;
            Save("main-first-sync", empty);
            empty.Syncing = false;
            empty.SetTracked(state => state.LastPollAt = state.LastPollAt.SetItem(Fixtures.Personal.Id, Now));
            Save("main-nothing-needs-you", empty);
            empty.Selection = new(Scope.All, Filter.Reviews);
            Save("main-nothing-here", empty);
        });
    }

    [Fact]
    public async Task DetailsAndReminders()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Sample();
            store.SelectedID = "PR_3";
            var pr = store.Tracked.Prs["PR_3"];
            var hook = new Automation("Review the next push", [EventKind.NewCommits], "Review the changes") { Pr = pr.Ref };
            store.MutateAutomationFile(file =>
            {
                file.Automations = [hook];
                file.Sessions = [new(pr.Ref, AgentKind.Claude, "sample-session", "", Now, "ui", "")];
                file.Runs = [RunRecord.InBackground(BackgroundAction.Review, pr, null, "manual", "sample-review", Now)];
            });
            Save("detail-agent", store);
            store.Selection = new(Scope.All, Filter.Issues);
            store.SelectedID = "I_1";
            Save("detail-issue", store);

            WpfHost.Save("remind-new", () => RemindSheet.Content(store, ["PR_3"], () => { }), RemindSheet.Width, 0);
            var original = store.Tracked.Prs["PR_1"];
            store.SetTracked(state => state.Prs = state.Prs.SetItem(original.Id,
                original with { RemindAt = RemindText.Proposed(store, ["PR_1"]) }));
            WpfHost.Save("remind-existing", () => RemindSheet.Content(store, ["PR_1"], () => { }), RemindSheet.Width, 0);
        });
    }

    [Fact]
    public async Task ActivityStates()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var store = Sample();
            store.ActivityLog.Flush();
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.NotEmpty(store.Activity);

            store.Selection = new(Scope.All, Filter.NeedsMe, Activity: true);
            Save("activity-log", store);
            Save("activity-runs", store, filter: ActivityFilter.Runs);
            Save("activity-search-empty", store, query: "unmatched search");
            store.RepoChoice = "octo-org/widgets";
            var gone = store.Activity.First(entry => entry.PrID == "PR_GONE");
            WpfHost.Save("activity-not-tracked", () =>
            {
                var view = new MainView(store);
                view.SelectActivityEntry(gone);
                return view;
            }, MainWindow.StartWidth, MainWindow.StartHeight);
            const string quietRepo = "octo-org/quiet";
            var pr = store.Tracked.Prs["PR_1"] with { Id = "PR_QUIET", Repo = quietRepo };
            store.SetTracked(state => state.Prs = state.Prs.SetItem(pr.Id, pr));
            store.RepoChoice = quietRepo;
            Save("activity-repository-empty", store);

            var empty = new Store(new StateStore(null), [Fixtures.Personal], new())
            { Selection = new(Scope.All, Filter.NeedsMe, Activity: true) };
            Save("activity-filter-empty", empty, filter: ActivityFilter.Runs);
            Save("activity-empty", empty);
        });
    }

    [Fact]
    public async Task LongNamesAndLists()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.LongStore(at: Now);
            var pr = store.Tracked.Prs["PR_3"];
            const string title = "שינוי ארוך במיוחד לבדיקת התצוגה של שם בקשת המשיכה ושל תיאור הפעילות";
            store.Accounts = store.Accounts.Select(account => account.Id == Fixtures.Work.Id
                ? account with { Label = "חשבון העבודה עם שם ארוך במיוחד" } : account).ToValueList();
            store.SetTracked(state =>
            {
                const string repo = "very-long-organization-name/very-long-repository-name";
                state.Prs = state.Prs.SetItem(pr.Id, pr with { Title = title, Repo = repo });
                for (var i = 0; i < 100; i++)
                {
                    var copy = pr with { Id = $"PR-many-{i}", Number = 300 + i, Repo = repo, Title = $"{title} {i}" };
                    state.Prs = state.Prs.SetItem(copy.Id, copy);
                }
            });
            store.SelectedID = pr.Id;
            Save("main-long-list", store, width: MainWindow.LeastWidth, height: MainWindow.LeastHeight);
        });
    }

    private static void Save(string name, Store store, string query = "", ActivityFilter filter = ActivityFilter.All,
        int width = MainWindow.StartWidth, int height = MainWindow.StartHeight) =>
        WpfHost.Save(name, () => new MainView(store, query: query, filter: filter), width, height);
}

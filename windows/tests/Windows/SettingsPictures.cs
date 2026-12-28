using System.Security.Cryptography;
using System.Windows.Controls;
using System.Windows.Media;
using PadinaDesign;
using PullPing.App;

namespace PullPing.Tests;

public sealed class SettingsPictures
{
    [Fact]
    public async Task AccountsAndSignIn()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.SampleStore();
            Page("accounts-connected", SettingsPages.Accounts, store);
            store.Accounts = [];
            Page("accounts-empty", SettingsPages.Accounts, store);

            store = Fixtures.SampleStore();
            store.ChangeAccount(Fixtures.Work.Id, account => account with { ClientID = GitHubOAuth.ReadOnlyClientID });
            store.Statuses = store.Statuses.SetItem(Fixtures.Personal.Id, AccountStatus.SsoRequired);
            Page("accounts-status", SettingsPages.Accounts, store);

            var duplicate = new Viewer(Fixtures.Personal.Login, null, ["repo", "read:org"], AccountStatus.MissingScope("repo"));
            var signed = new Viewer("riley", null, null, AccountStatus.Ok);
            var expired = new DeviceFlowError(DeviceFlowError.Kinds.Expired).Message;
            Sheet("add-account-token", new());
            Sheet("add-account-github", new(AuthKind.Oauth));
            Sheet("add-account-read-only", new(AuthKind.Oauth, ReadOnly: true));
            Sheet("add-account-waiting", new(AuthKind.Oauth, Code: "DEMO-CODE"));
            Sheet("add-account-expired", new(AuthKind.Oauth, Error: expired));
            Sheet("add-account-verifying", new(Verifying: true));
            Sheet("add-account-rejected", new(Error: AccountStatus.BadToken.Word));
            Sheet("add-account-verified", new(Viewer: duplicate));
            Sheet("add-account-install", new(AuthKind.Oauth, ReadOnly: true, Viewer: signed, Installations: []));

            void Sheet(string name, AddAccountSheet.Example example) =>
                WpfHost.Save(name, () => AddAccountSheet.Picture(store, example), 520, name == "add-account-verified" ? 760 : 660);
        });
    }

    [Fact]
    public async Task RepositoriesAndEvents()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.SampleStore();
            Page("repositories-default", SettingsPages.Repositories, store, 760);
            store.Settings = store.Settings with
            {
                WatchedIssueRepos = ["octo-org/widgets", "octo-org/*"],
                EverythingRepos = ["octo-org/*"],
                UpdateKindsByRepo = ValueMap.Of(
                    ("octo-org/*", (ValueSet<EventKind>)[EventKind.Comment, EventKind.Merged]),
                    ("octo-org/old", (ValueSet<EventKind>)[EventKind.Comment])),
            };
            Page("repositories-watched", SettingsPages.Repositories, store, 900);
            WpfHost.Save("repository-events-common", () => RepositoriesPage.EventList(store, "octo-org/widgets", () => ["octo-org/widgets"]), 320, 0);
            WpfHost.Save("repository-events-own", () => RepositoriesPage.EventList(store, "octo-org/*", () => ["octo-org/*"]), 320, 0);

            store.Settings = store.Settings with { TrackIssues = false, TrackPullRequests = false, TrackDiscussions = false };
            store.SetTracked(state => state.MutedRepos = []);
            Page("repositories-off", SettingsPages.Repositories, store, 900);

            store.Settings = store.Settings with
            {
                TrackIssues = true,
                WatchedIssueRepos = Enumerable.Range(1, 100).Select(n => $"octo-org/repository-{n}").Prepend(
                    "octo-org/an-unusually-long-repository-name-with-more-words-than-fit-on-one-settings-line").ToValueList()
            };
            store.ChangeAccount(Fixtures.Personal.Id, account => account with { Label = "צוות פיתוח" });
            WpfHost.Save("repositories-many", () => new Border
            {
                Child = SettingsWindow.Make(store, SettingsPages.Repositories),
                LayoutTransform = new ScaleTransform(1.25, 1.25),
            }, 1175, 1100);
        });
    }

    [Fact]
    public async Task NotificationPages()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.SampleStore();
            Page("notifications-default", SettingsPages.Notifications, store, 1320);
            store.Settings = store.Settings with { NotificationsEnabled = false };
            Page("notifications-off", SettingsPages.Notifications, store, 1320);
            Page("phone-off", SettingsPages.Phone, store, 1540);

            store.Settings = store.Settings with { NotificationsEnabled = true, NtfyTopic = "example-topic" };
            Page("phone-configured", SettingsPages.Phone, store, 1540);
            using (var folder = new TestFolder())
            {
                var locked = new Store(new StateStore(null), store.Accounts, store.Settings, StoreFiles.In(folder.Path),
                    new StoreSeams { Secrets = new LockedPhoneSecrets() });
                Page("phone-unreadable", SettingsPages.Phone, locked, 1540);
            }
            WpfHost.Save("phone-test-sending", () => PhonePage.Make(store, PhonePage.TestState.Sending), 732, 1540);
            WpfHost.Save("phone-test-sent", () => PhonePage.Make(store, PhonePage.TestState.Sent), 732, 1540);
            WpfHost.Save("phone-test-failed", () => PhonePage.Make(store, PhonePage.TestState.Failed), 732, 1540);

            Page("pop-ups-default", SettingsPages.Popups, store, 750);
            store.Settings = store.Settings with
            {
                AlertStyles = ValueMap.Of((PopupCase.Review, AlertStyle.Hairline), (PopupCase.Fix, AlertStyle.Capsule)),
                GroupRows = GroupRows.AlwaysExpanded
            };
            Page("pop-ups-changed", SettingsPages.Popups, store, 750);
            Page("system-tray-needs-me", SettingsPages.Tray, store, 960);
            store.Settings = store.Settings with { BadgeMode = BadgeMode.AllUnread };
            Page("system-tray-all-unread", SettingsPages.Tray, store);
        });
    }

    [Fact]
    public async Task GeneralAndWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.SampleStore();
            Page("shortcuts-on", SettingsPages.ShortcutKeys, store, 850);
            store.Settings = store.Settings with { SingleKeyShortcuts = false };
            Page("shortcuts-off", SettingsPages.ShortcutKeys, store, 850);
            Page("general-default", SettingsPages.General, store, 800);
            store.SetTracked(state => state.IgnoredIDs = ["ignored"]);
            WpfHost.Save("general-startup-blocked", () => GeneralPage.Make(store, null, blocked: true), 732, 800);

            WpfHost.Save("welcome-first-start", () => WelcomeWindow.Make(store), 440, 0);
            WpfHost.Save("about-default", AboutWindow.Make, 380, 0);
        });
    }

    private static void Page(string name, string page, Store store, double height = 660) =>
        WpfHost.Save(name, () => SettingsWindow.Make(store, page), 940, height);

    private sealed class LockedPhoneSecrets : ISecretStore
    {
        public string Get(string name) => throw new CryptographicException("Unreadable");
        public bool Set(string name, string value) => false;
    }
}

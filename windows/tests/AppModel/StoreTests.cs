using System.Security.Cryptography;
using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>`Store` with real files, the check loop and a scripted GitHub: what a user sees from the first start on. New, the Mac has no such tests.</summary>
public sealed class StoreTests
{
    /// <summary>The files and the outside of one installation; `Start` is a start of the app on them, as often as a test wants.</summary>
    private sealed class World : IDisposable
    {
        internal StoreFixture Fixture { get; } = new();
        internal FakeGitHub GitHub { get; } = new();
        internal Account Dana { get; } = new(Me, label: "Work");
        internal StoreFiles Files { get; }
        internal string StateFile { get; }
        internal ISecretStore Secrets { get; set; }
        internal INotifications? Panels { get; set; }
        /// <summary>null = `GitHub` answers.</summary>
        internal FakeTransport? Http { get; set; }

        internal World()
        {
            Files = StoreFiles.In(Fixture.Folder.Folder("data"));
            StateFile = Fixture.Folder["data", "state.json"];
            Secrets = Fixture.Secrets;
            Fixture.Secrets.Set(Dana.TokenService, "test-token");
            Prefs.File(Files.Settings).Save([Dana], []);
            // PR_1: mine. PR_2: bob asks for my review.
            GitHub.Prs["PR_1"] = new(T0, PrNode("PR_1", 1, T0));
            GitHub.Prs["PR_2"] = new(T0, PrNode("PR_2", 2, T0, author: "bob", requested: [Me], createdAt: T0));
            (GitHub.Involved, GitHub.Requested) = (["PR_1", "PR_2"], ["PR_2"]);
        }

        internal Clock Clock => Fixture.Clock;
        internal FakeNotifications Notifications => Fixture.Notifications;

        internal Store Open()
        {
            var prefs = Prefs.File(Files.Settings);
            return new(new StateStore(StateFile), prefs.Accounts, prefs.Settings, Files, Fixture.Seams with { Http = Http ?? GitHub.Transport, Secrets = Secrets, Notifications = Panels ?? Notifications });
        }

        /// <summary>Started, and its first check is done.</summary>
        internal async Task<Store> Start(Action<Store>? before = null)
        {
            var store = Open();
            before?.Invoke(store);
            store.Start();
            await Handled(store);
            return store;
        }

        internal void Settings(Func<AppSettings, AppSettings> change)
        {
            var prefs = Prefs.File(Files.Settings);
            prefs.Save(change(prefs.Settings), prefs.Settings);
        }

        /// <summary>Somebody comments on an item, some minutes later.</summary>
        internal void Comment(string id, string e, int minutes = 3)
        {
            Clock.Now = Clock.Now.Plus(minutes * 60);
            var at = Clock.Now.Plus(-30);
            var node = $$"""{ "__typename": "IssueComment", "id": "{{e}}", "createdAt": "{{Iso(at)}}", "url": null, "body": "Ready @{{Me}}?", "author": { "login": "alice" } }""";
            GitHub.Prs[id] = new(at, id == "PR_2" ? PrNode(id, 2, at, author: "bob", requested: [Me], timeline: node, createdAt: T0) : PrNode(id, 1, at, timeline: node));
        }

        internal async Task Check(Store store)
        {
            store.Refresh();
            await Handled(store);
        }

        /// <summary>`Syncing` ends when the answer is there; its events are handled a moment later.</summary>
        private static Task Handled(Store store) => Until(() => !store.Syncing && !store.State.IsHeld);

        public void Dispose() => Fixture.Dispose();
    }

    private static async Task Until(Func<bool> done, double seconds = 15)
    {
        var end = Environment.TickCount64 + (long)(seconds * 1000);
        while (!done())
        {
            Assert.True(Environment.TickCount64 < end, "it did not happen in time");
            await Task.Delay(10);
        }
    }

    private static void On(Func<World, Task> test) => MainThread.Run(async () =>
    {
        using var world = new World();
        await test(world);
    });

    // MARK: Checks

    [Fact]
    public void TheFirstSyncIsSilent() => On(async world =>
    {
        world.Http = new(world.GitHub.Reply, TimeSpan.FromMilliseconds(100));
        var store = world.Open();
        store.Start();
        Assert.True(store.Syncing);
        Assert.Equal("Syncing…", store.Freshness);
        Assert.Equal([world.Dana.Id], store.FirstSync.Select(x => x.Id));
        await Until(() => !store.Syncing);
        Assert.Equal(AccountStatus.Ok, store.Statuses.Find(world.Dana.Id));
        Assert.Equal(["PR_2"], store.PrsIn(Scope.All, Filter.NeedsMe).Select(x => x.Id));
        Assert.Equal((1, 0), (store.BadgeCount, store.NewCount));
        Assert.Empty(store.FirstSync);
        Assert.Empty(world.Notifications.Shown);
        Assert.Empty(store.Activity);
        await Until(() => File.Exists(world.StateFile));
        store.Stop();
        Assert.Equal(["PR_1", "PR_2"], StateStore.Peek(world.StateFile).Prs.Keys.Order());
    });

    [Fact]
    public void ANewEventShowsOnce() => On(async world =>
    {
        var store = await world.Start();
        world.Comment("PR_2", "IC_1");
        await world.Check(store);
        await Until(() => world.Notifications.Shown.Count > 0);
        var popup = Assert.Single(world.Notifications.Shown);
        Assert.Equal(("PR_2", null, 8), (popup.Pr.Id, popup.Account, popup.AutoHide));  // one account: no name
        Assert.All(popup.Events, x => Assert.Equal("alice", x.Actor));
        Assert.Equal(1, world.Fixture.Windows.Sounds);
        await Until(() => store.Activity.Count > 0);
        Assert.Equal(popup.Events.Count, store.Activity.Count(x => x.Quiet is null));

        world.Clock.Now = world.Clock.Now.Plus(60);
        await world.Check(store);
        Assert.Single(world.Notifications.Shown);
        store.Stop();
    });

    [Fact]
    public void ARestartKeepsWhatWasSeenAndDone() => On(async world =>
    {
        var store = await world.Start();
        world.Comment("PR_2", "IC_1");
        await world.Check(store);
        await Until(() => world.Notifications.Shown.Count > 0);
        store.SetDismissed(["PR_2"], true);
        store.Settings = store.Settings with { AutoHideSeconds = 20 };
        store.PanelFilter = Filter.Reviews;
        store.TrayIconShown = false;
        store.Stop();

        world.Clock.Now = world.Clock.Now.Plus(60);
        var again = await world.Start();
        Assert.Single(world.Notifications.Shown);
        Assert.True(again.Tracked.Prs["PR_2"].Hidden);
        Assert.Equal((20, Filter.Reviews, false), (again.Settings.AutoHideSeconds, again.PanelFilter, again.TrayIconShown));
        await Until(() => again.Activity.Count > 0);
        again.Stop();
    });

    /// <summary>The real pop-up rules; asks the state for a save while the pop-up opens.</summary>
    private sealed class SavingPanels : NotificationPanels
    {
        internal List<bool> Saved { get; } = [];
        protected override void Open(PanelModel model) => Saved.Add(Store!.State.Save());
        protected override void Update(PanelModel model) { }
        protected override void Shut(PanelModel model) { }
        protected override void Park(PanelModel model) { }
        protected override void Return(PanelModel model) { }
        protected override void Announce(string text) { }
    }

    [Fact]
    public void TheStateIsSavedAfterItsEventsAreHandled() => On(async world =>
    {
        var panels = new SavingPanels();
        world.Panels = panels;
        var store = await world.Start(x => panels.Store = x);
        world.Comment("PR_2", "IC_1");
        await world.Check(store);
        Assert.Equal([false], panels.Saved);
        await Until(() => StateStore.Peek(world.StateFile).Prs.Find("PR_2")?.Events.Any(x => x.Actor == "alice") == true);
        store.Stop();
    });

    [Fact]
    public void AnEndInTheMiddleOfACheckBringsItsEventsAgain() => On(async world =>
    {
        var store = await world.Start();
        await Until(() => File.Exists(world.StateFile));
        world.Comment("PR_2", "IC_1");
        store.Refresh();
        store.Stop();
        await Task.Delay(StateStore.SaveDelay + TimeSpan.FromMilliseconds(700));  // the check itself went on, and had it been saved, it were by now
        Assert.Empty(world.Notifications.Shown);
        Assert.True(world.GitHub.Transport.Operations().Count(x => x == "Refresh") > 1, "the check did run");

        world.Clock.Now = world.Clock.Now.Plus(60);
        var again = await world.Start();
        Assert.Equal("PR_2", Assert.Single(world.Notifications.Shown).Pr.Id);
        again.Stop();
    });

    [Fact]
    public void OfflineAndBack() => On(async world =>
    {
        var online = true;
        world.Http = new(call => online ? world.GitHub.Reply(call) : throw new OfflineException("There is no connection."));
        var store = await world.Start();
        online = false;
        world.Clock.Now = world.Clock.Now.Plus(120);
        await world.Check(store);
        Assert.Equal((AccountStatus.Offline, false), (store.Statuses.Find(world.Dana.Id), store.HasError));
        Assert.Equal(2, store.Prs.Count);

        store.NetworkLost();
        await Until(() => store.Offline);
        Assert.StartsWith("Offline — showing data from ", store.Freshness, StringComparison.Ordinal);
        Assert.True(store.Tray.Look.Dimmed);
        online = true;
        store.NetworkBack();
        await Until(() => !store.Offline);
        Assert.Equal(AccountStatus.Ok, store.Statuses.Find(world.Dana.Id));
        store.Stop();
    });

    [Fact]
    public void AfterSleepItAsksAtOnce() => On(async world =>
    {
        var store = await world.Start();
        var before = world.GitHub.Transport.Requests.Count;
        store.SetPaused(true);
        Assert.False(store.Syncing);
        store.SetPaused(false);
        Assert.True(store.Syncing);
        await Until(() => !store.Syncing);
        Assert.True(world.GitHub.Transport.Requests.Count > before);
        store.Stop();
    });

    // MARK: Accounts

    [Fact]
    public void TwoAccountsOneWithAnExpiredSignIn() => On(async world =>
    {
        var other = new Account("dana-home");
        Prefs.File(world.Files.Settings).Save([world.Dana, other], [world.Dana]);
        world.Fixture.Secrets.Set(other.TokenService, "old-token");
        world.Http = new(call => call.Header("Authorization") == "bearer old-token" ? FakeTransport.Reply(401, "{}") : world.GitHub.Reply(call));
        var store = await world.Start();
        Assert.Equal((AccountStatus.Ok, AccountStatus.BadToken), (store.Statuses.Find(world.Dana.Id), store.Statuses.Find(other.Id)));
        Assert.Equal([other.Id], store.ErrorAccounts.Select(x => x.Id));
        Assert.Equal(TrayShape.Error, store.Tray.Look.Shape);
        Assert.Equal(2, store.Prs.Count);
        Assert.Equal("old-token", world.Fixture.Secrets.Get(other.TokenService));
        world.Comment("PR_2", "IC_1");
        await world.Check(store);
        await Until(() => world.Notifications.Shown.Count > 0);
        Assert.Equal("Work", Assert.Single(world.Notifications.Shown).Account);
        store.Stop();
    });

    /// <summary>Secrets that cannot be read, or not stored for a while.</summary>
    private sealed class BadSecrets(ISecretStore good) : ISecretStore
    {
        internal HashSet<string> Unreadable { get; } = [];
        internal int Busy { get; set; }
        internal List<string> Written { get; } = [];
        public string Get(string name) => Unreadable.Contains(name) ? throw new CryptographicException("damaged") : good.Get(name);
        public bool Set(string name, string value)
        {
            if (Busy > 0) { Busy--; return false; }
            Written.Add(name);
            Unreadable.Remove(name);
            return good.Set(name, value);
        }
    }

    [Fact]
    public void SecretsThatCannotBeReadAreLeftAlone() => On(async world =>
    {
        var secrets = new BadSecrets(world.Fixture.Secrets);
        secrets.Unreadable.UnionWith([world.Dana.TokenService, world.Dana.RefreshService, Keychain.NtfyTokenService]);
        world.Secrets = secrets;
        var store = await world.Start();
        Assert.Equal(AccountStatus.BadToken, store.Statuses.Find(world.Dana.Id));
        Assert.Equal((world.Dana.Id, ""), (Assert.Single(store.Accounts).Id, store.NtfyToken));
        Assert.Equal([Keychain.NtfyTokenService], store.UnreadableSecrets);
        Assert.Empty(secrets.Written);
        store.NtfyToken = "tk_new";
        Assert.Empty(store.UnreadableSecrets);
        Assert.Equal([Keychain.NtfyTokenService], secrets.Written);
        store.Stop();
    });

    private static FakeTransport Renewing(World world) => new(call =>
        call.Url.EndsWith("/login/oauth/access_token", StringComparison.Ordinal) ? FakeTransport.Reply(200, """{ "access_token": "new-token", "refresh_token": "new-refresh" }""")
        : call.Header("Authorization") == "bearer new-token" ? world.GitHub.Reply(call) : FakeTransport.Reply(401, "{}"));

    [Fact]
    public void ARenewedSignInSurvivesABusySecretStore() => On(async world =>
    {
        world.Fixture.Secrets.Set(world.Dana.RefreshService, "old-refresh");
        world.Secrets = new BadSecrets(world.Fixture.Secrets) { Busy = 3 };
        world.Http = Renewing(world);
        // Somebody holds the settings too.
        var held = Files.Lock(Path.Combine(Path.GetDirectoryName(world.Files.Settings)!, "settings.lock"), TimeSpan.FromSeconds(1));
        var store = world.Open();
        var renewed = store.GitHub.Renew(world.Dana, "test-token");
        await Task.Delay(400);
        Assert.Equal("test-token", world.Fixture.Secrets.Get(world.Dana.TokenService));
        held.Dispose();
        Assert.Equal("new-token", await renewed);
        Assert.Equal(("new-token", "new-refresh"), (world.Fixture.Secrets.Get(world.Dana.TokenService), world.Fixture.Secrets.Get(world.Dana.RefreshService)));
    });

    [Fact]
    public void ARenewedSignInOfARemovedAccountIsNotStored() => On(async world =>
    {
        world.Fixture.Secrets.Set(world.Dana.RefreshService, "old-refresh");
        world.Http = Renewing(world);
        var store = world.Open();
        Prefs.File(world.Files.Settings).Save([], [world.Dana]);  // the command line removed it; the app has not heard yet
        await Assert.ThrowsAsync<AccountStatusException>(() => store.GitHub.Renew(world.Dana, "test-token"));
        Assert.Equal("test-token", world.Fixture.Secrets.Get(world.Dana.TokenService));
    });

    [Fact]
    public void AnAccountComesAndGoes() => On(async world =>
    {
        Prefs.File(world.Files.Settings).Save([], [world.Dana]);
        var secrets = new BadSecrets(world.Fixture.Secrets) { Busy = 1 };
        world.Secrets = secrets;
        var store = await world.Start();
        var viewer = new Viewer(Me, null, null, AccountStatus.Ok);
        Assert.NotNull(store.AddAccount(viewer, "test-token", "", AuthKind.Pat, null));
        Assert.Empty(store.Accounts);

        Assert.Null(store.AddAccount(viewer, "test-token", "", AuthKind.Pat, null));
        var added = Assert.Single(store.Accounts);
        await Until(() => !store.Syncing && store.Prs.Count == 2);
        Assert.Empty(world.Notifications.Shown);
        Assert.Equal([added], Prefs.File(world.Files.Settings).Accounts);

        store.ChangeAccount(added.Id, x => x with { Enabled = false });
        Assert.Equal((0, 2), (store.Prs.Count, store.Tracked.Prs.Count));
        store.RemoveAccount(added.Id);
        Assert.Equal(("", 0, 0), (world.Fixture.Secrets.Get(added.TokenService), store.Tracked.Prs.Count, store.Tracked.LastPollAt.Count));
        Assert.Empty(Prefs.File(world.Files.Settings).Accounts);
        store.Stop();
    });

    // MARK: What the command line changes meanwhile

    [Fact]
    public void TheCommandLineReachesTheRunningApp() => On(async world =>
    {
        var store = await world.Start();
        world.Settings(x => x with { AutoHideSeconds = 12 });
        await Until(() => store.Settings.AutoHideSeconds == 12);
        new AutomationStore(world.Files.Automations).Mutate(x => x.Automations = [new Automation("Fix CI", [EventKind.CiFailed], "{worktree_dir}")]);
        await Until(() => store.Rules.Count == 1);
        new StateRequest(StateRequest.Actions.Mute, "octo-org/widgets#1", world.Clock.Now).Enqueue(world.Files.Requests);
        await Until(() => store.Tracked.Prs["PR_1"].Muted);
        Assert.Empty(Directory.GetFiles(world.Files.Requests));

        // What the app writes itself is no news for ever: it settles.
        await Task.Delay(1500);
        var looks = world.Notifications.Refreshes;
        await Task.Delay(1500);
        Assert.Equal(looks, world.Notifications.Refreshes);
        store.Stop();
    });

    /// <summary>The clock looks too, in case nobody said that something changed.</summary>
    [Fact]
    public void RequestsAreCarriedOutInTheirOrder() => On(async world =>
    {
        var store = world.Open();
        store.SetTracked(x => x.Prs = ValueMap.Of(("PR_1", new TrackedPR("PR_1", world.Dana.Id, T0) { Repo = "octo-org/widgets", Number = 1, Events = [new("E", "PR_1", EventKind.Comment, "sam", T0, "", null, false)] })));
        void Ask(StateRequest.Actions action, string target = "octo-org/widgets#1", string? snooze = null) => new StateRequest(action, target, T0, snooze).Enqueue(world.Files.Requests);
        TrackedPR Pr() => store.Tracked.Prs["PR_1"];
        world.Fixture.Folder.Write("no request", "data", "requests", "0-broken.json");
        Ask(StateRequest.Actions.Mute);
        Ask(StateRequest.Actions.Unmute);
        Ask(StateRequest.Actions.Snooze, snooze: "1h");
        Ask(StateRequest.Actions.Dismiss);
        Ask(StateRequest.Actions.OpenAtLogin, "on");
        store.Tick();
        Assert.Equal((false, true, T0.Plus(3600)), (Pr().Muted, Pr().Hidden, Pr().SnoozedUntil));
        Assert.True(world.Fixture.Windows.OpensAtLogin);
        Assert.Equal(true, Prefs.File(world.Files.Settings).Flag(DefaultsKey.OpenAtLogin));
        Assert.Empty(Directory.GetFiles(world.Files.Requests));

        Ask(StateRequest.Actions.Undismiss);
        Ask(StateRequest.Actions.Read);
        Ask(StateRequest.Actions.MuteRepo, "octo-org/widgets");
        store.Tick();
        Assert.Equal((false, true, 0), (Pr().Hidden, Pr().Muted, Attention.Unread(Pr())));
        Assert.Equal(["octo-org/widgets"], store.MutedRepos);
        Ask(StateRequest.Actions.UnmuteRepo, "octo-org/widgets");
        store.Tick();
        Assert.False(Pr().Muted);
        await Task.CompletedTask;
    });

    [Fact]
    public void ASettingsFileThatStaysBusyStopsNothing() => On(async world =>
    {
        var other = new Store(new StateStore(null), [world.Dana], new(), seams: world.Fixture.Seams, prefs: Prefs.File(world.Fixture.Folder["elsewhere", "settings.json"]));
        world.Fixture.Folder.Folder("elsewhere", "settings.json");  // a folder in the way of the file
        other.Settings = other.Settings with { AutoHideSeconds = 20 };
        other.PickUp();
        Assert.Equal(20, other.Settings.AutoHideSeconds);
        other.RemoveAccount(world.Dana.Id);
        Assert.Single(other.Accounts);  // it is still stored, so its sign-in stays too
        Assert.Equal("test-token", world.Fixture.Secrets.Get(world.Dana.TokenService));
        await Task.CompletedTask;
    });

    // MARK: Changed

    [Fact]
    public void ManyChangesAreToldOnce() => On(async world =>
    {
        var store = Fixtures.SampleStore(world.Fixture.Seams);
        await Task.Delay(50);
        var told = 0;
        store.Changed += () => told++;
        store.Selection = new(Scope.All, Filter.Reviews);
        store.MarkAllRead();
        store.Settings = store.Settings with { PlaySound = false };
        Assert.Equal(0, told);
        await Task.Delay(50);
        Assert.Equal(1, told);
        store.Settings = store.Settings with { PlaySound = false };
        await Task.Delay(50);
        Assert.Equal(1, told);  // nothing changed
    });
}

/// <summary>What the user does with an item, and what the pop-ups, the phone and the activity log get. On the example world, in memory.</summary>
public sealed class StoreActionTests : IDisposable
{
    private readonly StoreFixture fixture = new();
    private readonly Store store;
    public StoreActionTests() => store = Fixtures.SampleStore(fixture.Seams);
    public void Dispose() => fixture.Dispose();

    private TrackedPR Pr(string id) => store.Tracked.Prs[id];
    private void Later(double seconds)
    {
        fixture.Clock.Now = fixture.Clock.Now.Plus(seconds);
        store.Reload();
    }
    /// <summary>A comment on my own pull request: a banner, unless a test says otherwise.</summary>
    private PREvent Comment(string id = "NEW_1", string pr = "PR_1", string by = "sam", bool own = false) => new(id, pr, EventKind.Comment, by, fixture.Clock.Now, "Looks good", null, own);
    private void Report(params ValueList<PREvent> events) => store.Handle(new([], events, fixture.Clock.Now, fixture.Clock.Now, false)).GetAwaiter().GetResult();
    private ValueList<ActivityEntry.Quiets?> Logged(Action act)
    {
        store.ActivityLog.Flush();
        var before = store.Activity.Count;
        act();
        store.ActivityLog.Flush();
        return store.Activity.Skip(before).Select(x => x.Quiet).ToValueList();
    }

    [Fact]
    public void DismissUndoAndRedo()
    {
        var before = Pr("PR_1");
        Assert.True(store.AnyUnread(["PR_1"]));
        store.ToggleDismissed(["PR_1"]);
        Assert.Equal((true, false), (Pr("PR_1").Hidden, store.AnyUnread(["PR_1"])));
        Assert.Equal(["PR_1"], fixture.Notifications.Dismissed);
        Assert.Equal($"Dismissed: {before.Title}", store.JustDismissed?.Text);
        Assert.Equal(["Dismissed. Ctrl+Z brings it back"], fixture.Windows.Said);
        Assert.Equal("Undo Dismiss", store.Undo.UndoTitle);

        store.Undo.Undo();
        Assert.Equal((false, before.LastReadAt, true), (Pr("PR_1").Hidden, Pr("PR_1").LastReadAt, store.AnyUnread(["PR_1"])));
        Assert.Null(store.JustDismissed);
        store.Undo.Redo();
        Assert.True(Pr("PR_1").Hidden);
        store.ToggleDismissed(["PR_1"]);
        Assert.Equal((false, "Undo Bring Back"), (Pr("PR_1").Hidden, store.Undo.UndoTitle));
        store.SetDismissed(["PR_1", "gone"], false);  // it is not dismissed: nothing to do or undo
        Assert.Equal("Undo Bring Back", store.Undo.UndoTitle);
    }

    [Fact]
    public void ReadAndUnread()
    {
        Assert.Equal("Mark as Read", store.ReadTitle(["PR_1"]));
        store.ToggleRead(["PR_1"]);
        Assert.Equal((false, "Mark as Unread"), (store.AnyUnread(["PR_1"]), store.ReadTitle(["PR_1"])));
        store.ToggleRead(["PR_1"]);
        Assert.True(store.AnyUnread(["PR_1"]));
        store.Open("PR_1");
        Assert.False(store.AnyUnread(["PR_1"]));
        Assert.Equal([Pr("PR_1").Url.Text], fixture.Windows.Opened);
        store.MarkAllRead();
        Assert.Equal(0, store.NewCount);
    }

    [Fact]
    public async Task ManyAtOnceAskFirst()
    {
        fixture.Windows.Answer = false;
        await store.Open(store.Tracked.Prs.Keys.ToValueSet());
        Assert.Equal([$"Open {store.Tracked.Prs.Count} items in your browser?"], fixture.Windows.Asked);
        Assert.Empty(fixture.Windows.Opened);
    }

    [Fact]
    public void AMutedItemIsQuietAndLogged()
    {
        store.SetMuted(["PR_1"], true);
        Assert.Equal(["PR_1"], fixture.Notifications.Dismissed);
        Assert.Equal([ActivityEntry.Quiets.Muted], Logged(() => Report(Comment())));
        Assert.Empty(fixture.Notifications.Shown);
        store.SetMuted(["PR_1"], false);
        Assert.Equal([null], Logged(() => Report(Comment("NEW_2"))));
        Assert.Equal(["NEW_2"], Assert.Single(fixture.Notifications.Shown).Events.Select(x => x.Id));
    }

    [Fact]
    public void ARepositoryIsMutedAndBack()
    {
        store.SetMuted(["PR_2"], true);  // by hand: not the repository's
        Assert.Equal("Mute octo-org/widgets", store.RepoMuteTitle(["PR_1"]));
        store.ToggleReposMuted(["PR_1"]);
        Assert.True(Pr("PR_1").Muted && Pr("PR_1").MutedByRepo);
        Assert.Equal("Unmute octo-org/widgets", store.RepoMuteTitle(["PR_1"]));
        Assert.Contains("octo-org/widgets", store.MutedRepos);
        var count = store.Undo.UndoTitle;
        store.SetReposMuted(["Octo-Org/Widgets"], true);  // muted already
        Assert.Equal((count, "Undo Mute Repository"), (store.Undo.UndoTitle, count));
        store.Undo.Undo();
        Assert.Equal((false, true), (Pr("PR_1").Muted, Pr("PR_2").Muted));
        store.Undo.Redo();
        Assert.True(Pr("PR_1").Muted);
    }

    [Fact]
    public void ASnoozedItemIsQuietUntilThen()
    {
        store.SnoozeItems(["PR_1"], Snooze.Hour1);
        Assert.Equal([ActivityEntry.Quiets.Snoozed], Logged(() => Report(Comment())));
        Later(3601);
        store.Tick();
        Assert.Empty(fixture.Notifications.Shown);  // snoozed from a list: nothing comes back by itself
        Report(Comment("NEW_2"));
        Assert.Single(fixture.Notifications.Shown);
    }

    [Fact]
    public void ASnoozedPopupComesBackOnce()
    {
        Report(Comment());
        store.SnoozePopup("PR_1", Snooze.Minutes15, fixture.Notifications.Shown[0].Events);
        var at = fixture.Clock.Now;
        store.Tick();
        Assert.Single(fixture.Notifications.Shown);
        Later(901);
        Assert.Empty(Logged(store.Tick));  // it was logged when it came first
        Assert.Equal((2, at), (fixture.Notifications.Shown.Count, fixture.Notifications.Shown[1].SnoozedAt));
        Assert.Equal(["NEW_1"], fixture.Notifications.Shown[1].Events.Select(x => x.Id));
        store.Tick();
        Assert.Equal(2, fixture.Notifications.Shown.Count);
        store.SnoozePopup("PR_1", null, fixture.Notifications.Shown[1].Events);  // when it changes
        Assert.Null(Pr("PR_1").SnoozedPopup);
        Report(Comment("NEW_2"));
        Assert.Equal(3, fixture.Notifications.Shown.Count);
    }

    [Fact]
    public void RemindMe()
    {
        store.SetReminder(["PR_1"], fixture.Clock.Now.Plus(600));
        Assert.False(store.AnyUnread(["PR_1"]));
        store.SetDismissed(["PR_1"], true);
        store.Tick();
        Assert.Empty(fixture.Notifications.Shown);
        Later(601);
        store.Tick();
        Assert.Equal([EventKind.Reminder], Assert.Single(fixture.Notifications.Shown).Events.Select(x => x.Kind));
        Assert.Equal((null, false), (Pr("PR_1").RemindAt, Pr("PR_1").Hidden));  // it brings the item back
        store.Tick();
        Assert.Single(fixture.Notifications.Shown);
        store.SetReminder(["PR_1"], fixture.Clock.Now.Plus(600));
        store.SetReminder(["PR_1"], null);
        Later(601);
        store.Tick();
        Assert.Single(fixture.Notifications.Shown);
    }

    /// <summary>Only right after a check: an old state may hold a review that is done by now.</summary>
    [Fact]
    public void AReviewThatWaitsIsRememberedOncePerInterval()
    {
        ValueList<string> Reminded() => fixture.Notifications.Shown.Where(x => x.Events.Any(e => e.Kind == EventKind.ReviewReminder)).Select(x => x.Pr.Id).ToValueList();
        store.Settings = store.Settings with { ReminderMinutes = 60 };
        void Polled() => store.SetTracked(x => x.LastPollAt = x.LastPollAt.ToValueMap(y => y.Key, _ => fixture.Clock.Now));
        Later(2 * 3600);
        store.Tick();
        Assert.Empty(Reminded());
        Polled();
        store.Tick();
        Assert.Contains("PR_3", Reminded());
        var count = Reminded().Count;
        store.Tick();
        Assert.Equal(count, Reminded().Count);
    }

    [Fact]
    public void PausedAndOwnEventsAreQuiet()
    {
        store.Pause(fixture.Clock.Now.Plus(3600));
        Assert.True(store.IsPaused);
        Assert.Equal([ActivityEntry.Quiets.Paused], Logged(() => Report(Comment())));
        store.Pause(null);
        Assert.Equal([ActivityEntry.Quiets.Own], Logged(() => Report(Comment("NEW_2", by: "dana", own: true))));
        Assert.Empty(Logged(() => Report(Comment("NEW_3") with { Seeded = true })));  // history of a new item
        store.Settings = store.Settings with { NotificationsEnabled = false };
        Assert.Equal([ActivityEntry.Quiets.NotificationsOff], Logged(() => Report(Comment("NEW_4"))));
        Assert.Empty(fixture.Notifications.Shown);
        Assert.Equal(0, fixture.Windows.Sounds);
        Assert.Equal(4, fixture.Notifications.StaleLooks);
    }

    [Fact]
    public void OnePopupPerItemAndOneSound()
    {
        Report(Comment("A"), Comment("B", "PR_2"), Comment("C"));
        Assert.Equal(["PR_1", "PR_2"], fixture.Notifications.Shown.Select(x => x.Pr.Id).Order());
        Assert.Equal(["A", "C"], fixture.Notifications.Shown.Single(x => x.Pr.Id == "PR_1").Events.Select(x => x.Id));
        Assert.Equal((1, "Personal"), (fixture.Windows.Sounds, fixture.Notifications.Shown[0].Account));
        Assert.Equal([false, false], fixture.Notifications.Shown.Select(x => x.Alert));  // new comments: a banner
        store.Settings = store.Settings with { PlaySound = false, NeedStyles = store.Settings.NeedStyles.SetItem(NeedReason.NewComments, NotificationStyle.Alert) };
        Report(Comment("D"));
        Assert.Equal((1, true), (fixture.Windows.Sounds, fixture.Notifications.Shown[^1].Alert));
        store.Settings = store.Settings with { NeedStyles = store.Settings.NeedStyles.SetItem(NeedReason.NewComments, NotificationStyle.Off) };
        Assert.Equal([ActivityEntry.Quiets.StyleOff], Logged(() => Report(Comment("E"))));
    }

    /// <summary>An offer of a rule makes it an alert, whatever its style; one that was shown on an earlier check is not logged or pushed twice.</summary>
    [Fact]
    public void AnOfferIsAnAlert()
    {
        var e = Comment(by: "dana", own: true);
        var offer = new AutomationMatcher.Match(new Automation("Rule", [EventKind.Comment], fixture.Work), Pr("PR_1"), e);
        Assert.Equal([null], Logged(() => store.Show([e], [offer])));
        Assert.True(Assert.Single(fixture.Notifications.Shown).Alert);
        Assert.Empty(Logged(() => store.Show([e], [offer], replayed: [e])));
        Assert.Equal(2, fixture.Notifications.Shown.Count);
    }

    [Fact]
    public void StopTrackingAndBack()
    {
        store.SelectedID = "PR_1";
        store.StopTracking(["PR_1"]);
        Assert.Equal((false, 1, 0), (store.Tracked.Prs.ContainsKey("PR_1"), store.IgnoredCount, store.SelectedIDs.Count));
        store.Undo.Undo();
        Assert.Equal((true, 0, "Redo Stop Tracking"), (store.Tracked.Prs.ContainsKey("PR_1"), store.IgnoredCount, store.Undo.RedoTitle));
        store.Undo.Redo();
        store.ResetIgnored();
        Assert.Equal((0, "Undo Reset Ignored Pull Requests"), (store.IgnoredCount, store.Undo.UndoTitle));
        store.Undo.Undo();
        Assert.Equal(1, store.IgnoredCount);
    }

    /// <summary>A Repository choice goes only when no enabled account tracks it any more. (Swift: `ScreenshotRenderTests.test_repoFilterReset`.)</summary>
    [Fact]
    public void TheRepositoryChoiceResets()
    {
        (store.RepoChoice, store.PanelRepoChoice) = ("octo-org/docs", "Octo-Org/Docs");
        Assert.Null(store.ActiveRepo(store.RepoChoice, new(Fixtures.Personal.Id)));  // only Work tracks docs
        store.Reload();
        Assert.Equal(("octo-org/docs", "Octo-Org/Docs"), (store.RepoChoice, store.PanelRepoChoice));
        store.ChangeAccount(Fixtures.Work.Id, x => x with { Enabled = false });
        Assert.Equal(("", ""), (store.RepoChoice, store.PanelRepoChoice));
        store.RepoChoice = "octo-org/docs";
        store.Reveal("PR_1");
        Assert.Equal("", store.RepoChoice);
    }

    [Fact]
    public void LinksGoAfterTheItem()
    {
        var link = fixture.Link(store);
        store.MutateAutomationFile(x => x.Sessions = [link]);
        store.Tick();
        Assert.Single(store.Links);
        store.SetTracked(x => x.Prs = x.Prs.SetItem("PR_1", Pr("PR_1") with { State = PRState.Merged, ClosedAt = fixture.Clock.Now }));
        Later(3500);
        store.Tick();
        Assert.Single(store.Links);  // "resume right after the merge" still works
        Later(200);
        store.Tick();
        Assert.Empty(store.Links);

        store.MutateAutomationFile(x => x.Sessions = [link with { SetAt = fixture.Clock.Now }]);
        store.SetTracked(x => x.Prs = x.Prs.Remove("PR_1"));
        Later(86_000);
        store.Tick();
        Assert.Single(store.Links);
        Later(500);
        store.Tick();
        Assert.Empty(store.Links);
    }

    // MARK: Phone

    [Fact]
    public async Task ThePhoneGetsWhatIsTicked()
    {
        var sent = new FakeTransport(_ => FakeTransport.Reply(200, """{ "id": "m1" }"""));
        fixture.Http = sent;
        var phone = Fixtures.SampleStore(fixture.Seams);
        phone.NtfyToken = "tk_secret_1M";
        phone.Settings = phone.Settings with { NtfyServer = "https://ntfy.example.com", NtfyTopic = "topic_secret_1M", PhoneMine = [EventKind.Comment] };
        phone.Show([Comment(), Comment("B", "PR_3")]);
        for (var i = 0; i < 250 && sent.Requests.Count == 0; i++) await Task.Delay(20);
        var call = Assert.Single(sent.Requests);
        Assert.Equal(("https://ntfy.example.com", "Bearer tk_secret_1M"), (call.Url, call.Header("Authorization")));
        var body = Json.Object(Json.Parse(call.Body!));
        Assert.Equal(("topic_secret_1M", $"{EventKind.Comment.Label}: {Pr("PR_1").Ref.InWords}", 3), (body.Need("topic", Json.Text), body.Need("title", Json.Text), body.Need("priority", Json.Int)));
        Assert.StartsWith($"{Pr("PR_1").Title}\nsam: Looks good\nAccount: Personal\n", body.Need("message", Json.Text), StringComparison.Ordinal);
        Assert.Equal(["pullping", "comment"], Json.Texts(body["tags"]));

        Assert.True(await phone.SendTestPush());
        Assert.Equal(2, sent.Requests.Count);
        phone.Pause(fixture.Clock.Now.Plus(60));
        phone.Show([Comment("C")]);
        await Task.Delay(100);
        Assert.Equal(2, sent.Requests.Count);
        var log = EventLog.File is { } file && File.Exists(file) ? await File.ReadAllTextAsync(file) : "";
        Assert.DoesNotContain("secret_1M", log, StringComparison.Ordinal);
    }
}

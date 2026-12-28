using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>
/// The app's state and everything that changes it, over Core. Used on one thread only, the app's (PORTING.md); after an `await` it is back there.
/// The StateStore does not say when it changes: every change goes through `Mutate`, which reads it again.
///
/// <para>One class in several files with one owner each. This file (part 1): start, clock, reload, the command line's changes, polling, accounts,
/// lists, filters, counts, item actions, undo, reminders, repositories, pause, activity, phone, showing pop-ups for events. `StoreRuns`,
/// `StoreRules`, `Deliveries`, `Delayed`, `ClickedRuns`, `AgentStep` (part 2): everything that starts or follows an agent. `StoreBackground`,
/// `BackgroundRunner` (part 3): background runs and drafts.</para>
///
/// <para>Screens read it and call it; they decide nothing. `Changed` says "look again".</para>
/// </summary>
internal sealed partial class Store : IChanges
{
    // MARK: Outside

    internal INotifications Notifications { get; }
    internal IWindows Windows { get; }
    internal ILauncher Terminals { get; }
    internal ISecretStore Secrets { get; }
    internal IHttp Http { get; }
    internal IClock Clock { get; }
    internal IProcesses Programs { get; }
    /// <summary>The environment that names the live folder and the agents' own files (tests: a test folder).</summary>
    internal IReadOnlyDictionary<string, string> LiveEnvironment { get; }

    /// <summary>null = memory only: demo, pictures, most tests. Accounts and settings are then never written.</summary>
    internal StoreFiles? Places { get; }
    internal bool Persist => Places is not null;

    internal StateStore State { get; }
    /// <summary>Rules and agent hooks, shared with the `pullping` command; memory only when `!Persist`.</summary>
    internal AutomationStore AutomationStore { get; }
    /// <summary>Everything PullPing saw and did; memory only when `!Persist`.</summary>
    internal ActivityLog ActivityLog { get; }
    /// <summary>Where settings and accounts are saved, with the lock the `pullping` command takes too; null when `!Persist` (tests may give one).</summary>
    internal Prefs? Prefs { get; }
    internal UndoStack Undo { get; } = new();
    /// <summary>The Rules page's selection and unsaved edits: kept while the app runs, so another page or a closed window loses none.</summary>
    internal RuleEditing Editing { get; } = new();

    // MARK: State

    // The poller and a renewal of a sign-in read these two from their own threads: values that never change, so only the reference must be the newest.
    private volatile ValueList<Account> accounts;
    private volatile AppSettings settings;
    /// <summary>What is stored is being taken in: nothing to save.</summary>
    private bool loadingPrefs;

    /// <summary>
    /// Saved merged with what is stored (`Account.Merged`, `AppSettings.Merged`): a `pullping accounts|settings` change since the last reload survives the
    /// save, and comes into these with the next reload (`PickUp`).
    /// </summary>
    internal ValueList<Account> Accounts
    {
        get => accounts;
        set => SetAccounts(value);
    }

    /// <summary>False: they could not be saved. They count until the next reload, which takes in what is stored.</summary>
    private bool SetAccounts(ValueList<Account> value)
    {
        var old = accounts;
        if (old == value) return true;
        accounts = value;
        var saved = loadingPrefs || Prefs is null || Tried("accounts not saved", () => Prefs.Save(value, old));
        PruneRepoChoices();
        Touch();
        return saved;
    }

    /// <summary>`store.Settings = store.Settings with { … }`: applied and saved at once.</summary>
    internal AppSettings Settings
    {
        get => settings;
        set
        {
            var old = settings;
            if (old == value) return;
            settings = value;
            if (!loadingPrefs && Prefs is not null) Tried("settings not saved", () => Prefs.Save(value, old));
            Touch();
        }
    }

    internal TrackedState Tracked { get; private set; }
    /// <summary>Read from disk with `Tracked`: a change by the command line shows within one clock tick.</summary>
    internal AutomationFile AutomationFile { get; private set; }
    internal ValueMap<Guid, AccountStatus> Statuses { get; set => Put(ref field, value); } = [];
    internal bool Syncing { get; set => Put(ref field, value); }
    internal bool Offline { get; set => Put(ref field, value); }
    /// <summary>Read again every 30 s, so relative times stay current without a timer per screen.</summary>
    internal DateTimeOffset Now { get; private set => Put(ref field, value); }
    /// <summary>What was dismissed a moment ago: the lists show it with Undo for `JustDismissed.Seconds`.</summary>
    internal JustDismissed? JustDismissed { get; private set => Put(ref field, value); }
    /// <summary>The activity log, oldest first, without pop-up usage lines; the file's copy, updated after each write.</summary>
    internal ValueList<ActivityEntry> Activity { get; private set => Put(ref field, value); } = [];

    /// <summary>Main-window sidebar row as chosen. Read `ListSelection`.</summary>
    internal SidebarItem Selection { get; set => Put(ref field, value); } = new(Scope.All, Filter.NeedsMe);
    /// <summary>Main-window selection; the main window's shortcuts act on it.</summary>
    internal ValueSet<string> SelectedIDs { get; set => Put(ref field, value); } = [];
    /// <summary>The selected item while exactly one is selected (the detail column, auto mark-read); setting it selects only that one.</summary>
    internal string? SelectedID { get => SelectedIDs.Count == 1 ? SelectedIDs.First() : null; set => SelectedIDs = value is null ? [] : [value]; }
    /// <summary>
    /// The lists' Repository choice (`owner/name`, "" = All Repositories): the main window's and the panel's, apart like their account and filter. For the lists
    /// only: counts, dots and pop-ups never follow it. Memory only, so a restart never comes back hiding rows. (Swift's `repoFilter`.)
    /// </summary>
    internal string RepoChoice { get; set => Put(ref field, value); } = "";
    internal string PanelRepoChoice { get; set => Put(ref field, value); } = "";

    /// <summary>The panel's last filter and account (`Scope.Key`; read `PanelScope`), remembered.</summary>
    internal Filter PanelFilter { get; set { if (Put(ref field, value)) Keep(DefaultsKey.PanelFilter, value.Raw()); } }
    internal string PanelAccount { get; set { if (Put(ref field, value)) Keep(DefaultsKey.PanelAccount, value); } } = "";
    /// <summary>The settings page that was open last.</summary>
    internal string SettingsPage { get; set { if (Put(ref field, value)) Keep(DefaultsKey.SettingsTab, value); } } = SettingsPages.Accounts;
    /// <summary>Settings, System Tray, Show in the System Tray.</summary>
    internal bool TrayIconShown { get => trayIconShown; set { if (ShowTray(value)) Keep(DefaultsKey.ShowMenuBarIcon, value); } }
    private bool trayIconShown = true;
    /// <summary>Without saving it: the command line may have written it.</summary>
    private bool ShowTray(bool shown)
    {
        if (!Put(ref trayIconShown, shown)) return false;
        Windows.ShowTrayIcon(shown);
        return true;
    }
    /// <summary>Activity entries after this are new: the sidebar dot and the feed's New section. Set when the feed is left.</summary>
    internal DateTimeOffset ActivitySeenAt { get; set { if (Put(ref field, value)) Keep(DefaultsKey.ActivitySeenAt, value.Since2001()); } }
    /// <summary>Phone notification secrets: in the secret store only. One that could not be read is "" and in `UnreadableSecrets`; reading never writes.</summary>
    internal string NtfyToken { get => ntfyToken; set => SetSecret(ref ntfyToken, Keychain.NtfyTokenService, value); }
    internal string NtfyFallbackURL { get => ntfyFallbackURL; set => SetSecret(ref ntfyFallbackURL, Keychain.NtfyFallbackService, value); }
    private string ntfyToken = "", ntfyFallbackURL = "";
    /// <summary>
    /// `Keychain.NtfyTokenService`, `.NtfyFallbackService`: stored, but not readable here (another Windows user, a copied folder, damage). Enter it again; until
    /// then the stored one stays.
    /// </summary>
    internal ValueSet<string> UnreadableSecrets { get; private set => Put(ref field, value); } = [];

    private void SetSecret(ref string field, string name, string value)
    {
        if (field == value) return;
        Put(ref field, value);
        if (Secrets.Set(name, value)) UnreadableSecrets = UnreadableSecrets.Remove(name);
    }

    private string ReadSecret(string name)
    {
        try { return Secrets.Get(name); }
        catch (Exception e) when (e is CryptographicException or ArgumentException || IsFileTrouble(e))
        {
            EventLog.Error("secrets", $"could not read {name}", e);
            UnreadableSecrets = UnreadableSecrets.Add(name);
            return "";
        }
    }

    /// <param name="places">null = memory only.</param>
    /// <param name="prefs">Tests: preferences of their own beside a memory store.</param>
    internal Store(StateStore state, IReadOnlyList<Account> accounts, AppSettings settings, StoreFiles? places = null, StoreSeams? seams = null, Prefs? prefs = null)
    {
        seams ??= new();
        (Notifications, Windows, Terminals, Secrets) = (seams.Notifications, seams.Windows, seams.Launcher, seams.Secrets);
        (Http, Clock, Programs, LiveEnvironment) = (seams.Http, seams.Clock, seams.Processes, seams.Environment);
        (State, Places, this.accounts, this.settings) = (state, places, accounts.ToValueList(), settings);
        DeliveryClock = () => Clock.Now;
        AutomationStore = new(places?.Automations) { LockWait = TimeSpan.FromSeconds(1) };
        ActivityLog = new(places?.Activity);
        Tracked = atLaunch = state.State;
        launchedAt = Clock.Now;
        AutomationFile = LoadRules() ?? new();
        waitedAtLaunch = AutomationFile.QueuedRuns.Select(x => EventKey(x.Event)).Concat(AutomationFile.WaitingRuns.Concat(AutomationFile.StackRuns).Select(x => EventKey(x.Event))).ToValueSet();
        Now = Clock.Now;
        ActivitySeenAt = Now;
        if (Persist) (ntfyToken, ntfyFallbackURL) = (ReadSecret(Keychain.NtfyTokenService), ReadSecret(Keychain.NtfyFallbackService));
        var stored = prefs ?? (places is null ? null : PullPing.Prefs.File(places.Settings));
        if (stored is not null)
        {
            // Read before `Prefs` is set: nothing is written back.
            PanelFilter = RawValue.Parse<Filter>(stored.Text(DefaultsKey.PanelFilter)) ?? Filter.NeedsMe;
            PanelAccount = stored.Text(DefaultsKey.PanelAccount) ?? "";
            SettingsPage = stored.Text(DefaultsKey.SettingsTab) ?? SettingsPages.Accounts;
            trayIconShown = stored.Flag(DefaultsKey.ShowMenuBarIcon) ?? true;
            if (Json.AsDouble(stored.Get(DefaultsKey.ActivitySeenAt)) is { } at) ActivitySeenAt = Dates.From2001(at);
        }
        Prefs = stored;
    }

    /// <summary>
    /// The running app: the real files, or the example world with `PULLPING_DEMO=1`. It is started already. Throws when a file is there but cannot be read: an
    /// empty one would be written over it.
    /// </summary>
    internal static Store Launch(StoreSeams seams)
    {
        if (Environment.GetEnvironmentVariable("PULLPING_DEMO") == "1")
        {
            // What is typed into its settings is not the user's own.
            var demo = Fixtures.SampleStore(seams with { Secrets = new MemorySecrets() });
            demo.Start();
            _ = demo.ShowDemo();
            return demo;
        }
        var prefs = Prefs.File(StoreFiles.App.Settings);
        var store = new Store(new StateStore(StateStore.DefaultPath), prefs.Accounts, prefs.Settings, StoreFiles.App, seams);
        store.Start();
        return store;
    }

    private async Task ShowDemo()
    {
        await Task.Delay(TimeSpan.FromSeconds(1));
        Show(Fixtures.DemoEvents(this));
    }

    // MARK: Changed

    private readonly SynchronizationContext? loop = SynchronizationContext.Current;
    private bool told;

    /// <summary>Once per turn of the message loop, after any change.</summary>
    public event Action? Changed;

    /// <summary>Something a screen shows changed.</summary>
    private void Touch()
    {
        if (told) return;
        if (loop is null) { Changed?.Invoke(); return; }
        told = true;
        loop.Post(_ => { told = false; Changed?.Invoke(); }, null);
    }

    /// <summary>False: it was that already.</summary>
    private bool Put<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Touch();
        return true;
    }

    // MARK: Files that another program may hold

    private static bool IsFileTrouble(Exception e) => e is IOException or TimeoutException or UnauthorizedAccessException;

    /// <summary>
    /// False, and a line in the log, when a file or its lock stayed busy: nothing was saved, the app goes on, and its next look at the files shows what holds.
    /// </summary>
    private static bool Tried(string what, Action work)
    {
        try
        {
            work();
            return true;
        }
        catch (Exception e) when (IsFileTrouble(e))
        {
            EventLog.Error("store", what, e);
            return false;
        }
    }

    private void Keep(string key, JsonNode? value) { if (Prefs is not null) Tried($"{key} not saved", () => Prefs.Set(key, value)); }

    /// <summary>null: it cannot be read right now.</summary>
    private AutomationFile? LoadRules()
    {
        AutomationFile? file = null;
        Tried("rules not read", () => file = AutomationStore.Load());
        return file;
    }

    // MARK: Start, clock, reload

    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(30);
    private const double Day = 86_400;
    /// <summary>
    /// Files in the data folder that are no news: only the app writes the state, the log grows with every look, and the activity log is read when its list
    /// appears. The live folder is written to by hooks all day.
    /// </summary>
    private static readonly string[] NoNews = ["live", "state.json", "activity.jsonl", "pullping.log", "pullping.log.old"];

    private readonly TrackedState atLaunch;
    private readonly DateTimeOffset launchedAt;
    /// <summary>"item|event" of the runs that waited when PullPing started.</summary>
    private readonly ValueSet<string> waitedAtLaunch;
    private Poller? poller;
    private Timer? clock;
    private FolderWatch? watch;
    private bool stopped;
    private DateTimeOffset activityCompactedAt = Dates.DistantPast;
    /// <summary>The last cleanup of session links: the first tick after launch runs one.</summary>
    private DateTimeOffset sessionCleanupAt = Dates.DistantPast;
    /// <summary>Linked items seen tracked since launch: one that leaves tracking loses its link a day later (`Tick`).</summary>
    private readonly HashSet<string> trackedLinks = new(StringComparer.Ordinal);
    /// <summary>Requests that were carried out but whose file could not be deleted: not a second time.</summary>
    private readonly HashSet<string> applied = new(StringComparer.Ordinal);

    /// <summary>
    /// The poller, the clock (30 s), the watch on the data folder, the compact of the activity log, requests queued while PullPing was not running,
    /// `RecoverRuns` (part 2), `RecoverBackground` (part 3), a reload, then `PumpBackground` (part 3). Swift's order. A memory store gets the clock only. A second
    /// call does nothing.
    /// </summary>
    internal void Start()
    {
        if (clock is not null || stopped) return;
        if (Places is not null)
        {
            // The settings as they are here: a change of the command line is in them a moment later (`PickUp`).
            poller = new(GitHub, State, () => settings, () => (LoadRules() ?? AutomationFile).Automations.RemoveAll(x => !x.Enabled), Clock);
            Syncing = Accounts.Any(x => x.Enabled);
            _ = poller.Start(() => Task.FromResult<IReadOnlyList<Account>>(accounts), report => OnLoop(() => Take(report)));
        }
        clock = new Timer(_ => OnLoop(() => { Step(Tick); return Task.CompletedTask; }), null, TickEvery, TickEvery);
        if (Places is null) return;
        watch = new(Path.GetDirectoryName(Path.GetFullPath(Places.Automations))!, () => Step(PickUp), NoNews);
        Windows.ShowTrayIcon(TrayIconShown);
        CompactActivity();
        Tried("requests not taken in", ApplyRequests);  // queued while PullPing was not running
        Tried("runs not recovered", RecoverRuns);
        mustRecover = true;  // `PumpBackground` does it first
        Reload();
        PumpBackground();
    }

    /// <summary>
    /// Before the app ends: `InterruptBackground` (part 3), the clock and the watch stop, the state is saved. Not while a check is under way: its events are not
    /// handled yet, so the file stays as it was and the next start finds them again.
    /// </summary>
    internal void Stop()
    {
        if (stopped) return;
        stopped = true;
        Tried("background runs not marked as interrupted", InterruptBackground);
        SaveUnsaved();
        Tried("waiting runs not saved", () => SaveKept());  // not saved: the state stays held, and the next start finds their events again
        clock?.Dispose();
        watch?.Dispose();
        _ = poller?.Stop();
        State.Save();
        ActivityLog.Flush();
    }

    /// <summary>What the clock and the watch call: an error in one look is logged, and the next look comes.</summary>
    private void Step(Action look)
    {
        if (stopped) return;
        try { look(); }
        catch (Exception e) { EventLog.Error("store", "a look at what changed failed", e); }
    }

    /// <summary>On the app's thread; the task ends when `work` does, with its error. Once the app has ended nobody runs it, and the task never ends.</summary>
    private Task OnLoop(Func<Task> work)
    {
        if (loop is null || SynchronizationContext.Current == loop) return work();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.Post(async _ =>
        {
            try
            {
                await work();
                done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        }, null);
        return done.Task;
    }

    /// <summary>
    /// The clock. Its steps of the other parts, in Swift's order: after the prune and `PickUp`: `WantsDelayPoll`, `ReleaseStacks`, `LookAtSessions`,
    /// `FollowDeliveries`, `LookAtClicked`, `ConfirmStarts` (part 2).
    /// </summary>
    internal void Tick()
    {
        TimeZoneInfo.ClearCachedData();  // .NET keeps the zone it read first; the PC may have travelled
        var at = Clock.Now;
        if (at.Since(activityCompactedAt) > Day) CompactActivity();
        if (Persist && Settings.SessionCleanup && at.Since(sessionCleanupAt) > Day)
        {
            sessionCleanupAt = at;
            CleanUpSessions();
        }
        Tried("rules not pruned", () => PruneRules(at));
        PickUp();
        SaveUnsaved();
        if (SaveKept() | WantsDelayPoll()) Poll(PollReason.Timer);
        if (Persist && AutomationFile.StackRuns.Count > 0) Tried("stacks not released", () => ReleaseStacks());
        if (Persist) Tried("sessions not looked at", LookAtSessions);
        Tried("deliveries not followed", FollowDeliveries);
        if (ClickedRuns.Count > 0) _ = LookAtClicked();
        if (Persist) Tried("starts not confirmed", ConfirmStarts);
        Remember();
    }

    private void PruneRules(DateTimeOffset at)
    {
        var tracked = Tracked.Prs.Values.ToValueMap(x => SessionCleanup.Key(x.Ref), x => x);
        var open = Tracked.Prs.Values.Where(x => x.State == PRState.Open).Select(x => x.Id).ToValueSet();
        AutomationStore.Mutate(file =>
        {
            AutomationStore.Prune(file, at, open);
            // An hour after merge or close (a "resume right after merge" click still works), or a day after leaving tracking.
            file.Sessions = file.Sessions.RemoveAll(link =>
            {
                var key = SessionCleanup.Key(link.Pr);
                if (tracked.Find(key) is not { } pr) return trackedLinks.Contains(key) && at.Since(link.SetAt) > Day;
                trackedLinks.Add(key);
                return pr.State != PRState.Open && at.Since(pr.ClosedAt ?? at) > 3600;
            });
        });
    }

    /// <summary>Reminders of reviews that wait, Remind Me, and pop-ups that were snoozed, when their time came.</summary>
    private void Remember()
    {
        List<PREvent> due = [], fired = [];
        List<SnoozedPopup> back = [];
        HashSet<string> remind = new(StringComparer.Ordinal);
        var t = Now;
        foreach (var pr in Enabled())
        {
            if (Reminders.IsDue(pr, Settings, Tracked.LastPollAt.Find(pr.AccountID), t, AutomationFile.Automations, AutomationFile.Runs, AccountOf(pr.AccountID)?.Login))
                due.Add(Reminders.EventFor(pr, t));
            if (pr.RemindAt <= t || (pr.SnoozedPopup is not null && (pr.SnoozedUntil ?? Dates.DistantPast) <= t)) remind.Add(pr.Id);
        }
        if (due.Count == 0 && remind.Count == 0) return;  // no save on a quiet tick
        var reminded = due.Select(x => x.PrID).ToValueSet();
        ChangeItems(reminded.Union(remind), pr =>
        {
            if (reminded.Contains(pr.Id)) pr = pr with { LastReminderAt = t };
            if (!remind.Contains(pr.Id)) return pr;
            if (Remind.Fire(ref pr, t) is { } e) fired.Add(e);
            if (Remind.SnoozeBack(ref pr, t) is { } snoozed) back.Add(snoozed);
            return pr;
        });
        Show([.. due, .. fired]);
        foreach (var snoozed in back) Show(snoozed.Events, snoozedAt: snoozed.At);
    }

    /// <summary>What the `pullping` command wrote or queued: on the clock, and at once when the data folder changed.</summary>
    internal void PickUp()
    {
        Tried("settings not read", ReloadPrefs);
        Tried("requests not taken in", ApplyRequests);
        if (Persist && Prefs is not null) Tried("switches not read", () =>
        {
            ShowTray(Prefs.Flag(DefaultsKey.ShowMenuBarIcon) ?? true);
            // For `pullping settings`, which does not ask Windows itself.
            var login = Windows.OpensAtLogin;
            if (Prefs.Flag(DefaultsKey.OpenAtLogin) != login) Prefs.Set(DefaultsKey.OpenAtLogin, login);
        });
        Reload();
        PumpBackground();  // runs queued from the command line, and its cancels
    }

    /// <summary>`pullping pr|repos` changes (`StateRequest`), oldest first, as their menu items do them; each file goes once applied.</summary>
    private void ApplyRequests()
    {
        if (Places is null) return;
        foreach (var (file, request) in StateRequest.Pending(Places.Requests))
        {
            if (applied.Add(file)) Apply(request);
            if (Files.Delete(file)) applied.Remove(file);
        }
    }

    private void Apply(StateRequest request)
    {
        var ids = request.Ids(Tracked);
        switch (request.Action)
        {
            case StateRequest.Actions.Mute or StateRequest.Actions.Unmute: SetMuted(ids, request.Action == StateRequest.Actions.Mute); break;
            case StateRequest.Actions.Snooze: if (Snooze.Of(request.Snooze) is { } option) SnoozeItems(ids, option); break;
            case StateRequest.Actions.Dismiss or StateRequest.Actions.Undismiss: SetDismissed(ids, request.Action == StateRequest.Actions.Dismiss); break;
            case StateRequest.Actions.Read: MarkRead(ids); break;
            case StateRequest.Actions.MuteRepo or StateRequest.Actions.UnmuteRepo: SetReposMuted([request.Target], request.Action == StateRequest.Actions.MuteRepo); break;
            case StateRequest.Actions.OpenAtLogin: if (request.Target is "on" or "off") Windows.OpensAtLogin = request.Target == "on"; break;
        }
    }

    /// <summary>`pullping accounts|settings` changes, and what follows from them. A step of `PickUp`.</summary>
    private void ReloadPrefs()
    {
        if (Prefs is null) return;
        var before = Settings;
        var stored = Prefs.Locked(() => (Settings: Prefs.Get(DefaultsKey.Settings), Accounts: Prefs.Get(DefaultsKey.Accounts)));
        loadingPrefs = true;
        // What can't be read changes nothing: `Prefs.Settings` would give the defaults instead.
        try { if (stored.Settings is { } one) Settings = AppSettings.FromJson(one); } catch (DecodeException) { }
        try { if (stored.Accounts is { } all) Accounts = Json.List(all, Account.FromJson); } catch (DecodeException) { }
        loadingPrefs = false;
        // What the Settings window does besides, when one of these changes there.
        if (before.ActivityDays != Settings.ActivityDays) CompactActivity();
        if (before.CountBotIssues != Settings.CountBotIssues) ApplyBotIssues();
        if (before.EverythingRepos != Settings.EverythingRepos || before.EverythingInMine != Settings.EverythingInMine) ApplyLevels();
        static object Watch(AppSettings s) => (s.TrackIssues, s.WatchOwnedIssues, s.TrackPullRequests, s.TrackDiscussions, s.WatchedIssueRepos, s.ExcludedIssueRepos);
        if (!Watch(before).Equals(Watch(Settings))) Refresh();
    }

    internal void Reload()
    {
        Tracked = State.State;
        AutomationFile = LoadRules() ?? AutomationFile;
        Tried("waiting runs not dropped", () => { if (DropCancelledDelays()) AutomationFile = LoadRules() ?? AutomationFile; });
        Now = Clock.Now;
        PruneRepoChoices();
        Notifications.RefreshDelayed();
        Tried("no notice of a new rule", NoticeCLIAutomations);
        Tried("no notice of Background Runs", NoticeCLIBackground);
        Touch();
    }

    internal void Mutate(Action<TrackedState> body)
    {
        State.Update(body);
        Reload();
    }

    /// <summary>Items that are gone are left out.</summary>
    private void ChangeItems(IEnumerable<string> ids, Func<TrackedPR, TrackedPR> change) => Mutate(state =>
        state.Prs = state.Prs.SetItems(ids.Select(x => state.Prs.Find(x)).OfType<TrackedPR>().Select(x => KeyValuePair.Create(x.Id, change(x))).ToList()));

    /// <summary>The example world and pictures only.</summary>
    internal void SetTracked(Action<TrackedState> body) => Mutate(body);

    // MARK: Derived

    internal ValueSet<Guid> EnabledIDs => Accounts.Where(x => x.Enabled).Select(x => x.Id).ToValueSet();

    /// <summary>Items of enabled accounts in `Attention.Sorted` order.</summary>
    internal ValueList<TrackedPR> Prs => Attention.Sorted([.. Enabled()], Settings.BadgeReasons);
    private IEnumerable<TrackedPR> Enabled()
    {
        var enabled = EnabledIDs;
        return Tracked.Prs.Values.Where(x => enabled.Contains(x.AccountID));
    }

    /// <summary>The tray icon's number (Settings, System Tray).</summary>
    internal int BadgeCount => Attention.BadgeCount([.. Tracked.Prs.Values], EnabledIDs, Settings.BadgeMode, Settings.BadgeReasons);
    /// <summary>"2 to review · 1 ready to merge": the tray icon's words (the panel's header takes its segment's).</summary>
    internal string Breakdown => Attention.Breakdown(Prs, Settings.BadgeReasons);
    internal bool IsPaused => Settings.IsPaused(Now);

    /// <param name="repo">Only that repository (`ActiveRepo`); null = all.</param>
    internal ValueList<TrackedPR> PrsIn(Scope scope, Filter filter, string? repo = null) =>
        Prs.Where(x => scope.Matches(x) && filter.Matches(x, Settings.BadgeReasons) && RepoFilter.Matches(x.Repo, repo)).ToValueList();

    /// <summary>The Repository choices: the repositories of every tracked item in the scope (closed, muted and dismissed ones too).</summary>
    internal ValueList<string> ReposIn(Scope scope) => RepoFilter.Repos(Enabled().Where(scope.Matches));

    /// <summary>A stored Repository choice in the scope's spelling; null (All Repositories) when the scope has no such repository.</summary>
    internal string? ActiveRepo(string stored, Scope scope) => stored.Length == 0 ? null : RepoFilter.Active(stored, ReposIn(scope));

    /// <summary>
    /// A Repository choice no enabled account tracks any more goes back to All Repositories, so a new item there weeks later does not narrow the list again on
    /// its own. A scope switch keeps it (another account may still have it).
    /// </summary>
    private void PruneRepoChoices()
    {
        if (RepoChoice.Length == 0 && PanelRepoChoice.Length == 0) return;
        var all = ReposIn(Scope.All);
        if (RepoChoice.Length > 0 && RepoFilter.Active(RepoChoice, all) is null) RepoChoice = "";
        if (PanelRepoChoice.Length > 0 && RepoFilter.Active(PanelRepoChoice, all) is null) PanelRepoChoice = "";
    }

    /// <summary>
    /// The scope's indicators by bucket (enabled accounts only): read rows with `Filter.SignalOf`, a whole scope with `SignalOf(scope)`. In the app the number
    /// always means "need you", whatever the tray icon's count shows.
    /// </summary>
    internal ValueMap<Bucket, Signal> SignalsIn(Scope scope) => Attention.Signals(Enabled().Where(scope.Matches), Now, Settings.BadgeReasons);
    internal Signal SignalOf(Scope scope) => SignalsIn(scope).Values.Aggregate(new Signal(), (a, b) => a + b);

    /// <summary>Items new in any enabled account: the tray icon's dot and its "N new".</summary>
    internal int NewCount => Enabled().Count(x => Attention.LightsDot(x, Settings.Updates, Now));
    /// <summary>The dot is on, and the count isn't All unread (that number already counts unread).</summary>
    internal bool MenuBarDot => Settings.MenuBarDot && Settings.BadgeMode != BadgeMode.AllUnread;

    /// <summary>The tray icon and its tooltip.</summary>
    internal (TrayLook Look, string Tip) Tray
    {
        get
        {
            int? needs = Settings.BadgeMode == BadgeMode.Off ? null : BadgeCount;
            var fresh = MenuBarDot ? NewCount : 0;
            return (TrayLook.Of(needs, fresh > 0, HasError, Offline),
                TrayLook.Tip(needs, Settings.BadgeMode == BadgeMode.NeedsMe ? Breakdown : null, fresh, HasError, Offline, IsPaused ? Settings.PausedUntil : null));
        }
    }

    /// <summary>The sidebar row the list shows: per-account layout has no All Accounts rows, a removed account falls back.</summary>
    internal SidebarItem ListSelection => Selection with { Scope = Resolved(Selection.Scope) };
    /// <summary>The panel's scope from `PanelAccount`.</summary>
    internal Scope PanelScope => Resolved(Guid.TryParse(PanelAccount, out var id) ? new(id) : Scope.All);
    private Scope Resolved(Scope scope) => scope.Account is { } id && AccountOf(id) is not null ? scope
        : Settings.InboxLayout == InboxLayout.PerAccount && Accounts.Count > 0 ? new(Accounts[0].Id) : Scope.All;

    internal bool MultiAccount => Accounts.Count > 1;
    internal DateTimeOffset? LastPollAt
    {
        get
        {
            var enabled = EnabledIDs;
            var all = Tracked.LastPollAt.Where(x => enabled.Contains(x.Key)).Select(x => x.Value).ToList();
            return all.Count == 0 ? null : all.Max();
        }
    }
    internal TrackedPR? SelectedPR => SelectedID is { } id ? Tracked.Prs.Find(id) : null;
    internal ValueList<Account> ErrorAccounts => Accounts.Where(x => x.Enabled && Statuses.Find(x.Id)?.IsError == true).ToValueList();
    internal bool HasError => ErrorAccounts.Count > 0;
    /// <summary>Enabled accounts that have never finished a poll.</summary>
    internal ValueList<Account> FirstSync => Accounts.Where(x => x.Enabled && !Tracked.LastPollAt.ContainsKey(x.Id)).ToValueList();
    /// <summary>The scope has activity after `ActivitySeenAt`.</summary>
    internal bool HasNewActivity(Scope scope) => (Activity.LastOrDefault(scope.Matches)?.At ?? Dates.DistantPast) > ActivitySeenAt;

    /// <summary>Swift's `account(_:)`.</summary>
    internal Account? AccountOf(Guid id) => Accounts.FirstOrDefault(x => x.Id == id);
    /// <summary>"Work", only with more than one account. (Swift's `login(for:)`.)</summary>
    internal string? NameFor(TrackedPR pr) => MultiAccount ? AccountOf(pr.AccountID)?.DisplayName : null;

    /// <summary>The main window's second line.</summary>
    internal string Freshness
    {
        get
        {
            if (Syncing) return "Syncing…";
            var age = LastPollAt is { } at ? Ages.RelativeAge(at, Now) : null;
            return Offline ? age is null ? "Offline" : $"Offline — showing data from {age}" : age is null ? "Not updated yet" : $"Updated {age}";
        }
    }

    // MARK: Polling

    /// <summary>Every request to GitHub as one of the accounts goes through this. Renewed tokens are saved only for an account that is still there.</summary>
    internal GitHubAccess GitHub => github ??= GitHubAccess.Stored(Secrets, Http, Prefs, account => accounts.All(x => x.Id != account.Id));
    private GitHubAccess? github;

    internal void Refresh() => Poll(PollReason.Manual);
    internal void Poll(PollReason reason)
    {
        if (poller is null || stopped) return;
        Syncing = true;
        _ = PollNow(poller, reason);
    }

    private async Task PollNow(Poller poller, PollReason reason)
    {
        var hold = State.Hold();
        try { await Take(await poller.PollAll(Accounts, reason)); }
        catch (Exception e)
        {
            EventLog.Error("store", "a check failed", e);
            Syncing = false;
        }
        finally { hold.Dispose(); }
    }

    /// <summary>
    /// `Handle` for a check of the poller or of this class; the state is held until it is done. It never ends once the app stops: the hold then stays, or events
    /// nobody handled would be saved as seen. An error costs this report, not the checks after it.
    /// </summary>
    private async Task Take(PollReport report)
    {
        if (stopped) await new TaskCompletionSource().Task;
        try { await Handle(report); }
        catch (Exception e) { EventLog.Error("store", "a check was not handled", e); }
    }

    /// <summary>The PC goes to sleep (true) or wakes up: then it asks at once.</summary>
    internal void SetPaused(bool paused)
    {
        if (poller is null) return;
        _ = poller.SetPaused(paused);
        if (!paused) Poll(PollReason.Wake);
    }

    /// <summary>The network came back: it asks at once.</summary>
    internal void NetworkBack() => _ = poller?.NetworkBack();
    /// <summary>No request until it is back.</summary>
    internal void NetworkLost() => _ = poller?.NetworkLost();

    /// <summary>
    /// What a check of GitHub brought. The steps between "part 2" and "part 2 end" start agents; the state is on disk only after the runs that follow from
    /// this report are, so a crash in between brings the same events again.
    /// </summary>
    internal async Task Handle(PollReport report)
    {
        Syncing = false;
        Offline = report.Offline;
        Statuses = Statuses.SetItems(report.Results.Select(x => KeyValuePair.Create(x.Key, x.Value.Status)));
        Reload();
        var plan = RunPlan.Nothing;
        try
        {
            // part 2
            Tried("waiting runs not saved", () => SaveKept());
            var resumed = ResumeWaiting();
            var missed = report.Offline ? [] : CatchUpRuns(report.Events, resumed);
            plan = await PlanRuns(report, resumed, missed);
            StartPlanned(plan);
            ForgetWithdrawn();
            // part 2 end
        }
        catch (Exception e) when (IsFileTrouble(e)) { EventLog.Error("store", "the runs of a check were not saved", e); }  // its pop-ups still show
        // Before the new events: a pop-up about a review that already happened goes first.
        Notifications.DropStaleReviews(Tracked.Prs);
        // A new item's seeded history stays out of pop-ups and the activity log. Own events go on: `Show` logs them and shows one only when an
        // automation offers to run on it ("when I merge it, …").
        Show([.. report.Events.Where(x => x.Seeded != true), .. plan.Replay], plan.Offers, replayed: plan.Replay);
    }

    /// <summary>
    /// Groups by item, drops own, activity-only, off, muted, snoozed, paused (`ActivityEntry.Quiets`), one pop-up per item, one sound per batch. A pop-up's style is
    /// its reasons' (`Notify.Reason`). Phone messages go out per event. Every event goes to the activity log with what happened to it.
    /// </summary>
    /// <param name="offers">Ask-mode automations: Run buttons, and the pop-up is an alert whatever the reason's style. Handle with Agent adds its buttons after them, without that.</param>
    /// <param name="snoozedAt">A pop-up snoozed from the pop-up, coming back with what it showed: no phone message or activity line again.</param>
    /// <param name="replayed">Events pushed and logged on an earlier poll (a queued run back as an offer): pop-up only.</param>
    internal void Show(IReadOnlyList<PREvent> events, IReadOnlyList<AutomationMatcher.Match>? offers = null, DateTimeOffset? snoozedAt = null, IReadOnlyList<PREvent>? replayed = null)
    {
        offers ??= [];
        var t = Clock.Now;
        var old = (replayed ?? []).Select(x => (x.PrID, x.Id)).ToHashSet();
        bool IsNew(PREvent e) => !old.Contains((e.PrID, e.Id));
        if (snoozedAt is null) Push(events.Where(IsNew), t);
        var shown = false;
        List<ActivityEntry> logged = [];
        foreach (var group in events.GroupBy(x => x.PrID, StringComparer.Ordinal).OrderBy(x => x.Max(e => e.At)))
        {
            if (Tracked.Prs.Find(group.Key) is not { } pr || !EnabledIDs.Contains(pr.AccountID)) continue;
            var prOffers = offers.Where(x => x.Pr.Id == pr.Id).ToValueList();
            var looked = group.Select(e => (Event: e, Quiet: ActivityEntry.Quiets.Reason(e, pr, Settings, prOffers.Any(x => x.Event.Id == e.Id), t))).ToList();
            var asking = looked.Where(x => x.Quiet is null).Select(x => x.Event).ToValueList();
            var alert = prOffers.Count > 0 || asking.Any(x => StyleOf(x, pr) == NotificationStyle.Alert);
            if (snoozedAt is null)
                logged.AddRange(looked.Where(x => IsNew(x.Event)).Select(x => ActivityEntry.OfEvent(x.Event, pr, AccountOf(pr.AccountID)?.Login ?? "",
                    x.Quiet is not null ? ActivityEntry.Panels.NotShown : alert ? ActivityEntry.Panels.Alert : ActivityEntry.Panels.Banner, x.Quiet,
                    Settings.PushesToPhone(x.Event, pr, t), Settings.Updates, t)));
            if (asking.Count == 0) continue;
            var (actions, waiting) = AgentButtons(pr, asking, prOffers, t);
            Notifications.Show(new(pr, asking, alert, NameFor(pr), Settings.AutoHideSeconds, actions, snoozedAt, waiting));
            shown = true;
        }
        if (shown && Settings.PlaySound) Windows.PlaySound();
        Record(logged);
    }

    /// <summary>What its reason is set to; an alert for one without (an own event with an offer).</summary>
    private NotificationStyle StyleOf(PREvent e, TrackedPR pr) => Notify.Reason(e, pr, Settings.Updates) is { } reason ? Settings.NeedStyle(reason) : NotificationStyle.Alert;

    private NtfyConfig Phone => new(Settings.NtfyServer, Settings.NtfyTopic, NtfyToken, NtfyFallbackURL);

    /// <summary>
    /// One message per event that is ticked for the phone, whatever its pop-up's style. One whose reason is Alert (Settings, Notifications) goes out at
    /// priority 4, the rest at 3.
    /// </summary>
    private void Push(IEnumerable<PREvent> events, DateTimeOffset now)
    {
        foreach (var e in events)
        {
            if (Tracked.Prs.Find(e.PrID) is not { } pr || !EnabledIDs.Contains(pr.AccountID) || !Settings.PushesToPhone(e, pr, now)) continue;
            _ = SendPush(new($"{e.Kind.Label}: {pr.Ref.InWords}",
                pr.Title + "\n" + (e.Summary.Length == 0 ? e.Line : $"{e.Actor}: {e.Summary}") + (NameFor(pr) is { } name ? $"\nAccount: {name}" : ""),
                Notify.Reason(e, pr, Settings.Updates) is { } reason && Settings.NeedStyle(reason) == NotificationStyle.Alert ? 4 : 3, [e.Kind.Raw()], pr.Url, "pr-event"));
        }
    }

    /// <summary>Off the app's thread, with the settings of now.</summary>
    private Task<bool> SendPush(Ntfy.Message message)
    {
        var (config, http) = (Phone, Http);
        return Task.Run(() => Ntfy.Send(message, config, http));
    }

    /// <summary>Settings, Phone. False: it could not be sent.</summary>
    internal Task<bool> SendTestPush() => SendPush(new("PullPing", "Phone notifications work.", 3, ["white_check_mark"], null, "test"));

    /// <summary>null resumes. Covers pop-ups, phone messages and reminders.</summary>
    internal void Pause(DateTimeOffset? until) => Settings = Settings with { PausedUntil = until };

    /// <summary>Count issues opened by bots was switched: what is tracked follows at once, without asking GitHub.</summary>
    internal void ApplyBotIssues()
    {
        State.CountBotIssues(Settings.CountBotIssues);
        Reload();
    }

    /// <summary>A repository's level changed: its items follow at once (the dot), without asking GitHub.</summary>
    internal void ApplyLevels()
    {
        State.ApplyLevels(Settings, Accounts.Select(x => x.Login));
        Reload();
    }

    // MARK: Activity

    /// <summary>Adds to the activity log; `Activity` follows once written. (Pop-up usage, `Kinds.Action`, is for `pullping analytics` only and never in `Activity`.)</summary>
    internal void Record(IReadOnlyList<ActivityEntry> entries) => ActivityLog.Append(entries, Took);
    private void Took(ValueList<ActivityEntry> all)
    {
        void Set() => Activity = all.RemoveAll(x => x.Kind == ActivityEntry.Kinds.Action);
        if (loop is null) Set();
        else loop.Post(_ => Set(), null);  // it comes from the log's own thread
    }

    /// <summary>Reads the activity log again (`pullping run` appends too) and drops what is past Keep activity for. At launch, daily, and when the Activity list appears.</summary>
    internal void CompactActivity()
    {
        activityCompactedAt = Clock.Now;
        ActivityLog.Compact(Settings.ActivityDays, activityCompactedAt, Took);
    }

    // MARK: Item actions

    /// <summary>In the browser; it is read then and its pop-up goes.</summary>
    internal void Open(string id)
    {
        if (Tracked.Prs.Find(id) is not { } pr) return;
        Windows.Open(pr.Url);
        MarkRead([id]);
        Notifications.Dismiss(id);
    }

    /// <summary>A selection: more than 10 asks first (Ctrl+A then Enter would open every tracked item).</summary>
    internal async Task Open(ValueSet<string> ids)
    {
        if (ids.Count > 10 && !await Windows.Confirm($"Open {ids.Count} items in your browser?", "They will also be marked read.", "Open")) return;
        foreach (var id in ids) Open(id);
    }

    internal void MarkRead(ValueSet<string> ids)
    {
        var t = Clock.Now;
        ChangeItems(ids, pr => { Attention.MarkRead(ref pr, t); return pr; });
    }
    internal void MarkUnread(ValueSet<string> ids) => ChangeItems(ids, pr => { Attention.MarkUnread(ref pr); return pr; });
    internal void MarkAllRead() => MarkRead(Tracked.Prs.Keys.ToValueSet());
    internal bool AnyUnread(ValueSet<string> ids) => ids.Any(x => Tracked.Prs.Find(x) is { } pr && Attention.Unread(pr) > 0);
    /// <summary>Mark as Read while any is unread, else Mark as Unread.</summary>
    internal void ToggleRead(ValueSet<string> ids) { if (AnyUnread(ids)) MarkRead(ids); else MarkUnread(ids); }
    internal string ReadTitle(ValueSet<string> ids) => ids.Count == 0 || AnyUnread(ids) ? "Mark as Read" : "Mark as Unread";

    /// <summary>Every one has the flag (Unmute, Bring Back); false for none.</summary>
    internal bool All(ValueSet<string> ids, Func<TrackedPR, bool> flag) => ids.Count > 0 && ids.All(x => Tracked.Prs.Find(x) is { } pr && flag(pr));

    /// <summary>
    /// Remind Me; null clears. Setting one marks the items read (a "later" gesture; it also ends a reminder that is due now) and dismisses their pop-ups.
    /// Clearing leaves the read state alone.
    /// </summary>
    internal void SetReminder(ValueSet<string> ids, DateTimeOffset? at)
    {
        var t = Clock.Now;
        ChangeItems(ids, pr =>
        {
            pr = pr with { RemindAt = at };
            if (at is not null) Attention.MarkRead(ref pr, t);
            return pr;
        });
        if (at is not null) DismissPopups(ids);
    }
    private void DismissPopups(IEnumerable<string> ids) { foreach (var id in ids) Notifications.Dismiss(id); }
    /// <summary>Remind Me, Custom…: on the main window, also from the panel.</summary>
    internal void AskReminder(ValueSet<string> ids) => Windows.AskReminder(ids);

    internal void SetMuted(ValueSet<string> ids, bool muted)
    {
        // Unmuted by hand: no longer the repository's mute.
        ChangeItems(ids, pr => pr with { Muted = muted, MutedByRepo = muted && pr.MutedByRepo });
        if (muted) DismissPopups(ids);
    }
    /// <summary>The selection's repositories, sorted. (Swift's `repos(of:)`.)</summary>
    internal ValueList<string> ReposOf(ValueSet<string> ids) => RepoFilter.Repos(ids.Select(x => Tracked.Prs.Find(x)).OfType<TrackedPR>());
    /// <summary>Every repository of the selection is muted; false for none.</summary>
    internal bool ReposMuted(ValueSet<string> ids) => ReposOf(ids) is { Count: > 0 } repos && repos.All(x => RepoMute.IsMuted(x, Tracked.MutedRepos));
    internal string RepoMuteTitle(ValueSet<string> ids) => RepoMute.Title(ReposOf(ids), ReposMuted(ids));
    /// <summary>Mutes the selection's repositories while any is not muted, else unmutes them (what `RepoMuteTitle` says).</summary>
    internal void ToggleReposMuted(ValueSet<string> ids) => SetReposMuted(ReposOf(ids).ToValueSet(), !ReposMuted(ids));
    /// <summary>
    /// In one change, so a poll running meanwhile can't undo half of it. Undo puts back exactly the items it changed; muting skips repositories already muted,
    /// so its Undo never unmutes an earlier mute.
    /// </summary>
    internal void SetReposMuted(ValueSet<string> repos, bool muted, ValueSet<string>? only = null)
    {
        if (muted) repos = repos.Where(x => !RepoMute.IsMuted(x, Tracked.MutedRepos)).ToValueSet();
        if (repos.Count == 0) return;
        ValueSet<string> changed = [];
        Mutate(state => { changed = muted ? RepoMute.Mute(repos, state, only) : RepoMute.Unmute(repos, state); });
        if (muted) DismissPopups(changed);
        Undo.Register(muted ? "Mute Repository" : "Unmute Repository", () => SetReposMuted(repos, !muted, muted ? null : changed));
    }
    /// <summary>Settings, Repositories: sorted, each in a tracked item's spelling when there is one.</summary>
    internal ValueList<string> MutedRepos
    {
        get
        {
            var known = RepoFilter.Repos(Tracked.Prs.Values);
            return (Tracked.MutedRepos ?? []).Select(x => RepoFilter.Active(x, known) ?? x).OrderBy(x => x.ToLowerInvariant(), StringComparer.Ordinal).ToValueList();
        }
    }

    /// <summary>Quiet until then. (Swift's `snooze`.)</summary>
    internal void SnoozeItems(ValueSet<string> ids, Snooze option)
    {
        var until = option.Until(Clock.Now);
        ChangeItems(ids, pr => pr with { SnoozedUntil = until });
        DismissPopups(ids);
    }
    /// <summary>
    /// A pop-up's Snooze: it hides now. A time also silences the item until then and keeps what the pop-up showed, so the same pop-up comes back then
    /// (`Tick`); null (When it changes) only hides it, and the next update notifies as usual.
    /// </summary>
    internal void SnoozePopup(string id, Snooze? option, ValueList<PREvent> events)
    {
        var t = Clock.Now;
        if (option is { } time) ChangeItems([id], pr => pr with { SnoozedUntil = time.Until(t), SnoozedPopup = events.Count == 0 ? null : new(t, events) });
        Notifications.Dismiss(id);
    }

    /// <summary>
    /// Dismiss: out of every list but Muted &amp; Dismissed and out of every count until something new happens on it by someone else
    /// (`Attention.BringsBack`); its pop-up closes. The lists offer Undo for a moment (`JustDismissed`), Ctrl+Z later.
    /// </summary>
    internal void SetDismissed(ValueSet<string> ids, bool dismissed)
    {
        var before = ids.Select(x => Tracked.Prs.Find(x)).OfType<TrackedPR>().Where(x => x.Hidden != dismissed).ToValueList();
        if (before.Count == 0) return;
        var t = Clock.Now;
        ChangeItems(before.Select(x => x.Id), pr =>
        {
            if (dismissed) Attention.Dismiss(ref pr, t); else pr = pr with { Hidden = false };
            return pr;
        });
        if (dismissed) DismissPopups(before.Select(x => x.Id));
        Undo.Register(dismissed ? "Dismiss" : "Bring Back", () => { if (dismissed) Undismiss(before); else SetDismissed(ids, true); });
        JustDismissed = dismissed ? new(before) : null;
        if (JustDismissed is { } notice) _ = EndNotice(notice);
    }

    private async Task EndNotice(JustDismissed notice)
    {
        await Task.Delay(TimeSpan.FromSeconds(JustDismissed.Seconds));
        if (JustDismissed?.Id == notice.Id) JustDismissed = null;
    }

    /// <summary>Undo of a Dismiss: back in the lists, unread again where it was.</summary>
    internal void Undismiss(ValueList<TrackedPR> before)
    {
        var was = before.ToValueMap(x => x.Id, x => x);
        ChangeItems(was.Keys, pr => pr with { Hidden = false, LastReadAt = was[pr.Id].LastReadAt, MarkedUnread = was[pr.Id].MarkedUnread });
        JustDismissed = null;
        Undo.Register("Dismiss", () => SetDismissed(was.Keys.ToValueSet(), true));
    }
    /// <summary>The button's words: what it means for an item that waits for my reply, else Dismiss.</summary>
    internal string DismissTitle(ValueSet<string> ids)
    {
        if (All(ids, x => x.Hidden)) return "Bring Back";
        var prs = ids.Select(x => Tracked.Prs.Find(x)).OfType<TrackedPR>().ToList();
        return prs.Count > 0 && prs.All(x => Attention.NeedReasonOf(x, Settings.BadgeReasons) == NeedReason.WaitingReply) ? "No Reply Needed" : "Dismiss";
    }
    /// <summary>Its tooltip: when the item comes back.</summary>
    internal string DismissHelp(ValueSet<string> ids, string? key = null) => DismissTitle(ids) switch
    {
        "Bring Back" => "Bring it back into its lists now",
        "No Reply Needed" => "No reply needed: it leaves Needs Me until someone else writes again",
        _ => "Dismiss: it leaves Needs Me until someone else does something new on it",
    } + (key is null ? "" : $" ({key})");
    internal void ToggleDismissed(ValueSet<string> ids)
    {
        var back = All(ids, x => x.Hidden);
        SetDismissed(ids, !back);
        Windows.Announce(back ? "Back in its lists" : "Dismissed. Ctrl+Z brings it back");  // the row just goes
    }
    internal DismissStep DismissStepOf(TrackedPR pr) =>
        new(DismissTitle([pr.Id]), DismissHelp([pr.Id], Settings.SingleKeyShortcuts ? "D" : null), pr.Hidden, new($"dismiss|{pr.Id}", () => ToggleDismissed([pr.Id])));

    /// <summary>Main-window selection from outside (Ctrl+Enter, links): switches the sidebar when the item isn't in the current list.</summary>
    internal void Reveal(string id)
    {
        SelectedID = id;
        if (Tracked.Prs.Find(id) is not { } pr) return;
        // The Repository choice must not hide it either; compared as stored: the sidebar may switch to a scope that has it.
        if (!RepoFilter.Matches(pr.Repo, RepoChoice.Length == 0 ? null : RepoChoice)) RepoChoice = "";
        var list = ListSelection;
        if (!list.Activity && list.Scope.Matches(pr) && list.Filter.Matches(pr, Settings.BadgeReasons)) return;
        Selection = new(Settings.InboxLayout == InboxLayout.Unified ? Scope.All : new(pr.AccountID), Filter.Home(pr));
    }
    /// <summary>The main window, with this item selected.</summary>
    internal void ShowInWindow(string id)
    {
        Reveal(id);
        Windows.ShowMain();
    }
    /// <summary>The main window's activity log (All Accounts, or the first account with the per-account layout).</summary>
    internal void ShowActivity()
    {
        Selection = new(Scope.All, Filter.NeedsMe, Activity: true);
        Windows.ShowMain();
    }

    /// <summary>Removes the rows and ignores the ids; Undo puts them back.</summary>
    internal void StopTracking(ValueSet<string> ids)
    {
        var removed = ids.Select(x => Tracked.Prs.Find(x)).OfType<TrackedPR>().ToValueList();
        if (removed.Count == 0) return;
        Mutate(state =>
        {
            state.Prs = state.Prs.Filter((id, _) => !ids.Contains(id));
            state.IgnoredIDs = state.IgnoredIDs.Union(removed.Select(x => x.Id));
        });
        SelectedIDs = SelectedIDs.Except(ids);
        DismissPopups(ids);
        Undo.Register("Stop Tracking", () => Restore(removed));
    }

    private void Restore(ValueList<TrackedPR> prs)
    {
        Mutate(state =>
        {
            state.Prs = state.Prs.SetItems(prs.Select(x => KeyValuePair.Create(x.Id, x)));
            state.IgnoredIDs = state.IgnoredIDs.Except(prs.Select(x => x.Id));
        });
        Undo.Register("Stop Tracking", () => StopTracking(prs.Select(x => x.Id).ToValueSet()));
    }

    internal int IgnoredCount => Tracked.IgnoredIDs.Count;
    internal void ResetIgnored()
    {
        var ignored = Tracked.IgnoredIDs;
        Mutate(state => { state.IgnoredIDs = []; });
        Undo.Register("Reset Ignored Pull Requests", () => Mutate(state => { state.IgnoredIDs = state.IgnoredIDs.Union(ignored); }));
    }

    // MARK: Accounts

    /// <summary>Stores the token (and a Sign in with GitHub refresh token), then polls the new account (its first sync is silent). null = added; else why not, and nothing was added.</summary>
    internal string? AddAccount(Viewer viewer, string token, string refreshToken, AuthKind kind, string? clientID)
    {
        var account = new Account(viewer.Login, avatarURL: viewer.AvatarURL, authKind: kind, clientID: clientID);
        var before = Accounts;
        if (!Secrets.Set(account.TokenService, token) || !Secrets.Set(account.RefreshService, refreshToken) || !SetAccounts(before.Add(account)))
        {
            accounts = before;
            Secrets.Set(account.TokenService, "");
            Secrets.Set(account.RefreshService, "");
            Touch();
            return Words.Pc("Could not save the GitHub sign-in to the keychain.");
        }
        Statuses = Statuses.SetItem(account.Id, viewer.Status);
        Poll(PollReason.AccountAdded);
        return null;
    }
    /// <summary>Label and the on switch.</summary>
    internal void ChangeAccount(Guid id, Func<Account, Account> change) => Accounts = Accounts.Select(x => x.Id == id ? change(x) : x).ToValueList();
    /// <summary>Deletes the secrets and the account's tracked items.</summary>
    internal void RemoveAccount(Guid id)
    {
        if (AccountOf(id) is not { } account) return;
        var before = Accounts;
        if (!SetAccounts(before.RemoveAll(x => x.Id == id)))  // first: a renewed sign-in is saved only for an account that is still there
        {
            accounts = before;  // still stored, so it would come back, and then without its sign-in
            Touch();
            Windows.Beep();
            return;
        }
        Secrets.Set(account.TokenService, "");
        Secrets.Set(account.RefreshService, "");
        Statuses = Statuses.Remove(id);
        Mutate(state =>
        {
            state.Prs = state.Prs.Filter((_, pr) => pr.AccountID != id);
            state.BaselinedAccounts = state.BaselinedAccounts.Remove(id);
            state.LastPollAt = state.LastPollAt.Remove(id);
            state.WatchedSince = state.WatchedSince?.Remove(id);  // its patterns no longer mark other accounts' issues watched
            state.DiscussionsSince = state.DiscussionsSince?.Remove(id);
            state.PullsSince = state.PullsSince?.Remove(id);
        });
    }
}

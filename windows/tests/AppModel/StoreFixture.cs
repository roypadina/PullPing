namespace PullPing.Tests;

/// <summary>Writes down what `Store` asks the pop-ups for.</summary>
internal sealed class FakeNotifications : INotifications
{
    internal sealed record NoteCall(string Title, string Text, Guid Id, ValueList<PanelAction> Actions);

    internal List<PopupRequest> Shown { get; } = [];
    internal List<NoteCall> Notes { get; } = [];
    internal List<(string PrID, RunLine Line)> Runs { get; } = [];
    internal List<(string PrID, ValueList<PanelAction> Actions)> Replaced { get; } = [];
    internal List<string> Dismissed { get; } = [];
    internal int Refreshes { get; private set; }
    internal int StaleLooks { get; private set; }
    internal int AllDismissed { get; private set; }
    /// <summary>The items with a pop-up on screen: a run line lands only on one of these. Tests set it.</summary>
    internal HashSet<string> OnScreen { get; } = new(StringComparer.Ordinal);

    public void Show(PopupRequest popup) => Shown.Add(popup);
    public void Note(string title, string text, Guid id, ValueList<PanelAction> actions) => Notes.Add(new(title, text, id, actions));
    public bool SetRun(string prID, RunLine line) { Runs.Add((prID, line)); return OnScreen.Contains(prID); }
    public void ReplaceHandlerActions(string prID, ValueList<PanelAction> actions) => Replaced.Add((prID, actions));
    public void RefreshDelayed() => Refreshes++;
    public void DropStaleReviews(IReadOnlyDictionary<string, TrackedPR> prs) => StaleLooks++;
    public void Dismiss(string prID) => Dismissed.Add(prID);
    public void DismissAll() => AllDismissed++;
    public void Preview(PopupCase one, AlertStyle style) { }
    public void PreviewGroup() { }
    public bool IsPreviewShowing => false;
    public void RefreshPreview() { }
}

/// <summary>Writes down what `Store` asks the windows for.</summary>
internal sealed class FakeWindows : IWindows
{
    internal List<string> Opened { get; } = [];
    internal List<string> Copied { get; } = [];
    internal List<string> Said { get; } = [];
    internal List<string> Drafts { get; } = [];
    internal List<string> ClosedDrafts { get; } = [];
    internal List<(string? Page, string? Group)> Settings { get; } = [];
    internal List<ValueSet<string>> Reminders { get; } = [];
    internal List<string> Asked { get; } = [];
    internal int Mains { get; private set; }
    internal int Beeps { get; private set; }
    internal int Sounds { get; private set; }
    internal bool? TrayIcon { get; private set; }
    /// <summary>What the user answers to every question.</summary>
    internal bool Answer { get; set; } = true;
    internal string? Folder { get; set; }

    public void ShowMain() => Mains++;
    public void ShowSettings(string? page = null, string? group = null) => Settings.Add((page, group));
    public void ShowDraft(string runID) => Drafts.Add(runID);
    public void CloseDraft(string runID) => ClosedDrafts.Add(runID);
    public void AskReminder(ValueSet<string> ids) => Reminders.Add(ids);
    public void ShowWelcome() { }
    public void ShowAbout() { }
    public void Quit() { }
    public Task<bool> Confirm(string title, string text, string button) { Asked.Add(title); return Task.FromResult(Answer); }
    public string? ChooseFolder() => Folder;
    public void Open(Url address) => Opened.Add(address.Text);
    public void Copy(string text) => Copied.Add(text);
    public void Beep() => Beeps++;
    public void PlaySound() => Sounds++;
    public void Announce(string text) => Said.Add(text);
    public void ShowTrayIcon(bool visible) => TrayIcon = visible;
    public bool OpensAtLogin { get; set; }
}

/// <summary>The real rules of the pop-ups without a window; waits end when the test says so (`Pass`).</summary>
internal sealed class FakePanels : NotificationPanels
{
    private readonly List<(double Seconds, TaskCompletionSource Ended)> waits = [];
    /// <summary>"open PR_1", "update digest", "shut PR_1", "park PR_1", "return PR_1".</summary>
    internal List<string> Calls { get; } = [];
    internal List<string> Said { get; } = [];

    protected override void Open(PanelModel model) => Calls.Add($"open {model.Pr.Id}");
    protected override void Update(PanelModel model) => Calls.Add($"update {model.Pr.Id}");
    protected override void Shut(PanelModel model) => Calls.Add($"shut {model.Pr.Id}");
    protected override void Park(PanelModel model) => Calls.Add($"park {model.Pr.Id}");
    protected override void Return(PanelModel model) => Calls.Add($"return {model.Pr.Id}");
    protected override void Announce(string text) => Said.Add(text);
    protected override Task Wait(double seconds)
    {
        var ended = new TaskCompletionSource();
        waits.Add((seconds, ended));
        return ended.Task;
    }

    /// <summary>Every wait of this many seconds or less that was going on ends.</summary>
    internal void Pass(double seconds)
    {
        var over = waits.Where(x => x.Seconds <= seconds).ToList();
        waits.RemoveAll(over.Contains);
        foreach (var (_, ended) in over) ended.SetResult();
    }
}

/// <summary>
/// The example world with recording fakes around it, its folders in a `TestFolder` (Swift: `StoreQACase`). For what goes on after an `await`, run the test
/// inside `MainThread.Run`, and make the store there.
/// </summary>
internal sealed class StoreFixture : IDisposable
{
    internal const string PrID = "PR_1";
    internal const string Thread1 = "11111111-1111-4111-8111-111111111111";

    internal TestFolder Folder { get; } = new();
    internal Clock Clock { get; } = new();
    internal FakeLauncher Launcher { get; } = new();
    internal FakeNotifications Notifications { get; } = new();
    internal FakeWindows Windows { get; } = new();
    internal MemorySecrets Secrets { get; } = new();
    internal FakeProcesses Processes { get; } = new();
    internal IHttp Http { get; set; } = new NoHttp();

    /// <summary>The agents' working folder.</summary>
    internal string Work => Folder.Folder("work");
    /// <summary>Messages without a button, "title: text": runs that did not start.</summary>
    internal ValueList<string> Failures => Notifications.Notes.Where(x => x.Actions.Count == 0).Select(x => $"{x.Title}: {x.Text}").ToValueList();

    internal StoreSeams Seams => new()
    {
        Notifications = Notifications, Windows = Windows, Launcher = Launcher, Secrets = Secrets, Http = Http, Clock = Clock, Processes = Processes,
        Environment = Folder.Env(("PULLPING_LIVE_DIR", Folder["live"])),
    };

    internal static LaunchTarget Target(string id, Launcher launcher) => new(id, $"{char.ToUpperInvariant(id[0])}{id[1..]}", launcher, launcher == PullPing.Launcher.Custom ? "open {script}" : "");

    /// <summary>
    /// A fresh store per case, in memory: a run by hand is named after its second, and a second one with the same name is refused. The first target can open without
    /// showing, the second can't.
    /// </summary>
    internal Store MakeStore(OpenFocus autoFocus = OpenFocus.Keep, ValueList<LaunchTarget>? targets = null, bool handler = false, Action<AutomationFile>? configure = null)
    {
        var store = Fixtures.SampleStore(Seams);
        // Every look is 11 seconds after the one before: the second look and its limits pass without waiting for them.
        var looks = 0;
        store.DeliveryClock = () => Clock.Now.Plus(++looks * 11);
        store.MutateAutomationFile(file =>
        {
            file.Enabled = true;
            file.RepoFolders = file.RepoFolders with { Roots = [] };
            file.AutoFocus = autoFocus;
            file.Targets = targets ?? [Target("console", PullPing.Launcher.Console), Target("tabs", PullPing.Launcher.WindowsTerminal)];
            file.Handler = file.Handler with { Enabled = handler, Agent = AgentKind.Codex };  // a Claude New Session would link a new session, and the next resume reads its folder
            configure?.Invoke(file);
        });
        return store;
    }

    internal static TrackedPR Pr(Store store) => store.Tracked.Prs[PrID];

    internal Automation Rule(string name, string? target = "console", OpenFocus? focus = null, bool linked = false) => new(name, [EventKind.ReviewRequested], Work)
    {
        Mode = RunMode.Auto, Agent = AgentKind.Codex, Target = target, Focus = focus, SessionID = linked ? Automation.LinkedSession : null,
    };

    internal SessionLink Link(Store store, string session = Thread1, OpenFocus? focus = null) => new(Pr(store).Ref, AgentKind.Codex, session, Work, Clock.Now, "qa", "") { Focus = focus };

    /// <summary>Does `action` and waits, at most 5 seconds each, for `runs` run records, which the store writes after the launcher returned, and for the deliveries. Returns the new launches.</summary>
    internal async Task<ValueList<LaunchPlan>> Capture(Store store, Action action, int runs = 1)
    {
        var (before, recorded) = (Launcher.Plans.Count, store.AutomationStore.Load().Runs.Count);
        action();
        for (var i = 0; i < 250 && store.AutomationStore.Load().Runs.Count < recorded + runs; i++) await Task.Delay(20);
        bool Waits() => store.AutomationStore.Load().Deliveries.Any(x => x.State is PendingDelivery.States.Waiting && x.Failure is null);
        for (var i = 0; i < 250 && (store.Following || Waits()); i++)
        {
            store.FollowDeliveries();
            await Task.Delay(20);
        }
        return Launcher.Plans.Skip(before).ToValueList();
    }

    public void Dispose() => Folder.Dispose();
}

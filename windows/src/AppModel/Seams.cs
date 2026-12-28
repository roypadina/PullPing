namespace PullPing;

/// <summary>
/// The pop-ups on screen, as `Store` talks to them (Swift: `NotificationPanels.shared`). The app's class derives from `NotificationPanels`, which has
/// the rules; tests write the calls down.
/// </summary>
internal interface INotifications
{
    /// <summary>An item's pop-up: its own, or a row of the group.</summary>
    void Show(PopupRequest popup);
    /// <summary>A message that is not about an item. A newer one with the same `id` replaces it in place.</summary>
    void Note(string title, string text, Guid id, ValueList<PanelAction> actions);
    /// <summary>What a run on this item does now, in place of its buttons. True when a pop-up shows it.</summary>
    bool SetRun(string prID, RunLine line);
    /// <summary>Handle with Agent's buttons on an open pop-up, swapped in place (a found session arrived); no pop-up, nothing.</summary>
    void ReplaceHandlerActions(string prID, ValueList<PanelAction> actions);
    /// <summary>After every reload: the lines of waiting runs follow the file.</summary>
    void RefreshDelayed();
    /// <summary>After a poll: a pop-up keeps only what the item still asks.</summary>
    void DropStaleReviews(IReadOnlyDictionary<string, TrackedPR> prs);
    /// <summary>`prID`: an item, or `NoteID` of a message. One that is not shown: nothing.</summary>
    void Dismiss(string prID);
    void DismissAll();

    /// <summary>Settings, Pop-ups: a made-up one. It never goes through Store, and a real one on screen steps aside until it closes.</summary>
    void Preview(PopupCase one, AlertStyle style);
    void PreviewGroup();
    bool IsPreviewShowing { get; }
    /// <summary>An open preview follows a changed setting.</summary>
    void RefreshPreview();

    static string NoteID(Guid id) => $"note:{id.Upper()}";
}

/// <param name="Alert">It stays until dismissed.</param>
/// <param name="Account">"Work", with more than one account.</param>
/// <param name="AutoHide">Seconds.</param>
/// <param name="Actions">Run and Handle with Agent buttons, offers first.</param>
/// <param name="SnoozedAt">A pop-up snoozed from the pop-up, coming back.</param>
/// <param name="Waiting">An automatic run that has not started, and what it waits for.</param>
internal sealed record PopupRequest(TrackedPR Pr, ValueList<PREvent> Events, bool Alert, string? Account, int AutoHide, ValueList<PanelAction> Actions, DateTimeOffset? SnoozedAt = null, string? Waiting = null);

/// <summary>Windows, and what only a program with a screen can do.</summary>
internal interface IWindows
{
    /// <summary>The main window comes to the front, with this item selected (`Store.Reveal` was called).</summary>
    void ShowMain();
    /// <param name="page">A title of `SettingsPages.All`; null = the last one.</param>
    /// <param name="group">A group's title on it ("Limits"), scrolled to.</param>
    void ShowSettings(string? page = null, string? group = null);
    void ShowDraft(string runID);
    void CloseDraft(string runID);
    /// <summary>Remind Me, Custom…: the question for a date, on the main window.</summary>
    void AskReminder(ValueSet<string> ids);
    void ShowWelcome();
    void ShowAbout();
    void Quit();
    /// <summary>A question with a button and Cancel. True = the button.</summary>
    Task<bool> Confirm(string title, string text, string button);
    /// <summary>null = cancelled.</summary>
    string? ChooseFolder();
    /// <summary>In the browser. Only http and https; anything else does nothing.</summary>
    void Open(Url address);
    void Copy(string text);
    void Beep();
    /// <summary>The sound of a new pop-up.</summary>
    void PlaySound();
    /// <summary>What a screen reader says now: the focus does not move, so say what changed.</summary>
    void Announce(string text);
    void ShowTrayIcon(bool visible);
    /// <summary>Whether Windows opens PullPing at sign-in.</summary>
    bool OpensAtLogin { get; set; }
}

/// <summary>What `Store` needs from outside. The defaults do nothing and start nothing: for the example world and for pictures.</summary>
internal sealed record StoreSeams
{
    internal INotifications Notifications { get; init; } = new NoNotifications();
    internal IWindows Windows { get; init; } = new NoWindows();
    internal ILauncher Launcher { get; init; } = new NoLauncher();
    internal ISecretStore Secrets { get; init; } = new MemorySecrets();
    internal IHttp Http { get; init; } = new NoHttp();
    internal IClock Clock { get; init; } = SystemClock.Shared;
    /// <summary>Names the live folder and the agents' own files (tests: a test folder).</summary>
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    internal IProcesses Processes { get; init; } = PullPing.Processes.Current;
}

/// <summary>Where `Store` keeps things. null instead of one = memory only: the demo, pictures and most tests; nothing is read or written.</summary>
internal sealed record StoreFiles(string Automations, string Activity, string Requests, string Settings)
{
    /// <summary>The app's own; `state.json` belongs to the `StateStore` that `Store` gets.</summary>
    internal static StoreFiles App => new(AutomationStore.DefaultPath, ActivityLog.DefaultPath(), StateRequest.DirectoryOf(), Prefs.DefaultPath);
    internal static StoreFiles In(string folder) => new(Path.Combine(folder, "automations.json"), Path.Combine(folder, "activity.jsonl"), Path.Combine(folder, "requests"), Path.Combine(folder, "settings.json"));
}

internal sealed class NoNotifications : INotifications
{
    public void Show(PopupRequest popup) { }
    public void Note(string title, string text, Guid id, ValueList<PanelAction> actions) { }
    public bool SetRun(string prID, RunLine line) => false;
    public void ReplaceHandlerActions(string prID, ValueList<PanelAction> actions) { }
    public void RefreshDelayed() { }
    public void DropStaleReviews(IReadOnlyDictionary<string, TrackedPR> prs) { }
    public void Dismiss(string prID) { }
    public void DismissAll() { }
    public void Preview(PopupCase one, AlertStyle style) { }
    public void PreviewGroup() { }
    public bool IsPreviewShowing => false;
    public void RefreshPreview() { }
}

internal sealed class NoWindows : IWindows
{
    public void ShowMain() { }
    public void ShowSettings(string? page = null, string? group = null) { }
    public void ShowDraft(string runID) { }
    public void CloseDraft(string runID) { }
    public void AskReminder(ValueSet<string> ids) { }
    public void ShowWelcome() { }
    public void ShowAbout() { }
    public void Quit() { }
    public Task<bool> Confirm(string title, string text, string button) => Task.FromResult(false);
    public string? ChooseFolder() => null;
    public void Open(Url address) { }
    public void Copy(string text) { }
    public void Beep() { }
    public void PlaySound() { }
    public void Announce(string text) { }
    public void ShowTrayIcon(bool visible) { }
    public bool OpensAtLogin { get; set; }
}

internal sealed class NoLauncher : ILauncher
{
    public bool IsInstalled(Launcher launcher) => launcher.IsHere;
    public Task<(string? Error, string Note)> Launch(LaunchPlan plan) => Task.FromResult<(string?, string)>(("Nothing starts in the demo", ""));
}

internal sealed class NoHttp : IHttp
{
    public Task<HttpReply> Send(HttpCall call) => throw new OfflineException("Not in the demo.");
}

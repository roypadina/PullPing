namespace PullPing;

/// <summary>Every menu, as data; made when it opens. A disabled menu says why in its lines where the Mac's does.</summary>
internal static class Menus
{
    /// <summary>The tray icon's right-click menu, also the panel's "…" menu, so both match.</summary>
    internal static ValueList<MenuEntry> Tray(Store store)
    {
        var now = store.Clock.Now;
        var paused = store.Settings.IsPaused(now);
        MenuEntry Pause(string title, Snooze option) => new(title, new($"pause|{option}", () => store.Pause(option.Until(store.Clock.Now))));
        return
        [
            new("Open PullPing", new("main", store.Windows.ShowMain)) { Key = Shortcuts.Keys(Command.MainWindow) },
            new("Activity", new("activity", store.ShowActivity)),
            new("Refresh Now", new("refresh", store.Refresh)),
            new("Mark All as Read", new("all-read", store.MarkAllRead)),
            new("Dismiss All Notifications", new("dismiss-all", store.Notifications.DismissAll)),
            MenuEntry.Line,
            MenuEntry.Sub("Pause Notifications", Pause("1 Hour", Snooze.Hour1), Pause("3 Hours", Snooze.Hours3), Pause("Until Tomorrow 9:00", Snooze.Tomorrow), MenuEntry.Line,
                new("Resume", new("resume", () => store.Pause(null))) { Enabled = paused }),
            .. paused ? new MenuEntry[] { new($"Paused until {Ages.Time(store.Settings.PausedUntil!.Value)}") } : [],
            MenuEntry.Line,
            new("Settings…", new("settings", () => store.Windows.ShowSettings())) { Key = Shortcuts.Keys(Command.Settings) },
            MenuEntry.Line,
            new("Report a Bug…", new("bug", () => store.Windows.Open(AboutText.ReportBug))),
            new("Request a Feature…", new("feature", () => store.Windows.Open(AboutText.RequestFeature))),
            MenuEntry.Line,
            new("PullPing Help", new("help", () => store.Windows.Open(AboutText.Help))),
            new("About PullPing", new("about", store.Windows.ShowAbout)),
            MenuEntry.Line,
            new("Quit PullPing", new("quit", store.Windows.Quit)),
        ];
    }

    /// <summary>
    /// The main window's "…" menu: the Mac's menu bar while the window is open (View, Pull Request, the rest of the app). Its item commands act on the selection
    /// and are off without one.
    /// </summary>
    internal static ValueList<MenuEntry> Main(Store store)
    {
        var ids = store.SelectedIDs;
        var some = ids.Count > 0;
        var pr = store.SelectedPR;  // exactly one selected: the agent menus
        var muted = store.All(ids, x => x.Muted);
        MenuEntry Do(string title, Command command) => new(title, new($"{command}|{Key(ids)}", () => Shortcuts.Run(command, store, ids))) { Key = Shortcuts.Keys(command), Enabled = some };
        var undo = store.Undo;
        return
        [
            new(undo.UndoTitle, new(undo.UndoTitle, undo.Undo)) { Key = Shortcuts.Keys(Command.Undo), Enabled = undo.CanUndo },
            new(undo.RedoTitle, new(undo.RedoTitle, undo.Redo)) { Key = Shortcuts.Keys(Command.Redo), Enabled = undo.CanRedo },
            MenuEntry.Line,
            Do("Open in Browser", Command.OpenInBrowser),
            Do(store.ReadTitle(ids), Command.ToggleRead),
            Do(store.DismissTitle(ids), Command.Dismiss),
            new("Mark All as Read", new("all-read", store.MarkAllRead)) { Key = Shortcuts.Keys(Command.AllRead) },
            MenuEntry.Line,
            new("Handle with Agent") { Items = pr is not null && store.AgentMenuShown(pr) ? Handler(store, pr) : [], Enabled = pr is not null && store.AgentMenuShown(pr) },
            pr is null ? new("Run Automation") { Items = [], Enabled = false } : RunAutomation(store, pr),
            MenuEntry.Line,
            Remind(store, ids, whole: true),
            Snoozes(store, ids),
            Do(muted ? "Unmute" : "Mute", Command.Mute),
            new(some ? store.RepoMuteTitle(ids) : "Mute Repository", new($"mute-repo|{Key(ids)}", () => store.ToggleReposMuted(ids))) { Enabled = some },
            Do("Stop Tracking", Command.StopTracking),
            MenuEntry.Line,
            new("Close All Notifications", new("dismiss-all", store.Notifications.DismissAll)),
            new("Refresh Now", new("refresh", store.Refresh)) { Key = Shortcuts.Keys(Command.Refresh) },
            new("Settings…", new("settings", () => store.Windows.ShowSettings())) { Key = Shortcuts.Keys(Command.Settings) },
            new("PullPing Help", new("help", () => store.Windows.Open(AboutText.Help))),
        ];
    }

    /// <summary>A row's right-click menu, on the selection when the row is in it; also "More" of the summary of several items.</summary>
    internal static ValueList<MenuEntry> Row(Store store, ValueSet<string> ids)
    {
        if (ids.Count == 0) return [];
        var muted = store.All(ids, x => x.Muted);
        var pr = ids.Count == 1 ? store.Tracked.Prs.Find(ids.First()) : null;
        MenuEntry Do(string title, Command command) => new(title, new($"{command}|{Key(ids)}", () => Shortcuts.Run(command, store, ids))) { Key = Shortcuts.Keys(command) };
        return
        [
            Do("Open in Browser", Command.OpenInBrowser),
            Do(store.ReadTitle(ids), Command.ToggleRead),
            Do(store.DismissTitle(ids), Command.Dismiss),
            .. Later(store, ids, muted, Do),
            .. pr is not null && store.AgentMenuShown(pr) ? new MenuEntry[] { new("Handle with Agent") { Items = Handler(store, pr) } } : [],
            .. pr is not null ? new[] { RunAutomation(store, pr) } : [],
            MenuEntry.Line,
            Do("Stop Tracking", Command.StopTracking),
        ];
    }

    /// <summary>"More" of the detail column: what its two buttons do not have.</summary>
    internal static ValueList<MenuEntry> Detail(Store store, TrackedPR pr)
    {
        ValueSet<string> ids = [pr.Id];
        MenuEntry Do(string title, Command command) => new(title, new($"{command}|{pr.Id}", () => Shortcuts.Run(command, store, ids))) { Key = Shortcuts.Keys(command) };
        return [.. Later(store, ids, pr.Muted, Do), MenuEntry.Line, Do("Stop Tracking", Command.StopTracking)];
    }

    private static IEnumerable<MenuEntry> Later(Store store, ValueSet<string> ids, bool muted, Func<string, Command, MenuEntry> make) =>
    [
        Remind(store, ids), make(muted ? "Unmute" : "Mute", Command.Mute), new(store.RepoMuteTitle(ids), new($"mute-repo|{Key(ids)}", () => store.ToggleReposMuted(ids))), Snoozes(store, ids),
    ];

    private static MenuEntry Snoozes(Store store, ValueSet<string> ids) => new("Snooze Notifications")
    {
        Items = RawValue.All<Snooze>().Select(x => new MenuEntry(x.Title, new($"snooze|{x}|{Key(ids)}", () => store.SnoozeItems(ids, x)))).ToValueList(), Enabled = ids.Count > 0,
    };

    /// <summary>
    /// Remind Me: at the time the item becomes new and needs you again, with an alert. Not Snooze (stay quiet until then).
    /// </summary>
    /// <param name="whole">The main window's menu: Clear Reminder is there and off when none is set; other menus leave it out.</param>
    internal static MenuEntry Remind(Store store, ValueSet<string> ids, bool whole = false)
    {
        var set = ids.Select(x => store.Tracked.Prs.Find(x)?.RemindAt).OfType<DateTimeOffset>().ToList();
        return new("Remind Me")
        {
            Enabled = ids.Count > 0,
            Items =
            [
                .. ids.Count == 1 && set.Count > 0 ? new[] { new MenuEntry($"Set for {PullPing.Remind.Label(set[0], store.Now)}"), MenuEntry.Line } : [],
                .. RawValue.All<PullPing.Remind.Option>().Select(x => new MenuEntry(PullPing.Remind.Title(x), new($"remind|{x}|{Key(ids)}", () => store.SetReminder(ids, PullPing.Remind.Date(x, store.Clock.Now))))),
                MenuEntry.Line,
                new("Custom…", new($"remind|{Key(ids)}", () => store.AskReminder(ids))) { Key = Shortcuts.Keys(Command.Remind) },
                .. whole || set.Count > 0 ? new[] { MenuEntry.Line, new("Clear Reminder", new($"remind|none|{Key(ids)}", () => store.SetReminder(ids, null))) { Enabled = set.Count > 0 } } : [],
            ],
        };
    }

    /// <summary>
    /// The rules that fit the item plus its hooks, run now by hand; then the same again without showing their session. Off when there is nothing to run or Run
    /// Automations is off.
    /// </summary>
    /// <param name="handler">The detail column's button: Handle with Agent is its first line.</param>
    internal static MenuEntry RunAutomation(Store store, TrackedPR pr, bool handler = false)
    {
        var all = store.AutomationsFor(pr);
        handler = handler && store.AgentMenuShown(pr);
        var quiet = store.Keepable(all);
        MenuEntry Line(Automation x, OpenFocus focus)
        {
            var blocked = store.RunBlocked(x, pr);
            return new(blocked is null || focus == OpenFocus.Keep ? x.Name : $"{x.Name} ({blocked})", new($"run|{x.Id}|{pr.Id}|{focus}", () => store.Run(x, pr.Id, null, focus: focus))) { Enabled = blocked is null };
        }
        return new("Run Automation")
        {
            Enabled = (all.Count > 0 || handler) && store.AutomationsEnabled,
            Tip = handler ? "Handle with Agent, or run one of your rules on this now" : "Run one of your rules on this now",
            Glyph = Glyphs.Run,
            Items =
            [
                .. handler ? new[] { new MenuEntry("Handle with Agent") { Items = Handler(store, pr) } } : [],
                .. handler && all.Count > 0 ? new[] { MenuEntry.Line } : [],
                .. all.Select(x => Line(x, OpenFocus.Show)),
                .. quiet.Count > 0 ? new[] { MenuEntry.Line, MenuEntry.Header(OpenFocus.Keep.Title) } : [],
                .. quiet.Select(x => Line(x, OpenFocus.Keep)),
            ],
        };
    }

    /// <summary>Handle with Agent's choices for one item, a section per Open With target: the row menu's submenu, the cards' and the pop-ups' chevron.</summary>
    /// <param name="e">The pop-up's event.</param>
    internal static ValueList<MenuEntry> Handler(Store store, TrackedPR pr, PREvent? e = null, Scenario? scenario = null)
    {
        var lines = new List<MenuEntry>();
        foreach (var section in store.HandlerSections(pr))
        {
            if (lines.Count > 0) lines.Add(MenuEntry.Line);
            if (section.Title is { } title) lines.Add(MenuEntry.Header(title));
            foreach (var item in section.Items)
                lines.Add(new(item.Title, new($"{item.Choice}|{item.Focus}|{pr.Id}|{e?.Id}", () => store.Perform(item.Choice, pr.Id, e, scenario, item.Focus)))
                {
                    Tip = item.Choice is HandlerChoice.ResumeEarlier && store.FoundSession(pr) is { } found ? DetailText.FoundTip(found) : "",
                });
        }
        return lines.ToValueList();
    }

    /// <summary>
    /// The panel's More chip: the number = need you, a dot = new, the words in the tooltip. Then Repository (the scope's `repos`, `repo` checked) while there is a
    /// choice to make.
    /// </summary>
    internal static ValueList<MenuEntry> Filters(IReadOnlyList<Filter> filters, IReadOnlyDictionary<Bucket, Signal> map, Filter current, IReadOnlyList<string> repos, string? repo, Action<Filter> select, Action<string> selectRepo) =>
    [
        .. filters.Select(x =>
        {
            var signal = x.SignalOf(map);
            return new MenuEntry(x.Title, new($"filter|{x}", () => select(x))) { Glyph = x.Glyph, Checked = x == current, Count = signal.Needs, IsNew = signal.New > 0, Tip = signal.Spoken };
        }),
        .. repos.Count > 1 || repo is not null ? new[] { MenuEntry.Line, new MenuEntry("Repository") { Glyph = Glyphs.Folder, Items = Repositories(repos, repo, selectRepo) } } : [],
    ];

    /// <summary>All Repositories, then each; "" = all. Also the main window's Repository button.</summary>
    internal static ValueList<MenuEntry> Repositories(IReadOnlyList<string> repos, string? repo, Action<string> select) =>
    [
        new("All Repositories", new("repo|", () => select(""))) { Checked = repo is null }, MenuEntry.Line,
        .. repos.Select(x => new MenuEntry(x, new($"repo|{x}", () => select(x))) { Checked = x == repo }),
    ];

    /// <summary>The panel's accounts when their names do not fit beside each other.</summary>
    internal static ValueList<MenuEntry> Accounts(Store store) =>
        AccountSegment.All(store).Select(x => new MenuEntry(x.Name, x.Choose) { Checked = x.Chosen, Count = x.Needs, IsNew = x.IsNew, Tip = x.Tip }).ToValueList();

    /// <summary>Open With's right-click menu: the keyboard's way to put the rows in order.</summary>
    internal static ValueList<MenuEntry> Target(Store store, int index)
    {
        var targets = store.AutomationFile.Targets;
        var id = targets[index].Id;
        return
        [
            new("Move Up", new($"up|{id}", () => store.MutateAutomationFile(x => AutomationsText.MoveTarget(x, index, index - 1)))) { Enabled = index > 0 },
            new("Move Down", new($"down|{id}", () => store.MutateAutomationFile(x => AutomationsText.MoveTarget(x, index, index + 1)))) { Enabled = index < targets.Count - 1 },
            new("Make Default", new($"default|{id}", () => store.MutateAutomationFile(x => x.MakeDefault(id)))) { Enabled = index > 0 },
        ];
    }

    private static string Key(ValueSet<string> ids) => string.Join(",", ids.Order(StringComparer.Ordinal));
}

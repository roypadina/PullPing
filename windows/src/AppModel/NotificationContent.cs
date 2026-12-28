namespace PullPing;

/// <summary>A Run button on a pop-up: an automation in ask mode, or Handle with Agent.</summary>
/// <param name="Id">The automation (Handle with Agent: `Automation.HandlerID`, `HandlerResumeActionID`, `HandlerMenuActionID`).</param>
internal sealed record PanelAction(Guid Id, string Title, Act Run)
{
    /// <summary>
    /// The same run, opened without showing its session (`OpenFocus.Keep`): the pop-up adds an icon button for it beside its first run button. null
    /// where it can't (Windows Terminal, a custom command, a background run).
    /// </summary>
    internal Act? Quiet { get; init; }
    /// <summary>An icon-only chevron that opens this menu (Handle with Agent's other choices); `Title` is its label and `Run` is not used.</summary>
    internal MenuSource? Menu { get; init; }
    /// <summary>A note's button icon; null = a gear (Open Settings). On a second run button: null = a plus (New Session).</summary>
    internal string? Glyph { get; init; }
    /// <summary>false: a button that does not keep its pop-up open the way an offer to answer does.</summary>
    internal bool KeepsOpen { get; init; } = true;
    /// <summary>The tooltip: which agent, where, and whether it resumes or starts new; null = `NotificationText.RunHelp`.</summary>
    internal string? Help { get; init; }
}

/// <summary>
/// A run PullPing started, or failed to start, on an item: its pop-up (or group row) shows this line instead of its buttons. Running, it goes
/// `NotificationPanels.RunDismissSeconds` later; a failure stays until closed.
/// </summary>
internal sealed record RunLine(RunLine.Phases Phase, string Text)
{
    /// <summary>`Waiting`: its rule's delay is not over (`PanelModel.Starts`); this one keeps the buttons.</summary>
    internal enum Phases { Waiting, Starting, Running, Failed }
    /// <summary>One per update: a later line cancels an earlier one's dismissal, also with the same words.</summary>
    internal Guid Id { get; init; } = Guid.NewGuid();
}

/// <summary>What one pop-up shows. An object, not a value: news about the item on screen updates it in place (`NotificationPanels`). The app draws `Content(…)` of it.</summary>
internal sealed class PanelModel(TrackedPR pr, ValueList<PREvent> events, bool alert, string? account, ValueList<PanelAction>? actions = null)
{
    internal TrackedPR Pr { get; set; } = pr;
    internal ValueList<PREvent> Events { get; set; } = events;
    internal bool Alert { get; set; } = alert;
    internal string? Account { get; set; } = account;
    internal ValueList<PanelAction> Actions { get; set; } = actions ?? [];
    /// <summary>A message instead of an item (`Pr` is then a placeholder).</summary>
    internal (string Title, string Text)? Note { get; set; }
    /// <summary>Settings, Pop-ups; decided once, when the pop-up appears.</summary>
    internal AlertStyle Style { get; set; } = AlertStyle.Island;
    /// <summary>A Capsule kept open: the pin, or an automation offer to answer.</summary>
    internal bool Pinned { get; set; }
    /// <summary>The group's items, newest first, each as its own pop-up would have it.</summary>
    internal ValueList<PanelModel> Rows { get; set; } = [];
    /// <summary>Settings, Pop-ups, Updates in a group: every row is open.</summary>
    internal bool RowsAlwaysOpen { get; set; }
    /// <summary>The account's login: "@login" is highlighted in the quote.</summary>
    internal string? Me { get; set; }
    /// <summary>Snoozed from the pop-up and back: when it was snoozed.</summary>
    internal DateTimeOffset? SnoozedAt { get; set; }
    /// <summary>A run on it started or failed: shown instead of the buttons.</summary>
    internal RunLine? Run { get; set; }
    /// <summary>An automatic run that has not started, and what it waits for: the "Next:" line.</summary>
    internal string? Waiting { get; set; }
    /// <summary>"Starts at 14:30 · Review" with Run Now and Cancel: a rule that waits before it starts (`Store.StartsLine`).</summary>
    internal (RunLine Line, ValueList<PanelAction> Actions)? Starts { get; set; }
}

/// <summary>What the buttons of a pop-up do. Each names the item, so a group's rows use the same.</summary>
internal sealed record PanelCommands(
    Action<string> Open, Action<string, Snooze?> Snooze, Action<string> Mute, Action<string> DismissItem,
    // The ✕: only this pop-up or row goes; nothing else changes.
    Action<string> Close, Action OpenApp,
    // A run button: the action is answered and leaves the model first, then `Act` runs.
    Action<string, PanelAction, Act> Run,
    // A choice of the chevron's menu was taken and did its work: the pop-up goes, unless a run line says what happened.
    Action<string> MenuTaken)
{
    /// <summary>For pictures.</summary>
    internal static readonly PanelCommands None = new(_ => { }, (_, _) => { }, _ => { }, _ => { }, _ => { }, () => { }, (_, _, _) => { }, _ => { });
}

internal enum ActionDisplay { TitleAndIcon, Title, Icon }

/// <summary>A button on a pop-up. Without `Run` and `Menu` it is a plain label ("+2").</summary>
/// <param name="Glyph">A name of `Glyphs`; null = none.</param>
/// <param name="Prominent">The one filled button.</param>
/// <param name="Short">Its word on a closed Capsule or group row; set for the main step.</param>
/// <param name="InMenu">A menu beside it has it too, so it goes first when the row has no room.</param>
internal sealed record NotificationAction(string Title, string Tip, Act? Run = null, string? Glyph = null, ActionDisplay Display = ActionDisplay.TitleAndIcon, bool Prominent = false, string? Short = null,
    bool InMenu = false, MenuSource? Menu = null);

/// <summary>A sign and its words.</summary>
internal sealed record NotificationMark(string Text, string Glyph);

/// <summary>Everything a pop-up says and does; every style draws the same. Equal when nothing on it changed.</summary>
/// <param name="State">What it is about, in a word or two: "Review requested".</param>
/// <param name="Glyph">In the role's circle, when there is no `Kind`.</param>
internal sealed record NotificationContent(string Id, string State, LookRole Role, string Glyph)
{
    /// <summary>What kind of item it is: its sign and the first word of the `Place` line; null for a message and the group.</summary>
    internal LookKind? Kind { get; init; }
    /// <summary>"3 updates", "⏰ Snoozed 1 h ago", "newest first".</summary>
    internal string? StateDetail { get; init; }
    /// <summary>The biggest words; null = `State`.</summary>
    internal string? Headline { get; init; }
    internal string? Title { get; init; }
    /// <summary>"octo-org/widgets #128".</summary>
    internal string? Place { get; init; }
    /// <summary>The branch, monospaced.</summary>
    internal NotificationMark? Code { get; init; }
    internal string CodeLabel { get; init; } = "Branch";
    /// <summary>Under `Place` without a branch: "Q&amp;A · opened by dana".</summary>
    internal string? Subtitle { get; init; }
    /// <summary>"sam · 4 min".</summary>
    internal string? Who { get; init; }
    /// <summary>Above the quote in a group row: "jordan mentioned you in a comment".</summary>
    internal string? Context { get; init; }
    internal string? Quote { get; init; }
    internal int QuoteLines { get; init; } = 3;
    /// <summary>After "Next:".</summary>
    internal string? Next { get; init; }
    /// <summary>"@dana", marked inside the quote.</summary>
    internal string? Highlight { get; init; }
    /// <summary>The other events, newest first: "+2 more: …".</summary>
    internal ValueList<string> Others { get; init; } = [];
    /// <summary>"1 of 2 checks failed", "2 approvals".</summary>
    internal ValueList<NotificationMark> Pills { get; init; } = [];
    /// <summary>The account, at the end of the buttons.</summary>
    internal NotificationMark? Badge { get; init; }
    internal RunLine? Progress { get; init; }
    /// <summary>A waiting line's own buttons: Run Now, Cancel.</summary>
    internal ValueList<NotificationAction> ProgressActions { get; init; } = [];
    /// <summary>The main step. A Capsule keeps it in its top row, so it never moves under the pointer.</summary>
    internal NotificationAction? Primary { get; init; }
    internal ValueList<NotificationAction> Actions { get; init; } = [];
    /// <summary>A message to read, or the group: open in every style.</summary>
    internal bool AlwaysOpen { get; init; }
    /// <summary>A click on the card; null = none.</summary>
    internal Act? Tap { get; init; }
    /// <summary>Its ✕; "Close All" runs every row's.</summary>
    internal NotificationAction? Close { get; init; }
    /// <summary>The group's items, newest first; the first `NotificationPanels.MaxRows` that fit, then "+N more".</summary>
    internal ValueList<NotificationContent> Rows { get; init; } = [];
    /// <summary>A group row that starts open: it needs reading or an answer.</summary>
    internal bool Urgent { get; init; }

    /// <summary>All of it in one sentence, for a screen reader when it appears.</summary>
    internal string Spoken => string.Join(", ", new[] { State, StateDetail, Headline == State ? null : Headline, Who, Title, Place, Code?.Text ?? Subtitle, Next is null ? null : $"Next: {Next}" }.OfType<string>());
}

/// <summary>The words and buttons of a pop-up (Swift: the view `NotificationContent`).</summary>
internal static class NotificationText
{
    /// <summary>Steps the sentence above them says already ("riley asked you to review").</summary>
    private static readonly ValueSet<string> PlainSteps = ["Review it", "Merge it", "Take a look"];

    /// <summary>What a Run button does, in its tooltip.</summary>
    internal static string RunHelp(string title) => title switch
    {
        "Resume Session" => "Resume Session: switch to the agent session already working on this PR",
        "Resume Earlier" => "Resume Earlier: continue the agent session found for this PR",
        "New Session" => "New Session: start a fresh agent session for this PR",
        "Handle with Agent" => "Handle with Agent: start an agent on this PR with your handler prompt",
        "Triage" => "Triage: draft labels and a reply in the background (nothing is posted)",
        _ when title.EndsWith(" in Background", StringComparison.Ordinal) => $"{title}: the agent writes a draft for you (nothing is posted)",
        _ => $"{title}: start the agent in a terminal",
    };

    /// <summary>Snooze's menu: a time brings the same pop-up back then; When it changes waits for the next update; Mute silences it.</summary>
    internal static ValueList<MenuEntry> SnoozeMenu(string noun, string id, Action<Snooze?> pick, Action mute) =>
    [
        MenuEntry.Header("Hide now, show this pop-up again:"),
        .. RawValue.All<Snooze>().Select(x => new MenuEntry(x.MenuTitle, new($"snooze|{id}|{x}", () => pick(x)))),
        new("When it changes (next update only)", new($"snooze|{id}|change", () => pick(null))),
        MenuEntry.Line, MenuEntry.Header("Silence instead"), new($"Mute this {noun}…", new($"mute|{id}", mute)),
    ];

    /// <summary>"riley pushed 4e1d0aa", "CI passed", "sam approved": another update in "+N more".</summary>
    internal static string ShortLine(PREvent e) => e.Kind == EventKind.NewCommits && e.Summary.Length > 0 ? $"{e.Actor} {e.Summary}" : e.Line;

    /// <summary>What a screen reader says when it appears: a group says how many it holds, then its newest row.</summary>
    internal static string Announcement(PanelModel model)
    {
        var item = model.Rows.Count > 0 ? model.Rows[0] : model;
        var text = item.Note is { } note ? $"{note.Title}. {note.Text}"
            : $"{(Notify.Lead(item.Events, item.Pr) is { } lead ? lead.Reason?.PanelTitle ?? PopupText.KindTitle(lead.Event, item.Pr) : "Update")}: {item.Pr.Repo} number {item.Pr.Number}, {item.Pr.Title}";
        return model.Rows.Count == 0 ? text : $"{model.Rows.Count} updates. Newest: {text}";
    }

    internal static NotificationContent Content(PanelModel model, PanelCommands commands, DateTimeOffset now) =>
        model.Rows.Count > 0 ? Group(model, commands, now) : model.Note is { } note ? Message(model, note, commands) : Item(model, commands, now);

    private static NotificationContent Group(PanelModel model, PanelCommands commands, DateTimeOffset now) =>
        new(model.Pr.Id, $"{model.Rows.Count} {(model.Rows.Count == 1 ? "update" : "updates")}", LookRole.News, Glyphs.Inbox)
        {
            StateDetail = "newest first",
            Primary = new("Open PullPing", "Open the PullPing window", new("app", commands.OpenApp), Glyphs.Open, Prominent: true),
            AlwaysOpen = true,
            Rows = model.Rows.Select(row => Content(row, commands, now) with { Urgent = NotificationPanels.IsUrgent(row) }).ToValueList(),
        };

    private static NotificationAction CloseOf(string id, PanelCommands commands) => new("Close", "Close this notification only", new($"close|{id}", () => commands.Close(id)), Glyphs.Close, ActionDisplay.Icon);

    private static NotificationContent Message(PanelModel model, (string Title, string Text) note, PanelCommands commands) => new(model.Pr.Id, note.Title, LookRole.Turn, Glyphs.Bolt)
    {
        Headline = note.Title,
        Quote = note.Text,
        AlwaysOpen = true,
        Actions = model.Actions.Select((x, i) => new NotificationAction(x.Title, x.Help ?? x.Title, new(x.Run.Key, () => commands.Run(model.Pr.Id, x, x.Run)), x.Glyph ?? Glyphs.Gear, Prominent: i == 0)).ToValueList(),
        Close = CloseOf(model.Pr.Id, commands),
    };

    private static ValueList<MenuEntry> Then(ValueList<MenuEntry> menu, Action after) => menu.Select(x => x with
    {
        Run = x.Run is { } act ? new(act.Key, () => { act.Run(); after(); }) : null, Items = x.Items is { } items ? Then(items, after) : null,
    }).ToValueList();

    private static NotificationContent Item(PanelModel model, PanelCommands commands, DateTimeOffset now)
    {
        // Run buttons need the room: the other buttons go icon-only (tooltips and screen readers keep their words), the account goes.
        var compact = model.Actions.Count > 0;
        var pr = model.Pr;
        var id = pr.Id;
        var noun = pr.IsPullRequest ? "PR" : pr.Noun;
        var actions = new List<NotificationAction>();
        var runs = model.Actions.Where(x => x.Menu is null).ToList();
        var more = model.Actions.FirstOrDefault(x => x.Menu is not null);
        foreach (var (index, action) in runs.Take(2).Index())
        {
            // New Session and Open Without Showing are in the chevron's menu too.
            var inMenu = more is not null && (action.Id == Automation.HandlerID || action.Id == Automation.HandlerResumeActionID);
            // The second (New Session) goes icon-only: the main one keeps its words beside Snooze.
            actions.Add(new(action.Title, action.Help ?? RunHelp(action.Title), new(action.Run.Key, () => commands.Run(id, action, action.Run)), index == 0 ? Glyphs.Run : action.Glyph ?? Glyphs.Add,
                index == 0 ? ActionDisplay.TitleAndIcon : ActionDisplay.Icon, index == 0, index == 0 ? action.Title.Split(' ')[0] : null, index > 0 && inMenu));
            // Open Without Showing, for the main run only: the same run, its session opened without bringing its app forward.
            if (index == 0 && action.Quiet is { } quiet)
                actions.Add(new($"{action.Title} Without Showing", $"Open Without Showing: {action.Title.ToLowerInvariant()}, without bringing its app forward",
                    new(quiet.Key, () => commands.Run(id, action, quiet)), Glyphs.Hide, ActionDisplay.Icon, InMenu: inMenu));
        }
        if (runs.Count > 2) actions.Add(new($"+{runs.Count - 2}", $"{runs.Count - 2} more in the pull request's menu"));
        if (more is not null) actions.Add(new(more.Title, "More agent choices", Glyph: Glyphs.Down, Display: ActionDisplay.Icon, Menu: new(more.Menu!.Key, () => Then(more.Menu.Make(), () => commands.MenuTaken(id)))));
        // The agent's button is the main one, on a closed pop-up too; Open stands beside it. Without one, Open is.
        var open = new NotificationAction("Open", $"Open the {noun} on GitHub", new($"open|{id}", () => commands.Open(id)), Glyphs.Open, compact ? ActionDisplay.Icon : ActionDisplay.TitleAndIcon, !compact);
        var agent = runs.Count > 0 ? actions[0] : null;
        if (agent is not null)
        {
            actions.RemoveAt(0);
            actions.Add(open);
        }
        actions.Add(new("Snooze", "Snooze: hide it now, show this pop-up again later", Glyph: Glyphs.Moon, Display: compact ? ActionDisplay.Icon : ActionDisplay.TitleAndIcon,
            Menu: new($"snooze|{id}", () => SnoozeMenu(noun, id, x => commands.Snooze(id, x), () => commands.Mute(id)))));
        // Mute is in Snooze's menu.
        actions.Add(new("Dismiss", "Dismiss: it leaves Needs Me until someone else does something new on it", new($"dismiss|{id}", () => commands.DismissItem(id)), Glyphs.Check,
            compact ? ActionDisplay.Icon : ActionDisplay.Title));

        // The words come from the lead event, the one the title is about; the rest are "+N more".
        var lead = Notify.Lead(model.Events, pr);
        var e = lead?.Event;
        var reason = lead?.Reason;
        // "Update" says nothing: such a pop-up is titled, marked and coloured by its event ("Merged"), which is calm.
        var asked = reason == NeedReason.Update ? null : reason;
        var sentence = e is null ? null : PopupText.Sentence(e, reason, pr, now);
        var said = e is null ? null : e.Excerpt ?? PopupText.Excerpt(e.Summary);
        var context = sentence is null && said is not null ? PopupText.Context(e!, pr) : null;
        var state = e is null ? "Update" : asked?.PanelTitle ?? PopupText.KindTitle(e, pr);
        var checks = new List<NotificationMark>();
        if (pr.IsPullRequest && reason != NeedReason.ReadyToMerge)  // that sentence has both
        {
            int failed = pr.Checks.Count(x => x.State == CIState.Failure), all = pr.Checks.Count;
            if (all == 0 && e?.Kind is EventKind.CiPassed or EventKind.CiFailed) { }  // no count to add to the title
            else if (pr.Ci == CIState.Success) checks.Add(new(all == 0 ? "Checks passed" : all == 1 ? "The check passed" : $"All {all} checks passed", Glyphs.Passed));
            else if (pr.Ci == CIState.Failure) checks.Add(new(failed == 0 ? "A check failed" : $"{failed} of {all} {(all == 1 ? "check" : "checks")} failed", Glyphs.Failed));
            else if (pr.Ci == CIState.Pending) checks.Add(new("Checks running", Glyphs.Refresh));
            var approvals = pr.Reviewers.Count(x => x.State == "APPROVED");
            if (approvals > 0) checks.Add(new($"{approvals} approval{(approvals == 1 ? "" : "s")}", Glyphs.Passed));
        }
        var details = new[] { model.Events.Count > 1 ? $"{model.Events.Count} updates" : null, model.SnoozedAt is { } at ? $"⏰ Snoozed {PopupText.Age(at, now)} ago" : null }.OfType<string>().ToList();
        var next = model.Starts is not null ? null : (model.Run is null ? model.Waiting : null) ?? (e is null ? null : PopupText.Next(e, reason, pr) is { } step && !PlainSteps.Contains(step) ? step : null);
        // A green check alone is news, not "ready to merge": that colour stays with what can be merged.
        return new(id, state, e is null ? LookRole.Quiet : asked?.Look.Role ?? (e.Kind == EventKind.CiPassed ? LookRole.News : e.Kind.Role), e is null ? Glyphs.Bell : asked?.Look.Glyph ?? e.Kind.Glyph)
        {
            Kind = pr.Kind,
            Headline = sentence ?? context ?? e?.Line,
            StateDetail = details.Count == 0 ? null : string.Join(" · ", details),
            Title = pr.Title,
            Place = $"{pr.Repo} #{pr.Number}",
            Code = pr.IsPullRequest && pr.HeadRef is { } branch ? new(branch, Glyphs.Branch) : null,
            Subtitle = pr.IsPullRequest ? null : string.Join(" · ", new[] { pr.Category, $"opened by {pr.AuthorLogin}" }.OfType<string>()),
            Who = e is null ? null : string.Join(" · ", new[] { e.Actor == "CI" ? null : e.Actor, PopupText.Age(e.At, now) }.OfType<string>()),
            Context = context,
            Quote = sentence is not null ? sentence == state ? null : sentence : said ?? e?.Line,
            QuoteLines = model.Starts is null ? 3 : 2,
            Next = next,
            Highlight = model.Me is null ? null : $"@{model.Me}",
            Others = model.Events.Reverse().Where(x => x.Id != e?.Id).Select(ShortLine).ToValueList(),
            Pills = checks.ToValueList(),
            Badge = compact || model.Account is null ? null : new(model.Account, Glyphs.Person),
            Primary = agent ?? open,
            Actions = actions.ToValueList(),
            Progress = model.Run ?? model.Starts?.Line,
            ProgressActions = model.Starts is not { } starts ? [] : starts.Actions.Select(x => new NotificationAction(x.Title,
                x.Glyph is null ? "Cancel this run: a new event can start another" : "Run Now: do not wait any longer", x.Run, x.Glyph)).ToValueList(),
            Tap = new($"open|{id}", () => commands.Open(id)),
            Close = CloseOf(id, commands),
        };
    }
}

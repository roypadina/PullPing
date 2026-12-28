namespace PullPing;

/// <summary>
/// The pop-up on screen, and what it does when something changes. One window, never more: a lone pop-up in its case's style, or, from the second
/// item on, the group (one card, a row per item, newest first). While the pointer is on the pop-up, changes that would move its rows wait until it
/// leaves (`Held`).
/// <para>The rules are here, without a window; the app's class draws and moves (`Open`, `Update`, `Shut`, …) and reports the pointer (`Hover`).
/// Used on the app's thread only.</para>
/// </summary>
internal abstract class NotificationPanels : INotifications
{
    internal const string PreviewID = "preview", GroupID = "digest";
    /// <summary>The most rows a group shows; the rest are "+N more".</summary>
    internal const int MaxRows = 5;
    internal const int RunDismissSeconds = 5;
    /// <summary>A lost "the pointer left" must not hold news back for good.</summary>
    internal const int HoldLimit = 10;
    /// <summary>Widths and heights of the Mac's cards, and their distance from the screen's edges. The transparent room around the card is for its shadow.</summary>
    internal const double Width = 420, Margin = 12, Inset = 24;

    /// <summary>Set once at launch, after both exist.</summary>
    internal Store? Store { get; set; }

    // MARK: Rules

    internal enum Placements { Own, NewGroup, IntoGroup }

    /// <summary>
    /// Where a new item goes, by what is on screen (`shown`: its id; the preview steps aside first): nothing, a lone item (the two fold into a new
    /// group) or the group (it joins). Messages count like items.
    /// </summary>
    internal static Placements Placement(string? shown) => shown switch { null or PreviewID => Placements.Own, GroupID => Placements.IntoGroup, _ => Placements.NewGroup };

    /// <summary>A pop-up about one item: not a message, the preview or the group.</summary>
    internal static bool IsItemPanel(string prID, bool note) => prID != PreviewID && prID != GroupID && !note;

    private static bool IsHandler(PanelAction x) => x.Id == Automation.HandlerID || x.Id == Automation.HandlerResumeActionID || x.Id == Automation.HandlerMenuActionID;

    /// <summary>An offer to answer: a Run button (Handle with Agent's buttons don't count).</summary>
    internal static bool HasOffer(PanelModel model) => model.Actions.Any(x => x.KeepsOpen && !IsHandler(x));

    /// <summary>A group row that starts open, like its lone pop-up would be: a message, an offer to answer, or a fix.</summary>
    internal static bool IsUrgent(PanelModel model) => model.Note is not null || model.Run is not null || HasOffer(model) || Notify.CaseOf(model.Events, model.Pr) == PopupCase.Fix;

    /// <summary>
    /// One the hide timer leaves alone: an alert, a pinned one, or a group holding an alert, an offer or a failed run among the rows it shows (its Run
    /// button would go before it can be used; a lone pop-up with an offer starts pinned).
    /// </summary>
    internal static bool StaysUp(PanelModel model) => model.Alert || model.Pinned || model.Rows.Take(MaxRows).Any(x => x.Alert || HasOffer(x) || x.Run?.Phase == RunLine.Phases.Failed);

    /// <summary>Whether a change waits for the pointer to leave: it does while the pointer is on the pop-up, unless one of its own buttons made it.</summary>
    internal static bool Holds(bool hovering, bool acting) => hovering && !acting;

    /// <summary>
    /// The run line on a pop-up: it opens (a Capsule is pinned, a group row starts open) to show it. An offer to answer keeps its Run button: only a
    /// failure replaces it. True when applied.
    /// </summary>
    internal static bool Apply(RunLine line, PanelModel model)
    {
        if (line.Phase != RunLine.Phases.Failed && HasOffer(model)) return false;
        model.Run = line;
        model.Pinned = true;
        return true;
    }

    /// <summary>A running line's timer ends it only if no newer line (a failure, another run) replaced it.</summary>
    internal static bool DismissesRun(RunLine scheduled, RunLine? now) => now == scheduled;

    /// <summary>News about an item that is on screen, put into its model.</summary>
    internal static void Merge(PopupRequest news, PanelModel model)
    {
        model.Pr = news.Pr;
        model.Waiting = news.Waiting;
        model.SnoozedAt = news.SnoozedAt ?? model.SnoozedAt;
        var events = model.Events;
        // A new reminder replaces the old one: "still waiting" once, not a line per interval.
        if (news.Events.Any(x => x.Kind == EventKind.ReviewReminder)) events = events.RemoveAll(x => x.Kind == EventKind.ReviewReminder);
        model.Events = events.AddRange(news.Events.Where(x => !events.Any(y => y.Id == x.Id)));
        // Handle with Agent's buttons are replaced as a set (a link may have appeared) and stay after the offers.
        var actions = news.Actions.Any(IsHandler) ? model.Actions.RemoveAll(IsHandler) : model.Actions;
        foreach (var action in news.Actions)  // a newer offer of the same automation replaces the older one (its event)
            actions = actions.FindIndex(x => x.Id == action.Id) is >= 0 and var i ? actions.SetItem(i, action) : actions.Add(action);
        model.Actions = [.. actions.Where(x => !IsHandler(x)), .. actions.Where(IsHandler)];
        model.Alert = model.Alert || news.Alert;
        if (model.Run?.Phase == RunLine.Phases.Failed) model.Run = null;  // news brings the buttons back
    }

    /// <summary>
    /// After a poll: what is left of a pop-up that asked for my review, or whose item was merged or closed. null = leave it; empty = it goes.
    /// </summary>
    internal static ValueList<PREvent>? StillAsking(PanelModel model, IReadOnlyDictionary<string, TrackedPR> prs)
    {
        var pr = prs.Find(model.Pr.Id);
        // Review asks only; a draft keeps its pop-up (it never waits on me, so the check would close it unread), and so does one with an
        // automation offer (its Run button would go before it can be used).
        if (!IsItemPanel(model.Pr.Id, model.Note is not null) || pr?.IsDraft == true || HasOffer(model)) return null;
        var asks = model.Events.Any(x => x.Kind is EventKind.ReviewRequested or EventKind.ReviewReminder or EventKind.NewCommits or EventKind.ReviewDismissed or EventKind.ReadyForReview);
        if (!asks && (pr is null || pr.State == PRState.Open)) return null;
        var left = pr is null ? [] : Notify.StillAsking(model.Events, pr);
        return left.Count < model.Events.Count ? left : null;
    }

    /// <summary>The window's size: the card at its most plus the room for its shadow. The group is as high as five open rows can be, or less on a low screen.</summary>
    internal static double CardHeight(AlertStyle style) => style switch { AlertStyle.Capsule => 335, AlertStyle.Digest => 1660, _ => 345 };

    /// <summary>
    /// Lower right in the work area, `Margin` from both edges; the height capped to it (the group then shows fewer rows). Fixed for the pop-up's life: a
    /// row that opens grows the card inside, never the window. The shadow's room may reach past the edges.
    /// </summary>
    internal static (double X, double Y, double Width, double Height) Frame(AlertStyle style, (double X, double Y, double Width, double Height) work)
    {
        var card = Math.Min(CardHeight(style), work.Height - 2 * Margin);
        return (work.X + work.Width - Margin - Width - Inset, work.Y + work.Height - Margin - card, Width + 2 * Inset, card + Inset);
    }

    // MARK: On screen

    private sealed class Entry(string id, PanelModel model, int autoHide)
    {
        internal string Id { get; } = id;
        internal PanelModel Model { get; } = model;
        internal int AutoHide { get; set; } = autoHide;
        internal bool Hovering { get; set; }
        /// <summary>The number of the hide timer that counts; a later one makes the earlier ones void.</summary>
        internal int Timer { get; set; }
        internal List<Action> Pending { get; } = [];
    }

    private Entry? current;
    /// <summary>A real pop-up set aside while Settings' Preview has the screen: back when the preview closes or anything new arrives.</summary>
    private Entry? parked;
    /// <summary>A button on the pop-up is running: what it changes (its row goes) applies at once, pointer or not.</summary>
    private bool acting;
    /// <summary>Run lines by item, for a pop-up that comes after its run started (an automatic run starts before its pop-up shows).</summary>
    private readonly Dictionary<string, RunLine> runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset At, AlertStyle Style, NeedReason? Need, EventKind? Event, bool Offered)> seen = new(StringComparer.Ordinal);
    private (PopupCase Case, AlertStyle Style)? preview;

    /// <summary>What is on screen; null = nothing.</summary>
    internal PanelModel? Current => current?.Model;
    public bool IsPreviewShowing => current?.Id == PreviewID;

    // The app's part. All of them are called on the app's thread.

    /// <summary>A new window for this pop-up, faded in without taking the focus. It replaces nothing: the one before was shut or parked.</summary>
    protected abstract void Open(PanelModel model);
    /// <summary>The model on screen changed: draw it again in the same window.</summary>
    protected abstract void Update(PanelModel model);
    /// <summary>Fades out and closes the window of this model, on screen or parked.</summary>
    protected abstract void Shut(PanelModel model);
    /// <summary>Off the screen, but kept: `Return` brings it back as it was.</summary>
    protected abstract void Park(PanelModel model);
    protected abstract void Return(PanelModel model);
    /// <summary>A screen reader says this; at most one per half second.</summary>
    protected abstract void Announce(string text);
    /// <summary>`Task.Delay`; tests give their own.</summary>
    protected virtual Task Wait(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds));

    protected DateTimeOffset Now => Store?.Clock.Now ?? DateTimeOffset.UtcNow;

    /// <summary>What to draw, with its buttons. For the model that `Open` or `Update` got.</summary>
    internal NotificationContent Content(PanelModel model) => NotificationText.Content(model, IsPreviewShowing && ReferenceEquals(model, current!.Model) ? PreviewCommands() : Commands(), Now);

    /// <summary>A preview's buttons only close it.</summary>
    private PanelCommands PreviewCommands() =>
        new(_ => ClosePreview(), (_, _) => ClosePreview(), _ => ClosePreview(), _ => ClosePreview(), _ => ClosePreview(), ClosePreview, (_, _, _) => ClosePreview(), _ => ClosePreview());

    private PanelCommands Commands() => new(
        Open: id => { Left(id, ActivityEntry.UsageAction.Open); Acting(() => Store?.Open(id)); },
        Snooze: (id, option) =>
        {
            var events = Showing(id)?.Events ?? [];
            Left(id, ActivityEntry.UsageAction.Snooze, option?.Title ?? "When it changes");
            Acting(() => Store?.SnoozePopup(id, option, events));
        },
        Mute: id => { Left(id, ActivityEntry.UsageAction.Mute); Acting(() => Store?.SetMuted([id], true)); },
        DismissItem: id => { Left(id, ActivityEntry.UsageAction.DismissItem); Acting(() => Store?.SetDismissed([id], true)); },
        Close: id => { Left(id, current?.Id == GroupID ? ActivityEntry.UsageAction.DismissedRow : ActivityEntry.UsageAction.Dismissed); Acting(() => Dismiss(id)); },
        OpenApp: () =>
        {
            if (current is null) return;
            LeftAll(current.Model, ActivityEntry.UsageAction.OpenApp);
            Remove();
            Store?.Windows.ShowMain();
        },
        Run: (id, action, run) =>
        {
            var model = Showing(id);
            if (model?.Note is not null)
            {
                run.Run();
                Acting(() => Dismiss(id));
                return;
            }
            Ran(id, action.Id);
            if (model is not null) model.Actions = model.Actions.RemoveAll(x => x.Id == action.Id);  // answered: its run line may take the row
            run.Run();
            if (Showing(id)?.Run is null) Acting(() => Dismiss(id));  // else its run line says what happened
            else Redraw();
        },
        MenuTaken: id =>
        {
            Ran(id, Automation.HandlerMenuActionID);
            if (Showing(id)?.Run is null) Acting(() => Dismiss(id));
        });

    /// <summary>The pointer came onto the pop-up or one of its menus, or left both (after the 0.3 s of the card itself).</summary>
    internal void Hover(PanelModel model, bool inside)
    {
        if (current is not { } entry || !ReferenceEquals(entry.Model, model) || inside == entry.Hovering) return;
        entry.Hovering = inside;
        if (inside) { entry.Timer++; return; }
        Flush(entry);
        if (ReferenceEquals(current, entry)) ScheduleHide(entry.AutoHide);
    }

    /// <summary>The pin of a Capsule.</summary>
    internal void Pin(PanelModel model)
    {
        if (current is not { } entry || !ReferenceEquals(entry.Model, model)) return;
        model.Pinned = !model.Pinned;
        // Unpinned, the pointer is still on the pin: leaving the pop-up starts the hide timer again.
        if (model.Pinned) entry.Timer++;
        Update(model);
    }

    /// <summary>The ✕ of the group: every row goes.</summary>
    internal void CloseCurrent()
    {
        if (current is null) return;
        LeftAll(current.Model, ActivityEntry.UsageAction.Dismissed);
        Remove();
    }

    public void Show(PopupRequest popup)
    {
        if (Held(() => Show(popup))) return;
        ClosePreview();
        var id = popup.Pr.Id;
        if (Showing(id) is { } model)
        {
            Merge(popup, model);
            model.Starts = Store?.StartsLine(id);
            if (runs.TryGetValue(id, out var line)) Apply(line, model);
            if (current is { Id: GroupID } group && group.Model.Rows.FindIndex(x => ReferenceEquals(x, model)) is >= 0 and var row)
            {
                group.Model.Rows = group.Model.Rows.RemoveAt(row).Insert(0, model);  // newest first
                group.Model.Alert = group.Model.Alert || popup.Alert;
            }
            else if (!model.Pinned && HasOffer(model)) model.Pinned = true;  // an offer to answer opens it
            Redraw();
            ScheduleHide(popup.AutoHide);
            Announce(NotificationText.Announcement(model));
            return;
        }
        model = new(popup.Pr, popup.Events, popup.Alert, popup.Account, popup.Actions) { SnoozedAt = popup.SnoozedAt, Waiting = popup.Waiting, Starts = Store?.StartsLine(id) };
        if (runs.TryGetValue(id, out var going)) Apply(going, model);
        Place(model, popup.AutoHide);
    }

    public void Note(string title, string text, Guid id, ValueList<PanelAction> actions)
    {
        if (Held(() => Note(title, text, id, actions))) return;
        ClosePreview();
        var key = INotifications.NoteID(id);
        if (Showing(key) is { } model)
        {
            (model.Note, model.Actions) = ((title, text), actions);
            Redraw();
            Announce(NotificationText.Announcement(model));
            return;
        }
        Place(new(new(key, id, Now), [], true, null, actions) { Note = (title, text) }, 0);
    }

    private void Place(PanelModel model, int autoHide)
    {
        model.Me = Store?.AccountOf(model.Pr.AccountID)?.Login;
        switch (Placement(current?.Id))
        {
            case Placements.Own:
                Add(model.Pr.Id, model, autoHide);
                break;
            case Placements.IntoGroup:
                var group = current!.Model;
                group.Rows = group.Rows.Insert(0, model);
                group.Alert = group.Alert || model.Alert;
                Update(group);
                ScheduleHide(autoHide);
                Announce(NotificationText.Announcement(group));
                break;
            default:
                var lone = current!.Model;
                var pending = current.Pending.ToList();
                current.Pending.Clear();
                Remove();
                Add(GroupID, new(new(GroupID, model.Pr.AccountID, Now), [], model.Alert || lone.Alert, null) { Rows = [model, lone] }, autoHide, AlertStyle.Digest);
                foreach (var change in pending) change();  // after the group is there, so they join it
                break;
        }
        if (model.Note is null)
        {
            var lead = Notify.Lead(model.Events, model.Pr);
            seen[model.Pr.Id] = (Now, current?.Id == GroupID ? AlertStyle.Digest : model.Style, lead?.Reason, lead?.Event.Kind, HasOffer(model));
        }
    }

    public void Preview(PopupCase one, AlertStyle style)
    {
        preview = (one, style);
        ShowPreview(Fixtures.Sample(one, Now), style);
    }

    public void PreviewGroup()
    {
        preview = null;
        ShowPreview(Fixtures.SampleGroup(Now), AlertStyle.Digest);
    }

    public void RefreshPreview()
    {
        if (!IsPreviewShowing) return;
        if (preview is { } shown) Preview(shown.Case, Store?.Settings.AlertStyleFor(shown.Case) ?? shown.Style);
        else PreviewGroup();
    }

    private void ShowPreview(PanelModel model, AlertStyle style)
    {
        if (IsPreviewShowing)
        {
            var waiting = current!.Pending.ToList();  // real items that came while the old preview was pointed at
            Remove(restore: false, replay: false);
            Add(PreviewID, model, 0, style);
            current!.Pending.AddRange(waiting);
            return;
        }
        if (current is { } real)
        {
            real.Timer++;
            Park(real.Model);
            (parked, current) = (real, null);
        }
        Add(PreviewID, model, 0, style);
    }

    private void ClosePreview() { if (IsPreviewShowing) Remove(); }

    public void ReplaceHandlerActions(string prID, ValueList<PanelAction> actions)
    {
        if (Held(() => ReplaceHandlerActions(prID, actions))) return;
        // Only on one whose events show the handler (its kinds), as `Store.Show` decides.
        if (Showing(prID) is not { } model || Store?.Handler.HandlerEvent(model.Events, model.Pr) is null) return;
        model.Actions = [.. model.Actions.Where(x => !IsHandler(x)), .. actions];
        Redraw();
    }

    /// <summary>Not held for the pointer: the click that started the run is usually still on it.</summary>
    public bool SetRun(string prID, RunLine line)
    {
        if (line.Phase == RunLine.Phases.Failed) runs.Remove(prID);  // a failure is about this pop-up, not a later one
        else runs[prID] = line;
        var model = Showing(prID);
        if (model is not null && Apply(line, model))
        {
            if (line.Phase == RunLine.Phases.Failed)
            {
                if (EntryFor(prID) is { } entry) entry.Timer++;
                Announce(line.Text);
            }
            Redraw();
        }
        if (line.Phase == RunLine.Phases.Running) _ = EndRun(prID, line);
        return model?.Run == line;
    }

    private async Task EndRun(string prID, RunLine line)
    {
        await Wait(RunDismissSeconds);
        if (!DismissesRun(line, runs.GetValueOrDefault(prID))) return;
        runs.Remove(prID);
        DropRun(prID, line);
    }

    /// <summary>The timed end of a running line: the pop-up or row goes only while it still shows that line (checked again after the pointer).</summary>
    private void DropRun(string prID, RunLine line)
    {
        if (Held(() => DropRun(prID, line))) return;
        if (Showing(prID)?.Run == line) Dismiss(prID);
    }

    /// <summary>Not held for the pointer, which is usually on the button that did it.</summary>
    public void RefreshDelayed()
    {
        if (Store is null) return;
        var changed = false;
        foreach (var model in new[] { current, parked }.OfType<Entry>().SelectMany(x => x.Model.Rows.Prepend(x.Model)))
        {
            if (!IsItemPanel(model.Pr.Id, model.Note is not null)) continue;
            var starts = Store.StartsLine(model.Pr.Id);
            if (starts?.Line == model.Starts?.Line) continue;
            model.Starts = starts;
            changed = true;
        }
        if (changed) Redraw();
    }

    public void DropStaleReviews(IReadOnlyDictionary<string, TrackedPR> prs)
    {
        if (current is null || IsPreviewShowing) return;
        if (Held(() => DropStaleReviews(prs))) return;
        foreach (var model in current.Model.Rows.Prepend(current.Model).ToList())
        {
            if (StillAsking(model, prs) is not { } left) continue;
            if (left.Count == 0) { Dismiss(model.Pr.Id); continue; }
            model.Pr = prs[model.Pr.Id];
            model.Events = left;
            if (Store?.Handler.HandlerEvent(left, model.Pr) is null) model.Actions = model.Actions.RemoveAll(IsHandler);
            Redraw();
        }
    }

    public void Dismiss(string prID)
    {
        // Held even when it is not shown yet: its `Show` may be waiting for the pointer too.
        if (ReferenceEquals(EntryFor(prID), current) && Held(() => Dismiss(prID))) return;
        if (EntryFor(prID) is not { } entry || (entry.Id != prID && !entry.Model.Rows.Any(x => x.Pr.Id == prID))) return;
        Left(prID, ActivityEntry.UsageAction.Resolved);  // a button that caused it was written down first
        if (entry.Id != prID && entry.Model.Rows.Count > 1)
        {
            // shortcut: a group down to one row stays a group (no change of shape under the pointer) until it hides or is closed.
            var group = entry.Model;
            group.Rows = group.Rows.RemoveAll(x => x.Pr.Id == prID);
            group.Alert = group.Rows.Any(x => x.Alert);
            if (!ReferenceEquals(entry, current)) return;
            Update(group);
            ScheduleHide(entry.AutoHide);
        }
        else if (ReferenceEquals(entry, current)) Remove();
        else
        {
            Shut(entry.Model);
            parked = null;
        }
    }

    /// <summary>Everything goes, also what waited for the pointer.</summary>
    public void DismissAll()
    {
        foreach (var entry in new[] { current, parked }.OfType<Entry>()) LeftAll(entry.Model, ActivityEntry.UsageAction.ClosedAll);
        Remove(restore: false, replay: false);
        if (parked is not null) Shut(parked.Model);
        parked = null;
    }

    // MARK: Inside

    /// <summary>The entry an item would be in: the real one a preview set aside, or the one on screen.</summary>
    private Entry? EntryFor(string prID) => prID != PreviewID && IsPreviewShowing ? parked : current;

    /// <summary>The model showing `prID`: the lone pop-up or a row of the group.</summary>
    private PanelModel? Showing(string prID) => EntryFor(prID) is not { } entry ? null : entry.Id == prID ? entry.Model : entry.Model.Rows.FirstOrDefault(x => x.Pr.Id == prID);

    /// <summary>The preview keeps its own model: a change behind it is drawn when the real one returns.</summary>
    private void Redraw() { if (current is not null && !IsPreviewShowing) Update(current.Model); }

    /// <summary>Queues `change` while the pointer is on the pop-up; true when queued.</summary>
    private bool Held(Action change)
    {
        if (current is not { } entry || !Holds(entry.Hovering, acting)) return false;
        if (entry.Pending.Count == 0) _ = Release(entry);
        entry.Pending.Add(change);
        return true;
    }

    private async Task Release(Entry entry)
    {
        await Wait(HoldLimit);
        if (ReferenceEquals(current, entry)) Flush(entry);
    }

    /// <summary>Runs what waited for the pointer, in order.</summary>
    private void Flush(Entry entry)
    {
        var pending = entry.Pending.ToList();
        entry.Pending.Clear();
        var hovering = entry.Hovering;
        entry.Hovering = false;  // replayed changes apply now, not queue again
        foreach (var change in pending) change();
        if (!ReferenceEquals(current, entry)) return;
        entry.Hovering = hovering;
        if (hovering) entry.Timer++;  // a replay's hide timer must not close it under the pointer
    }

    private void Acting(Action run)
    {
        acting = true;
        try { run(); }
        finally { acting = false; }
    }

    private void Add(string id, PanelModel model, int autoHide, AlertStyle? style = null)
    {
        // shortcut: the style is decided once; a stronger event that joins later changes the words, not the shape under the pointer. Style again when
        // it joins if a quiet Capsule that turned into a CI failure should grow.
        var one = model.Note is not null ? PopupCase.Note : id == GroupID ? PopupCase.Update : Notify.CaseOf(model.Events, model.Pr);
        model.Style = style ?? Store?.Settings.AlertStyleFor(one) ?? one.DefaultStyle;
        model.Pinned = HasOffer(model) || model.Run is not null;  // an offer to answer, or a run line, starts open
        model.RowsAlwaysOpen = Store?.Settings.GroupRows == GroupRows.AlwaysExpanded;
        current = new(id, model, autoHide);
        Open(model);
        ScheduleHide(autoHide);
        Announce(NotificationText.Announcement(model));
    }

    /// <summary>Banners hide after `seconds`; alerts stay.</summary>
    private void ScheduleHide(int seconds)
    {
        if (current is not { } entry) return;
        entry.Timer++;
        if (seconds > 0) entry.AutoHide = seconds;  // a message (0) joining a group keeps the group's banner timing
        if (entry.Hovering || StaysUp(entry.Model) || entry.Id == PreviewID) return;
        _ = Hide(entry, entry.Timer, entry.AutoHide > 0 ? entry.AutoHide : Store?.Settings.AutoHideSeconds ?? 8);
    }

    private async Task Hide(Entry entry, int timer, int seconds)
    {
        await Wait(seconds);
        if (!ReferenceEquals(current, entry) || entry.Timer != timer) return;
        LeftAll(entry.Model, ActivityEntry.UsageAction.AutoHidden);
        Remove();
    }

    /// <summary>Closes the pop-up on screen; a closing preview brings back what it set aside (`restore`). What waited for the pointer then comes (`replay`).</summary>
    private void Remove(bool restore = true, bool replay = true)
    {
        if (current is not { } entry) return;
        var preview = entry.Id == PreviewID;
        current = null;
        entry.Timer++;
        Shut(entry.Model);
        if (restore && preview && parked is { } back)
        {
            (parked, current) = (null, back);
            Return(back.Model);
            ScheduleHide(back.AutoHide);
        }
        var pending = entry.Pending.ToList();
        entry.Pending.Clear();
        if (replay) foreach (var change in pending) change();
    }

    // MARK: For `pullping analytics` (Swift: `Analytics`)

    /// <summary>It left the screen this way. Only the first call per appearance counts: a button writes before the close it causes.</summary>
    private void Left(string prID, ActivityEntry.UsageAction usage, string? detail = null)
    {
        if (!seen.Remove(prID, out var x)) return;
        Store?.Record([ActivityEntry.OfUsage(usage, Now, x.Style, x.Need, x.Event, x.Offered, Now.Since(x.At), detail)]);
    }

    private void LeftAll(PanelModel model, ActivityEntry.UsageAction usage) { foreach (var one in model.Rows.Prepend(model)) Left(one.Pr.Id, usage); }

    private void Ran(string prID, Guid action)
    {
        if (action == Automation.HandlerID) Left(prID, ActivityEntry.UsageAction.NewSession);
        else if (action == Automation.HandlerResumeActionID) Left(prID, ActivityEntry.UsageAction.Resume);
        else if (action == Automation.HandlerMenuActionID) Left(prID, ActivityEntry.UsageAction.AgentMenu);
        else Left(prID, ActivityEntry.UsageAction.Run, action.Lower());
    }
}

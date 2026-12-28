namespace PullPing;

/// <summary>A run that waits for its rule's delay: "Starts at 14:30 · Review", or why it would not start now.</summary>
internal sealed record DelayedRun(Guid Id, Guid Rule, string Text);

/// <summary>Runs whose rule waits before starting (`RuleDelay`): what is shown about them, Run Now, Cancel, and the check of GitHub that a run needs when its time comes.</summary>
internal sealed partial class Store
{
    /// <summary>An item's delayed runs, the next one first. (Swift's `delayed(_:)`.)</summary>
    internal ValueList<DelayedRun> DelayedOn(string prID)
    {
        var (file, pr) = (AutomationFile, Tracked.Prs.Find(prID));
        var all = new List<(DateTimeOffset At, DelayedRun Run)>();
        foreach (var q in file.QueuedRuns.Where(x => x.Event.PrID == prID))
        {
            if (q.Delay is not { } delay || file.Automations.FirstOrDefault(x => x.Id == q.AutomationID) is not { } a) continue;
            var at = RuleDelay.StartsAt(q, a, pr);
            var held = !file.Enabled ? "Waits: Run Automations is off" : IsPaused ? "Waits: PullPing is paused"
                : RuleDelay.Unfit(q, a, pr, pr is null ? null : AccountOf(pr.AccountID), file.Runs, file.Sessions) is { } why ? $"Won't start: {why}" : null;
            all.Add((at, new(delay.Id, a.Id, $"{held ?? RuleDelay.StartsWords(at, Now)} · {a.Name}")));
        }
        return all.OrderBy(x => x.At).Select(x => x.Run).ToValueList();
    }

    /// <summary>The pop-up's line for the next one, with Run Now and Cancel.</summary>
    internal (RunLine Line, ValueList<PanelAction> Actions)? StartsLine(string prID)
    {
        var all = DelayedOn(prID);
        if (all.Count == 0) return null;
        var next = all[0];
        return (new(RunLine.Phases.Waiting, next.Text + (all.Count > 1 ? $" (+{all.Count - 1} more)" : "")) { Id = next.Id },
        [
            new(next.Rule, "Run Now", new($"now|{next.Id}", () => RunDelayed(next.Id))) { Glyph = Glyphs.Run },
            new(next.Rule, "Cancel", new($"cancel|{next.Id}", () => CancelDelayed(next.Id))),
        ]);
    }

    /// <summary>Run Now: the Run menu's run (its exemptions and its refusals), for the event that waited; `Admit` takes it from the queue, so it starts once.</summary>
    internal void RunDelayed(Guid id)
    {
        Reload();
        if (AutomationFile.QueuedRuns.FirstOrDefault(x => x.Delay?.Id == id) is not { } q || Tracked.Prs.Find(q.Event.PrID) is not { } pr ||
            AutomationFile.Automations.FirstOrDefault(x => x.Id == q.AutomationID) is not { } a) return;
        if ((AutomationFile.Enabled ? RunBlocked(a, pr) : "Run Automations is off") is { } why) { RunFailed($"{a.Name} didn't run", why, a.Id, pr.Id); return; }
        Run(a, pr.Id, q.Event, false, OpenFocus.Show, [], false, false, new() { From = [QueueEntry.Of(q)] });
        Reload();
    }

    internal void CancelDelayed(Guid id)
    {
        var head = AutomationFile.QueuedRuns.FirstOrDefault(x => x.Delay?.Id == id) is { } waiting ? Tracked.Prs.Find(waiting.Event.PrID)?.HeadOID : null;
        QueuedRun? gone = null;
        if (Change(file => gone = RuleDelay.Cancel(id, file, head, Clock.Now)) && gone is not null) NoteDelayed(gone, "cancelled before it started");
        Reload();
    }

    /// <summary>Runs whose rule was turned off or removed, here or from the command line, go at once. true = some did.</summary>
    private bool DropCancelledDelays()
    {
        if (RuleDelay.Cancelled(AutomationFile).Count == 0) return false;
        ValueList<(QueuedRun Run, string Why)> gone = [];
        if (!Change(file =>
        {
            gone = RuleDelay.Cancelled(file);
            foreach (var (run, _) in gone) RuleDelay.Take(run.Delay!.Id, file);
        })) return false;
        foreach (var (run, why) in gone) NoteDelayed(run, $"not started: {why} while it waited");
        return true;
    }

    private void NoteDelayed(QueuedRun q, string text) =>
        Note(RuleOf(q.AutomationID) ?? Stand(q.AutomationID, q.Delay?.Rule ?? ""), Tracked.Prs.Find(q.Event.PrID) ?? q.Placeholder, q.Event.Kind, text);

    /// <summary>Delayed runs that already asked for a check of GitHub when their time came (`RuleDelay.Unchecked`).</summary>
    internal ValueSet<string> AskedDelays { get; set; } = [];

    /// <summary>
    /// The clock: a run whose time came starts only on fresh state, so it asks for one check of GitHub. Once each: when that check fails, the usual ones go on
    /// and it starts with the first that works.
    /// </summary>
    internal bool WantsDelayPoll(DateTimeOffset? now = null)
    {
        if (!AutomationFile.Enabled || IsPaused) return false;
        var asked = AskedDelays;
        AskedDelays = RuleDelay.Unchecked(AutomationFile.QueuedRuns, AutomationFile.Automations, Tracked, now ?? Clock.Now);
        return !AskedDelays.IsSubsetOf(asked);
    }
}

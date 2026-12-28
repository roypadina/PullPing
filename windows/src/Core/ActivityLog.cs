using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>
/// One line of the activity log: an event PullPing saw and what it did with it, a run it started, or (`Action`) what I did
/// with a pop-up (local usage analytics, `UsageReport`: the entries never leave this computer, no titles or text; not shown in Activity).
/// Its constructors with a meaning are `OfEvent`, `OfRun`, `OfBackground`, `OfSetting`, `OfLinkRemoved`, `OfUsage`.
/// </summary>
internal sealed record ActivityEntry(DateTimeOffset At, ActivityEntry.Kinds Kind)
{
    internal enum Kinds { Event, Run, Handler, Action }

    /// <summary>How a pop-up item left the screen (`Kinds.Action`), or `WindowOpened`.</summary>
    internal enum UsageAction
    {
        /// <summary>
        /// Its buttons: Open (the item, or the group block's Open PullPing), an automation's Run (`Automation` = its id), Handle
        /// with Agent's Resume Session / New Session / other choices, Snooze (`Automation` = the option), Mute, Dismiss.
        /// </summary>
        Open, OpenApp, Run, Resume, NewSession, AgentMenu, Snooze, Mute, DismissItem,
        /// <summary>Closed without acting: its close button (the pop-up's or the group row's), Close All, the auto-hide timer.</summary>
        Dismissed, DismissedRow, ClosedAll, AutoHidden,
        /// <summary>PullPing took it away: handled elsewhere (the list, the menu) or it no longer asks (a review done meanwhile).</summary>
        Resolved,
        /// <summary>The main window opened (no pop-up).</summary>
        WindowOpened,
    }

    /// <summary>What the notification panel did with an event; `NotShown` comes with a `Quiet` reason.</summary>
    internal enum Panels { Banner, Alert, NotShown }

    /// <summary>
    /// Why an event showed no panel, in the order `Store.Show` checks.
    /// `ActivityOnly`: the event asks nothing of me (`Notify.Reason` null). `StyleOff`: its reason is Off in Settings
    /// (before 0.7.0: its kind). `Bot`: by a bot or CI, silenced by `AppSettings.IgnoreBots`.
    /// </summary>
    internal enum Quiets { Own, ActivityOnly, NotificationsOff, Paused, Muted, Snoozed, StyleOff, Bot, Dismissed }

    /// <summary>
    /// A background run's step in the log: started, its draft ready, failed (also cancelled, timed out, interrupted), not
    /// started (a cap or a gate), its draft discarded or posted.
    /// </summary>
    internal enum Stages { Started, Ready, Failed, Refused, Discarded, Posted }

    /// <summary>The account's login, kept after the account is removed.</summary>
    internal string Account { get; init; } = "";
    internal Guid? AccountID { get; init; }
    internal string? PrID { get; init; }
    internal string Repo { get; init; } = "";
    internal int Number { get; init; }
    /// <summary>Written by others on GitHub: cleaned, at most 200 characters.</summary>
    internal string Title { get; init; } = "";
    internal Url? Url { get; init; }
    // Events (runs: the event that started them, if any).
    internal EventKind? Event { get; init; }
    internal string? Actor { get; init; }
    internal string? Summary { get; init; }
    internal Panels? Panel { get; init; }
    internal Quiets? Quiet { get; init; }
    internal bool? Phone { get; init; }
    internal bool? Own { get; init; }
    /// <summary>What the event asked of me (`Notify.Reason`); null = Activity only, and on lines from before 0.7.0.</summary>
    internal NeedReason? Need { get; init; }
    // Runs and Handle with Agent launches.
    internal string? Automation { get; init; }
    internal bool? Ok { get; init; }
    internal string? Error { get; init; }
    /// <summary>Background runs: the run's id (its draft) and what happened to it.</summary>
    internal string? RunID { get; init; }
    internal Stages? Stage { get; init; }
    // Actions (`Kinds.Action`; `Event`, `Need` and `Automation` as above).
    internal UsageAction? Usage { get; init; }
    /// <summary>The pop-up's style (`Digest`: a group block row).</summary>
    internal AlertStyle? Style { get; init; }
    /// <summary>Seconds from shown to `Usage`.</summary>
    internal double? Seconds { get; init; }
    /// <summary>The pop-up carried an automation's Run button (an ask-mode rule's offer).</summary>
    internal bool? Offered { get; init; }

    /// <summary>The item it is about; its address says whether that is a discussion.</summary>
    internal PRRef Ref => new(Repo, Number, Url?.Text ?? "");

    internal ActivityEntry(DateTimeOffset at, Kinds kind, TrackedPR pr, string account) : this(at, kind) =>
        (Account, AccountID, PrID, Repo, Number, Title, Url) = (account, pr.AccountID, pr.Id, pr.Repo, pr.Number, PromptTemplate.Clean(pr.Title, 200), pr.Url);

    /// <summary>A poll event or reminder and what PullPing did with it.</summary>
    internal static ActivityEntry OfEvent(PREvent e, TrackedPR pr, string account, Panels panel, Quiets? quiet, bool phone, UpdateRules updates, DateTimeOffset at) => new(at, Kinds.Event, pr, account)
    {
        Url = e.Url ?? pr.Url, Event = e.Kind, Actor = e.Actor, Summary = e.Summary.Length == 0 ? null : e.Summary, Panel = panel, Quiet = quiet, Phone = phone,
        Own = e.IsOwn && e.Bot != true ? true : null, Need = quiet == Quiets.ActivityOnly ? null : Notify.Reason(e, pr, updates),
    };

    /// <summary>
    /// A launch PullPing started (app or `pullping run`); `error` null = it started. `scenario` / `prompt`: the handler's run name
    /// (`AutomationCLI.RunName`). One that did not start for a reason: `with { Ok = null, Error = "not started: …" }`.
    /// </summary>
    internal static ActivityEntry OfRun(Automation a, TrackedPR pr, string account, EventKind? e, string? error, DateTimeOffset at, Scenario? scenario = null, bool prompt = true) =>
        new(at, a.Id == PullPing.Automation.HandlerID ? Kinds.Handler : Kinds.Run, pr, account) { Event = e, Automation = AutomationCLI.RunName(a, scenario, prompt), Ok = error is null, Error = error };

    /// <summary>A background run's step; `what` the action ("Review in Background") or, posted, "Review: Request changes as @login".</summary>
    internal static ActivityEntry OfBackground(string what, Stages stage, TrackedPR pr, string account, string? runID, DateTimeOffset at, string? error = null) =>
        new(at, Kinds.Run, pr, account) { Automation = what, Stage = stage, RunID = runID, Ok = stage == Stages.Failed ? false : stage == Stages.Refused ? null : true, Error = error };

    /// <summary>A switch a `pullping` command flipped, with no pull request: "Background Runs" · "Turned on" · "From the command line".</summary>
    internal static ActivityEntry OfSetting(string setting, string what, string by, DateTimeOffset at) =>
        new(at, Kinds.Run) { Title = setting, Automation = what, Summary = "From the command line" + (by.Length == 0 ? "" : $" (by {by})"), Ok = true };

    /// <summary>
    /// A session link the cleanup removed (`SessionCleanup`): "Linked Sessions" · "Removed octo-org/widgets #12" · "Merged
    /// Nov 20, 2026 · session 1a2b3c4d". No `PrID` (the item may not be tracked), so it is no run in `pullping analytics`.
    /// </summary>
    internal static ActivityEntry OfLinkRemoved(SessionLink link, SessionCleanup.Item item, DateTimeOffset at)
    {
        var state = item.State == PRState.Merged ? "Merged" : "Closed";
        var date = item.ClosedAt is { } closedAt ? AbbreviatedDate(closedAt) : "";
        return new(at, Kinds.Run)
        {
            Repo = link.Pr.Repo,
            Number = link.Pr.Number,
            Title = "Linked Sessions",
            Url = link.Pr.Discussion == true ? PullPing.Url.Parse(link.Pr.Text) : null,  // Ref reads the kind from it.
            Automation = $"Removed {link.Pr.InWords}",
            Summary = $"{state} {date} · session {Text.Prefix(link.SessionID, 8)}",
            Ok = true,
        };
    }

    private static string AbbreviatedDate(DateTimeOffset date)
    {
        var culture = CultureInfo.CurrentCulture;
        // Keep the local order and punctuation of the date while dropping the weekday and shortening the month.
        var pattern = Regex.Replace(culture.DateTimeFormat.LongDatePattern, @"\A\(?dddd?\)?[,\s]*|[,\s]*\(?dddd?\)?", "",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return date.ToLocalTime().ToString(pattern.Replace("MMMM", "MMM", StringComparison.Ordinal), culture);
    }

    /// <summary>A pop-up item that left the screen, or the window opening (`style` null). No pull request fields: nothing written by others.</summary>
    internal static ActivityEntry OfUsage(UsageAction usage, DateTimeOffset at, AlertStyle? style = null, NeedReason? need = null, EventKind? e = null, bool offered = false, double? seconds = null, string? detail = null) =>
        new(at, Kinds.Action) { Usage = usage, Style = style, Need = need, Event = e, Offered = offered ? true : null, Seconds = seconds, Automation = detail };

    /// <summary>Lenient: a missing or unreadable field takes its default; only `at` and `kind` are required.</summary>
    internal static ActivityEntry FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("at", Json.IsoDate), o.Need("kind", Json.Word<Kinds>))
        {
            Account = o.Try("account", Json.Text) ?? "", AccountID = o.Try("accountID", Json.Guid), PrID = o.Try("prID", Json.Text), Repo = o.Try("repo", Json.Text) ?? "",
            Number = o.Try("number", Json.Int) ?? 0, Title = o.Try("title", Json.Text) ?? "", Url = o.Try("url", Json.Url), Event = o.Try("event", Json.Word<EventKind>),
            Actor = o.Try("actor", Json.Text), Summary = o.Try("summary", Json.Text), Panel = o.Try("panel", Json.Word<Panels>), Quiet = o.Try("quiet", Json.Word<Quiets>),
            Phone = o.Try("phone", Json.Flag), Own = o.Try("own", Json.Flag), Need = o.Try("need", Json.Word<NeedReason>), Automation = o.Try("automation", Json.Text), Ok = o.Try("ok", Json.Flag),
            Error = o.Try("error", Json.Text), RunID = o.Try("runID", Json.Text), Stage = o.Try("stage", Json.Word<Stages>), Usage = o.Try("usage", Json.Word<UsageAction>),
            Style = o.Try("style", Json.Word<AlertStyle>), Seconds = o.Try("seconds", Json.Double), Offered = o.Try("offered", Json.Flag),
        };
    }

    internal JsonObject ToJson() => Json.Object(("at", At.Iso()), ("kind", Kind.Raw()), ("account", Account), ("accountID", AccountID?.Upper()), ("prID", PrID), ("repo", Repo), ("number", Number),
        ("title", Title), ("url", Url?.Text), ("event", Event?.Raw()), ("actor", Actor), ("summary", Summary), ("panel", Panel?.Raw()), ("quiet", Quiet?.Raw()), ("phone", Phone), ("own", Own),
        ("need", Need?.Raw()), ("automation", Automation), ("ok", Ok), ("error", Error), ("runID", RunID), ("stage", Stage?.Raw()), ("usage", Usage?.Raw()), ("style", Style?.Raw()),
        ("seconds", Seconds), ("offered", Offered));

    /// <summary>"Review approved · alice", "Ran Fix CI", "Failed: Fix CI", "Asked: Fix CI": the app row and `pullping activity`.</summary>
    internal string What
    {
        get
        {
            if (Usage is { } usage) return $"Pop-up: {usage.Raw()}";
            if (Stage is { } stage) return $"{stage.Label}: {Automation ?? ""}";
            if (PrID is null && Kind != Kinds.Event) return Automation ?? "";  // A setting or a removed link.
            if (Kind != Kinds.Event) return (Ok == false ? "Failed: " : Ok is null ? "Asked: " : "Ran ") + (Automation ?? "");
            var label = Event?.Label ?? "";
            return Actor is null or "" or "CI" ? label : $"{label} · {Actor}";
        }
    }
    /// <summary>"banner, phone", "not shown: muted", "OK", "failed: &lt;error&gt;"; a run not started (`Ok` null): why.</summary>
    internal string Outcome
    {
        get
        {
            if (Kind != Kinds.Event) return Ok == false ? $"failed: {Error ?? ""}" : Ok is null ? Error ?? "" : "OK";
            var panel = Quiet is { } quiet ? $"not shown: {quiet.Label}" : Panel?.Raw() ?? "not shown";
            return Phone == true ? $"{panel}, phone" : panel;
        }
    }
}

internal static class ActivityText
{
    extension(ActivityEntry.UsageAction action)
    {
        /// <summary>A button on the pop-up was used.</summary>
        internal bool Acted => action <= ActivityEntry.UsageAction.DismissItem;
        /// <summary>Closed or timed out without a button.</summary>
        internal bool Ignored => action is >= ActivityEntry.UsageAction.Dismissed and <= ActivityEntry.UsageAction.AutoHidden;
    }

    extension(ActivityEntry.Quiets quiet)
    {
        /// <summary>"Not shown: muted" (app) and the CLI.</summary>
        internal string Label => quiet switch
        {
            ActivityEntry.Quiets.Own => "your own",
            ActivityEntry.Quiets.ActivityOnly => "activity only",
            ActivityEntry.Quiets.NotificationsOff => "notifications off",
            ActivityEntry.Quiets.StyleOff => "off in Settings",
            ActivityEntry.Quiets.Bot => "a bot",
            _ => quiet.Raw(),
        };

        /// <summary>
        /// null = the event gets a panel. `offered`: an ask-mode automation offers a Run button on it, which shows the panel
        /// whatever its reason and style, also for an own event. A dismissed item is quiet only for what does not bring it back (`Attention.BringsBack`).
        /// (Swift's `Quiet.reason`.)
        /// </summary>
        internal static ActivityEntry.Quiets? Reason(PREvent e, TrackedPR pr, AppSettings settings, bool offered, DateTimeOffset now)
        {
            if (e.IsOwn && !offered) return e.Bot == true ? ActivityEntry.Quiets.Bot : ActivityEntry.Quiets.Own;
            var need = Notify.Reason(e, pr, settings.Updates);
            if (need is null && !offered) return ActivityEntry.Quiets.ActivityOnly;
            if (!settings.NotificationsEnabled) return ActivityEntry.Quiets.NotificationsOff;
            if (settings.IsPaused(now)) return ActivityEntry.Quiets.Paused;
            if (pr.Muted) return ActivityEntry.Quiets.Muted;
            if (pr.Hidden) return ActivityEntry.Quiets.Dismissed;
            if ((pr.SnoozedUntil ?? Dates.DistantPast) > now) return ActivityEntry.Quiets.Snoozed;
            if (!offered && need is { } reason && settings.NeedStyle(reason) == NotificationStyle.Off) return ActivityEntry.Quiets.StyleOff;
            return null;
        }
    }

    extension(ActivityEntry.Stages stage)
    {
        internal string Label => stage switch
        {
            ActivityEntry.Stages.Started => "Started",
            ActivityEntry.Stages.Ready => "Ready",
            ActivityEntry.Stages.Failed => "Failed",
            ActivityEntry.Stages.Refused => "Not started",
            ActivityEntry.Stages.Discarded => "Discarded",
            _ => "Posted",
        };
    }
}

/// <summary>
/// `activity.jsonl` beside state.json: one JSON object per line, oldest first. Appends never rewrite the file; `Compact` drops
/// entries past the kept days or `MaxEntries` with one whole rewrite. File work runs on a background task, never the caller's. `done` is called there.
/// </summary>
internal sealed class ActivityLog(string? file)
{
    internal const int MaxEntries = 5000;
    private readonly Lock gate = new();
    private Task pending = Task.CompletedTask;
    private ValueList<ActivityEntry> entries = [];

    /// <summary>`PULLPING_ACTIVITY=&lt;path&gt;` points the app and the CLI at another file (tests, scratch runs).</summary>
    internal static string DefaultPath(IReadOnlyDictionary<string, string>? env = null) => Paths.Data(env ?? Paths.Environment, "PULLPING_ACTIVITY", "activity.jsonl");

    /// <summary>null = memory only (demo, pictures).</summary>
    internal string? File { get; } = file;

    internal void Append(IReadOnlyList<ActivityEntry> @new, Action<ValueList<ActivityEntry>>? done = null)
    {
        if (@new.Count == 0) return;
        var added = @new.ToValueList();
        Enqueue(() =>
        {
            if (File is { } path) Write(added, path);
            entries = entries.Concat(added).TakeLast(MaxEntries).ToValueList();
            done?.Invoke(entries);
        });
    }

    internal void Compact(int days, DateTimeOffset now, Action<ValueList<ActivityEntry>>? done = null) => Enqueue(() =>
    {
        if (File is { } path)
        {
            try
            {
                // Keep the read and replacement under the appenders' lock so a written line cannot be lost in between.
                using var held = Files.Lock(path + ".lock", Files.Patience);
                var disk = ReadLines(path);
                entries = Compacted(disk, days, now);
                if (entries.Count < disk.Count) Rewrite(entries, path);
            }
            catch (Exception e) when (IsFileError(e)) { EventLog.Error("activity", "activity compaction failed", e); }
        }
        else entries = Compacted(entries, days, now);
        done?.Invoke(entries);
    });

    /// <summary>Waits for the queued file work (tests, quit).</summary>
    internal void Flush()
    {
        Task queued;
        lock (gate) queued = pending;
        queued.GetAwaiter().GetResult();
    }

    internal static ValueList<ActivityEntry> Compacted(IReadOnlyList<ActivityEntry> entries, int days, DateTimeOffset now)
    {
        var cutoff = now.Plus(-(double)days * 86_400);
        return entries.Where(entry => entry.At >= cutoff).TakeLast(MaxEntries).ToValueList();
    }

    internal static ValueList<ActivityEntry> Read(string file)
    {
        try { return ReadLines(file); }
        catch (Exception e) when (IsFileError(e)) { return []; }
    }

    /// <summary>One write per line, so the app and `pullping run` can both append. The CLI's path. A file failure is logged.</summary>
    internal static void Write(IReadOnlyList<ActivityEntry> entries, string appendingTo)
    {
        try
        {
            AppHome.Guard(appendingTo);
            using var held = Files.Lock(appendingTo + ".lock", Files.Patience);
            using var stream = new FileStream(appendingTo, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            foreach (var line in Lines(entries)) stream.Write(line);
        }
        catch (Exception e) when (IsFileError(e)) { EventLog.Error("activity", "activity append failed", e); }
    }

    private void Enqueue(Action work)
    {
        lock (gate) pending = pending.ContinueWith(_ => work(), TaskScheduler.Default);
    }

    private static ValueList<ActivityEntry> ReadLines(string file)
    {
        if (Files.Read(file) is not { } data) return [];
        var entries = new List<ActivityEntry>();
        foreach (var range in data.AsSpan().Split((byte)'\n'))
        {
            var line = data.AsSpan()[range];
            if (line.IsEmpty) continue;
            try { entries.Add(ActivityEntry.FromJson(Json.Parse(line))); }
            catch (DecodeException) { }  // A corrupt line does not affect the rest of the log.
        }
        return entries.ToValueList();
    }

    private static void Rewrite(ValueList<ActivityEntry> entries, string file)
    {
        using var data = new MemoryStream();
        foreach (var line in Lines(entries)) data.Write(line);
        Files.Write(file, data.GetBuffer().AsSpan(0, (int)data.Length));
    }

    private static IEnumerable<byte[]> Lines(IReadOnlyList<ActivityEntry> entries)
    {
        foreach (var entry in entries)
        {
            // JSON cannot represent a non-finite duration. Leave out that entry as Swift's encoder does.
            if (entry.Seconds is { } seconds && !double.IsFinite(seconds)) continue;
            yield return Encoding.UTF8.GetBytes(Json.Write(entry.ToJson(), JsonStyle.Line) + "\n");
        }
    }

    private static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException or TimeoutException or ArgumentException
        or NotSupportedException or InvalidOperationException;
}

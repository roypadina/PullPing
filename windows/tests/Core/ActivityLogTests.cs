using System.Globalization;
using static PullPing.TestSupport;

namespace PullPing.Tests;

// The event, seeded-history and CLI cases exercise Notify, EventEngine and AutomationCLI from other packages.
public sealed class ActivityLogTests : IDisposable
{
    private readonly TestFolder dir = new();
    private readonly Guid accountID = Guid.NewGuid();
    private string File => dir["activity.jsonl"];

    public void Dispose() => dir.Dispose();

    private TrackedPR Pr(int number = 12) => new($"PR_{number}", accountID, T0)
    {
        Repo = "octo-org/widgets", Number = number, Title = "Add\nwidget cache",
        Url = new($"https://github.com/octo-org/widgets/pull/{number}"),
    };

    private static PREvent Event(EventKind kind = EventKind.Comment, string actor = "alice", bool own = false) =>
        new("E", "PR_12", kind, actor, T0, "Looks good", null, own);

    private ActivityEntry Entry(DateTimeOffset at, int number = 12) => new(at, ActivityEntry.Kinds.Event, Pr(number), Me)
    {
        Event = EventKind.Comment, Actor = "alice", Summary = "Looks good", Panel = ActivityEntry.Panels.Banner, Phone = false,
    };

    [Fact]
    public void TestAppendThenReadRoundTrips()
    {
        var log = new ActivityLog(File);
        ValueList<ActivityEntry> entries = [Entry(T0), ActivityEntry.OfRun(new Automation("Fix CI", [EventKind.CiFailed], "~"), Pr(), Me, EventKind.CiFailed,
            "Working directory is not an existing folder: /x", T0.Plus(1))];
        ValueList<ActivityEntry> seen = [];
        log.Append(entries, value => seen = value);
        log.Append([Entry(T0.Plus(2))]);
        log.Flush();
        Assert.Equal(entries, seen);
        var read = ActivityLog.Read(File);
        Assert.Equal(entries.Add(Entry(T0.Plus(2))), read);
        Assert.Equal("Add widget cache", read[0].Title);
        Assert.Equal(new Url("https://github.com/octo-org/widgets/pull/12"), read[0].Url);
        Assert.Equal(ActivityEntry.Kinds.Run, read[1].Kind);
        Assert.Equal("Failed: Fix CI", read[1].What);
        Assert.Equal("failed: Working directory is not an existing folder: /x", read[1].Outcome);
        Assert.Equal(3, dir.Text("activity.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void TestCorruptAndPartialLinesAreSkippedOrLenient()
    {
        var good = Json.Write(Entry(T0).ToJson(), JsonStyle.Line);
        dir.Write(string.Join('\n', good, "{not json", """{"at":"2027-01-15T08:00:00Z"}""",
            """{"at":"2027-01-15T08:00:00Z","kind":"event","quiet":"someday","number":"x"}"""), "activity.jsonl");
        var read = ActivityLog.Read(File);
        Assert.Equal(2, read.Count);
        Assert.Equal(Entry(T0), read[0]);
        Assert.Null(read[1].Quiet);
        Assert.Equal(0, read[1].Number);
        Assert.Empty(ActivityLog.Read(dir["missing.jsonl"]));
    }

    [Fact]
    public void TestCompactKeepsDaysAndCapAndRewritesTheFile()
    {
        var old = Enumerable.Range(0, 3).Select(i => Entry(T0.Plus(-40 * 86_400 + i))).ToArray();
        var recent = Enumerable.Range(0, ActivityLog.MaxEntries + 2).Select(i => Entry(T0.Plus(-86_400 + i))).ToArray();
        ActivityLog.Write([.. old, .. recent], File);
        var log = new ActivityLog(File);
        ValueList<ActivityEntry> seen = [];
        log.Compact(30, T0, value => seen = value);
        log.Flush();
        Assert.Equal(ActivityLog.MaxEntries, seen.Count);
        Assert.Equal(recent[2], seen[0]);
        Assert.Equal(seen, ActivityLog.Read(File));
        Assert.Equal<ValueList<ActivityEntry>>([Entry(T0)], ActivityLog.Compacted([.. old, Entry(T0)], 7, T0));
    }

    [Fact]
    public void TestMemoryOnlyLogKeepsEntries()
    {
        var log = new ActivityLog(null);
        ValueList<ActivityEntry> seen = [];
        log.Append([Entry(T0)], value => seen = value);
        log.Flush();
        Assert.Equal<ValueList<ActivityEntry>>([Entry(T0)], seen);
    }

    [Fact]
    public void TestQuietReasons()
    {
        var settings = new AppSettings();
        var pr = Pr() with { Roles = [Role.Author] };
        ActivityEntry.Quiets? Reason(PREvent? e = null, bool offered = false) =>
            ActivityEntry.Quiets.Reason(e ?? Event(), pr, settings, offered, T0);

        Assert.Null(Reason());
        Assert.Equal(ActivityEntry.Quiets.Own, Reason(Event(actor: Me, own: true)));
        Assert.Null(Reason(Event(EventKind.Merged, actor: Me, own: true), offered: true));
        Assert.Equal(ActivityEntry.Quiets.ActivityOnly, Reason(Event(EventKind.Labeled)));
        Assert.Null(Reason(Event(EventKind.Merged)));
        settings = settings with { UpdateKinds = settings.UpdateKinds.Remove(EventKind.Merged) };
        Assert.Equal(ActivityEntry.Quiets.ActivityOnly, Reason(Event(EventKind.Merged)));
        settings = settings with { UpdateKinds = settings.UpdateKinds.Add(EventKind.Merged) };
        settings = settings with { NeedStyles = settings.NeedStyles.SetItem(NeedReason.Update, NotificationStyle.Off) };
        Assert.Equal(ActivityEntry.Quiets.StyleOff, Reason(Event(EventKind.Merged)));
        Assert.Null(Reason(Event(EventKind.Labeled), offered: true));
        settings = settings with { NeedStyles = settings.NeedStyles.SetItem(NeedReason.NewComments, NotificationStyle.Off) };
        Assert.Equal(ActivityEntry.Quiets.StyleOff, Reason());
        Assert.Null(Reason(offered: true));
        settings = settings with { NeedStyles = settings.NeedStyles.SetItem(NeedReason.NewComments, NotificationStyle.Banner) };
        pr = pr with { SnoozedUntil = T0.Plus(60) };
        Assert.Equal(ActivityEntry.Quiets.Snoozed, Reason());
        pr = pr with { Muted = true };
        Assert.Equal(ActivityEntry.Quiets.Muted, Reason());
        settings = settings with { PausedUntil = T0.Plus(60) };
        Assert.Equal(ActivityEntry.Quiets.Paused, Reason());
        settings = settings with { NotificationsEnabled = false };
        Assert.Equal(ActivityEntry.Quiets.NotificationsOff, Reason());
        Assert.Equal(ActivityEntry.Quiets.Own, Reason(Event(own: true)));
        pr = pr with { Hidden = true, Muted = false, SnoozedUntil = null };
        settings = new AppSettings();
        Assert.Equal(ActivityEntry.Quiets.Dismissed, Reason());
        pr = pr with { Hidden = false };
        Assert.Null(Reason());
        pr = pr with { Roles = [Role.Commenter] };
        Assert.Equal(ActivityEntry.Quiets.ActivityOnly, Reason());
    }

    [Fact]
    public void TestEventEntryRecordsTheNeed()
    {
        var mine = Pr() with { Roles = [Role.Author] };
        var entry = ActivityEntry.OfEvent(Event(), mine, Me, ActivityEntry.Panels.Banner, null, false, UpdateRules.Everything, T0);
        Assert.Equal(NeedReason.NewComments, entry.Need);
        var decoded = ActivityEntry.FromJson(Json.Parse(Json.Bytes(entry.ToJson(), JsonStyle.Line)));
        Assert.Equal(NeedReason.NewComments, decoded.Need);
        Assert.Null(ActivityEntry.OfEvent(Event(EventKind.Labeled), mine, Me, ActivityEntry.Panels.NotShown, ActivityEntry.Quiets.ActivityOnly,
            false, UpdateRules.Everything, T0).Need);
        const string old = """{"at":"2026-11-01T10:00:00Z","kind":"event","event":"comment","quiet":"styleOff"}""";
        Assert.Null(ActivityEntry.FromJson(Json.Parse(old)).Need);
    }

    [Fact]
    public void TestEventEntryRecordsWhatHappened()
    {
        var shown = ActivityEntry.OfEvent(Event(EventKind.CiFailed, "CI"), Pr(), Me, ActivityEntry.Panels.Alert, null, true, UpdateRules.Everything, T0);
        Assert.Equal("CI failed", shown.What);
        Assert.Equal("alert, phone", shown.Outcome);
        Assert.Null(shown.Own);
        var mine = ActivityEntry.OfEvent(Event(actor: Me, own: true), Pr(), Me, ActivityEntry.Panels.NotShown, ActivityEntry.Quiets.Own, false, UpdateRules.Everything, T0);
        Assert.Equal("Comment added · dana", mine.What);
        Assert.Equal("not shown: your own", mine.Outcome);
        Assert.True(mine.Own);
        var handler = ActivityEntry.OfRun(Automation.DefaultHandler(), Pr(), Me, null, null, T0);
        Assert.Equal(ActivityEntry.Kinds.Handler, handler.Kind);
        Assert.Equal("Ran Handle with Agent (new session)", handler.What);
        Assert.Equal("OK", handler.Outcome);
    }

    // Seeded history is skipped by the app. A recent mention and later own events are logged.
    [Fact]
    public void TestSeededFlag()
    {
        var account = Guid.NewGuid();
        var snapshot = Snap(timeline: [Node("IC_1", "alice", T0.Plus(-600), body: "Nice"), Node("IC_2", Me, T0.Plus(-500), body: "Thanks"),
            Node("IC_3", "carol", T0.Plus(-60), body: "@dana look")]);
        var (pr, seededEvents) = EventEngine.Diff(null, snapshot, Me, account, false, false, T0);
        Assert.Equal(["IC_1", "IC_2"], seededEvents.Where(e => e.Seeded == true).Select(e => e.Id));
        Assert.Null(seededEvents.FirstOrDefault(e => e.Id == "IC_3")?.Seeded);
        var later = Snap(timeline: snapshot.Timeline.Add(Node("IC_4", Me, T0.Plus(60), body: "Done")), updatedAt: T0.Plus(60));
        var (_, events) = EventEngine.Diff(pr, later, Me, account, false, false, T0.Plus(120));
        Assert.Equal(["IC_4"], events.Select(e => e.Id));
        Assert.True(events[0].IsOwn);
        Assert.Null(events[0].Seeded);
    }

    private CliResult RunCli(params string[] args) =>
        AutomationCLI.Run(args, new AutomationStore(dir["automations.json"]), dir.Env(("PULLPING_ACTIVITY", File)), T0);

    private CliResult Cli(params string[] args) => RunCli(["activity", .. args]);

    [Fact]
    public void TestCLIFiltersAndJSON()
    {
        Assert.Equal("No activity.", Cli().Output);
        var muted = ActivityEntry.OfEvent(Event(EventKind.ReviewApproved), Pr(), Me, ActivityEntry.Panels.NotShown, ActivityEntry.Quiets.Muted,
            false, UpdateRules.Everything, T0.Plus(-7200));
        ActivityLog.Write([muted, Entry(T0.Plus(-1800), 7), Entry(T0.Plus(-60))], File);

        var all = Cli();
        Assert.Equal(0, all.Status);
        var lines = all.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.EndsWith("  octo-org/widgets #12  Comment added · alice  → banner  Add widget cache", lines[0]);
        Assert.Contains("Review approved · alice  → not shown: muted", lines[2]);

        int LineCount(params string[] args) => Cli(args).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.Equal(1, LineCount("--limit", "1"));
        Assert.Equal(2, LineCount("--since", "1h"));
        Assert.Equal(1, LineCount("--since", Iso(T0.Plus(-120))));
        Assert.Equal(1, LineCount("--pr", "https://github.com/octo-org/widgets/pull/7"));
        Assert.Equal(2, LineCount("--pr", "OCTO-org/widgets#12", "--since", "3h"));

        var json = Cli("--json", "--limit", "2");
        Assert.Equal(0, json.Status);
        var decoded = Json.List(Json.Parse(json.Output), ActivityEntry.FromJson);
        Assert.Equal([12, 7], decoded.Select(e => e.Number));

        Assert.Equal(2, Cli("--since", "yesterday").Status);
        Assert.Equal(2, Cli("--limit", "0").Status);
        Assert.Equal(2, Cli("--pr", "nope").Status);
        Assert.StartsWith("Usage: pullping activity", Cli("--help").Output);
        Assert.Contains("pullping session set", RunCli("--help").Output);
    }

    [Fact]
    public void TestSinceParsing()
    {
        Assert.Equal(T0.Plus(-1800), AutomationCLI.SinceDate("30m", T0));
        Assert.Equal(T0.Plus(-172_800), AutomationCLI.SinceDate("2d", T0));
        Assert.Equal(T0, AutomationCLI.SinceDate(Iso(T0), T0));
        Assert.Equal(new DateTime(2026, 11, 1), AutomationCLI.SinceDate("2026-11-01", T0)?.LocalDateTime);
        Assert.Null(AutomationCLI.SinceDate("-1h", T0));
        Assert.Null(AutomationCLI.SinceDate("h", T0));
    }

    [Fact]
    public void TestQuietReminder()
    {
        var settings = new AppSettings();
        var pr = Pr() with { Roles = [Role.Commenter] };
        var reminder = Event(EventKind.Reminder, "PullPing");
        ActivityEntry.Quiets? Reason() => ActivityEntry.Quiets.Reason(reminder, pr, settings, false, T0);
        Assert.Null(Reason());
        pr = pr with { SnoozedUntil = T0.Plus(60) };
        Assert.Equal(ActivityEntry.Quiets.Snoozed, Reason());
        pr = pr with { Muted = true };
        Assert.Equal(ActivityEntry.Quiets.Muted, Reason());
        settings = settings with { PausedUntil = T0.Plus(60) };
        Assert.Equal(ActivityEntry.Quiets.Paused, Reason());
    }

    [Fact]
    public void ActivityLinesMatchSwiftVectors()
    {
        Vector.Each("codec-live-activity", one =>
        {
            using var folder = new TestFolder();
            var source = folder.Write(Json.Text(one.Input.At("text")), "input.jsonl");
            ActivityLog.Write(ActivityLog.Read(source), folder["output.jsonl"]);
            Assert.Equal(Json.Text(one.Expected.At("text")), folder.Text("output.jsonl"));
        }, one => Json.AsText(one.Input.At("kind")) == "activity");
    }

    [Fact]
    public async Task AppendAndCompactWaitForTheSameFileLock()
    {
        var old = ActivityEntry.OfSetting("Background Runs", "Turned off", "", T0.Plus(-40 * 86_400));
        var recent = ActivityEntry.OfSetting("Background Runs", "Turned on", "", T0);
        var next = ActivityEntry.OfUsage(ActivityEntry.UsageAction.WindowOpened, T0.Plus(1));
        ActivityLog.Write([old, recent], File);
        var log = new ActivityLog(File);
        using var started = new ManualResetEventSlim();
        var compacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancel = TestContext.Current.CancellationToken;
        Task write;
        using (Files.Lock(File + ".lock", TimeSpan.Zero))
        {
            log.Compact(30, T0, _ => compacted.SetResult());
            // A thread of its own, and no await: on a busy machine the pool can be later than the 2 seconds a writer waits.
            write = Task.Factory.StartNew(() =>
            {
                started.Set();
                ActivityLog.Write([next], File);
            }, cancel, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            started.Wait(cancel);
            Thread.Sleep(100);
            Assert.False(write.IsCompleted);
            Assert.False(compacted.Task.IsCompleted);
            Assert.Equal<ValueList<ActivityEntry>>([old, recent], ActivityLog.Read(File));
        }
        await Task.WhenAll(write, compacted.Task).WaitAsync(cancel);
        Assert.Equal<ValueList<ActivityEntry>>([recent, next], ActivityLog.Read(File));
    }

    [Theory]
    [InlineData("en-US", "Nov 20, 2026")]
    [InlineData("fr-FR", "20 nov. 2026")]
    public void RemovedLinkUsesTheCurrentCulture(string language, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language);
            var link = new SessionLink(new PRRef("octo-org/widgets", 12, discussion: true), AgentKind.Claude, "a1b2c3d4e5f6", "", T0, "cli", Me);
            var closedAt = new DateTimeOffset(new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Local));
            var entry = ActivityEntry.OfLinkRemoved(link, new SessionCleanup.Item(PRState.Closed, closedAt), T0);
            Assert.Equal($"Closed {expected} · session a1b2c3d4", entry.Summary);
            Assert.Equal("Removed octo-org/widgets discussion #12", entry.What);
            Assert.Equal(link.Pr, entry.Ref);
            Assert.Null(entry.PrID);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }
}

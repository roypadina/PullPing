using System.Globalization;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class RemindersTests : IDisposable
{
    private readonly TestFolder folder = new();
    public void Dispose() => folder.Dispose();

    private readonly AppSettings settings = new AppSettings();  // 60 min
    private TrackedPR Requested(DateTimeOffset? at = null)
    {
        var atValue = (at ?? T0);
        var pr = new TrackedPR(Id: "PR_1", AccountID: Guid.NewGuid(), FirstTrackedAt: T0.Plus(-7200));
        pr = pr with { Roles = [Role.ReviewRequested] };
        pr = pr with { Events = [new PREvent(Id: "rr", PrID: "PR_1", Kind: EventKind.ReviewRequested, Actor: "bob", At: atValue, Summary: "", Url: null, IsOwn: false)] };
        return pr;
    }

    [Fact]
    public void TestFirstReminderComesOneIntervalAfterTheRequest()
    {
        Assert.Equal(T0.Plus(3600), Reminders.NextReminder(pr: Requested(), settings: settings, now: T0));
        var pr = Requested();
        pr = pr with { Events = [] };
        pr = pr with { FirstTrackedAt = T0 };
        Assert.Equal(T0.Plus(3600), Reminders.NextReminder(pr: pr, settings: settings, now: T0));  // no request event: from tracking start
    }

    [Fact]
    public void TestRepeatsFromLastReminder()
    {
        var pr = Requested();
        pr = pr with { LastReminderAt = T0.Plus(3600) };
        Assert.Equal(T0.Plus(7200), Reminders.NextReminder(pr: pr, settings: settings, now: T0));
    }

    [Fact]
    public void TestReRequestAfterLastReminderRestartsTheInterval()
    {
        var pr = Requested(at: T0.Plus(86_400));  // re-requested a day after the last reminder
        pr = pr with { LastReminderAt = T0 };
        var now = T0.Plus(86_400 + 30);
        Assert.Equal(T0.Plus(86_400 + 3600), Reminders.NextReminder(pr: pr, settings: settings, now: now));
    }

    // The author's turn
    private DateTimeOffset After(double minutes) => T0.Plus(minutes * 60);

    private PREvent Said(EventKind kind, string by, DateTimeOffset at, bool bot = false)
    {
        var e = new PREvent(Id: $"{kind}{at}", PrID: "PR_1", Kind: kind, Actor: by, At: at, Summary: "", Url: null, IsOwn: by == Me);
        if (bot)
        {
            e = e with { Bot = true };
        }
        return e;
    }

    // Requested at `t0` by the author bob; I asked a question 10 minutes later; then `events`.
    private TrackedPR Asked(params PREvent[] events)
    {
        var pr = Requested();
        pr = pr with { AuthorLogin = "bob" }; pr = pr with { HeadOID = "a1" };
        pr = pr with { Events = [.. pr.Events, Said(EventKind.Comment, Me, After(10)), .. events] };
        return pr;
    }

    private DateTimeOffset? Reminder(TrackedPR pr, (ValueList<Automation> Automations, ValueList<RunRecord> Runs)? r = null) => Reminders.NextReminder(pr: pr, settings: settings, now: T0, automations: r?.Automations ?? [], runs: r?.Runs ?? [], me: Me.ToUpperInvariant());

    [Fact]
    public void TestNoReminderWhileTheAuthorOwesAnAnswer()
    {
        Assert.True(Reminder(Asked()) is null, "a question, then silence");
        Assert.Equal(Bucket.Review, Attention.BucketOf(Asked()));  // it stays in Needs Me
        Assert.True(Reminder(Asked(), Review(at: After(5))) is null, "no daily one either");
        Assert.False(Reminders.IsDue(pr: Asked(), settings: settings, polledAt: After(10_000), now: After(10_000), me: Me));
        Assert.True(Reminder(Asked(Said(EventKind.Comment, by: "carol", at: After(20)), Said(EventKind.ReviewApproved, by: "carol", at: After(21)))) is null, "another reviewer");
        Assert.True(Reminder(Asked(Said(EventKind.Comment, by: "helper", at: After(20), bot: true), Said(EventKind.CiFailed, by: "CI", at: After(21), bot: true))) is null, "a bot");
        var reviewed = Requested();
        reviewed = reviewed with { AuthorLogin = "bob" };
        reviewed = reviewed with { MyReview = new MyReview(State: "COMMENTED", CommitOID: "a1", SubmittedAt: After(10)) };
        Assert.True(Reminder(reviewed) is null, "a review counts like a comment");
    }

    [Fact]
    public void TestRemindersComeBackOneIntervalAfterTheAuthorsMove()
    {
        foreach (var kind in new[] { EventKind.Comment, EventKind.Mentioned, EventKind.ReviewCommented })
        {
            Assert.Equal(After(260), Reminder(Asked(Said(kind, by: "Bob", at: After(200)))));
        }
        foreach (var kind in new[] { EventKind.NewCommits, EventKind.ReviewRequested, EventKind.ReadyForReview })
        {
            Assert.Equal(After(260), Reminder(Asked(Said(kind, by: "dave", at: After(200)))));
        }
        // Several answers don't put it off; my own answer after them makes it the author's turn again.
        Assert.Equal(After(260), Reminder(Asked(Said(EventKind.Comment, by: "bob", at: After(200)), Said(EventKind.NewCommits, by: "bob", at: After(230)))));
        Assert.Null(Reminder(Asked(Said(EventKind.Comment, by: "bob", at: After(200)), Said(EventKind.ReviewCommented, by: Me, at: After(230)))));
        // It repeats as usual from then on.
        var pr = Asked(Said(EventKind.Comment, by: "bob", at: After(200)));
        pr = pr with { LastReminderAt = After(260) };
        Assert.Equal(After(320), Reminder(pr));
    }

    [Fact]
    public void TestRemindersAreUnchangedWithoutTheDates()
    {
        var usual = T0.Plus(3600);
        Assert.Equal(usual, Reminders.NextReminder(pr: Asked(), settings: settings, now: T0));  // no login
        var pr = Requested();
        pr = pr with { AuthorLogin = "bob" };
        Assert.Equal(usual, Reminder(pr));  // I wrote nothing
        pr = pr with { MyReview = new MyReview(State: "COMMENTED", CommitOID: null, SubmittedAt: null) };
        Assert.Equal(usual, Reminder(pr));  // a review without a date
        // Written before tracking began: a commit in between is not stored.
        pr = pr with { MyReview = new MyReview(State: "COMMENTED", CommitOID: "a1", SubmittedAt: pr.FirstTrackedAt.Plus(-60)) };
        pr = pr with { Events = [] };
        Assert.Equal(pr.FirstTrackedAt.Plus(3600), Reminder(pr));
        // The stored events are full and start after what I wrote: an answer may have been dropped.
        pr = pr with { MyReview = pr.MyReview! with { SubmittedAt = After(10) } };
        pr = pr with { Events = Enumerable.Range(0, EventEngine.EventCap).Select(x => Said(EventKind.CiPassed, by: "CI", at: After(20 + (double)x), bot: true)).ToValueList() };
        Assert.NotNull(Reminder(pr));
    }

    // After an automatic review
    // A review rule's run on `pr`, started `at` with `head`.
    private (ValueList<Automation> Automations, ValueList<RunRecord> Runs) Review(DateTimeOffset at, ValueSet<EventKind>? kinds = null, string? head = "a1", bool ok = true, BackgroundAction? action = null)
    {
        kinds ??= [EventKind.NewCommits];
        var rule = new Automation(name: "Review", kinds: kinds, workingDirectory: folder.Path);
        rule = rule with { Background = action };
        return ([rule], [new RunRecord(AutomationID: rule.Id, PrID: "PR_1", EventID: "e", At: at, Ok: ok, Detail: "", Head: head)]);
    }

    private DateTimeOffset? Next(TrackedPR pr, (ValueList<Automation> Automations, ValueList<RunRecord> Runs) r) => Reminders.NextReminder(pr: pr, settings: settings, now: T0, automations: r.Automations, runs: r.Runs);

    [Fact]
    public void TestAReviewOfTheHeadSlowsRemindersToOneADay()
    {
        var pr = Requested();
        pr = pr with { HeadOID = "a1" };
        var ran = T0.Plus(600);
        var day = Reminders.ReviewedInterval;
        Assert.Equal(ran.Plus(day), Next(pr, Review(at: ran)));
        // The run may have died: a reminder still comes, once a day.
        pr = pr with { LastReminderAt = ran.Plus(day) };
        Assert.Equal(ran.Plus(2 * day), Next(pr, Review(at: ran)));
        pr = pr with { LastReminderAt = null };
        var hour = T0.Plus(3600);
        foreach (var (what, r) in new[] { ("failed to start", Review(at: ran, ok: false)), ("another head", Review(at: ran, head: "b2")), ("not a review rule", Review(ran, [EventKind.Comment])), ("a background draft waits on me", Review(at: ran, action: BackgroundAction.Review)), ("the rule is gone", (Automations: [], Runs: Review(at: ran).Runs)) })
        {
            Assert.Equal(hour, Next(pr, r));
        }
    }

    // Runs recorded before heads were kept have no head: any later push, also my own agent's or a bot's, ends the quiet.
    [Fact]
    public void TestARunWithoutAHeadCoversUntilAPush()
    {
        var pr = Requested();
        pr = pr with { HeadOID = "a1" };
        var ran = T0.Plus(600);
        var old = Review(at: ran, head: null);
        Assert.Equal(ran.Plus(Reminders.ReviewedInterval), Next(pr, old));
        pr = pr with { Events = pr.Events.Add(new PREvent(Id: "head", PrID: "PR_1", Kind: EventKind.NewCommits, Actor: "bot", At: ran.Plus(60), Summary: "", Url: null, IsOwn: true)) };
        Assert.Equal(T0.Plus(3600), Next(pr, old));
    }

    [Fact]
    public void TestAPushARequestOrACommentAfterTheReviewBringsRemindersBack()
    {
        var pr = Requested();
        pr = pr with { HeadOID = "a1" };
        pr = pr with { LastReminderAt = T0 };
        var r = Review(at: T0.Plus(600));
        var later = T0.Plus(7200);
        TrackedPR Add(EventKind kind, string head = "a1", bool own = false, bool? bot = null)
        {
            var e = new PREvent(Id: "new", PrID: "PR_1", Kind: kind, Actor: "bob", At: later, Summary: "", Url: null, IsOwn: own);
            e = e with { Bot = bot };
            return pr with { Events = pr.Events.Add(e), HeadOID = head };
        }
        var back = later.Plus(3600);
        var quiet = T0.Plus(600 + Reminders.ReviewedInterval);
        Assert.Equal(back, Next(Add(EventKind.NewCommits, head: "b2"), r));
        foreach (var kind in new[] { EventKind.ReviewRequested, EventKind.Comment, EventKind.Mentioned, EventKind.ReviewCommented })
        {
            Assert.Equal(back, Next(Add(kind), r));
        }
        Assert.Equal(quiet, Next(Add(EventKind.Comment, own: true), r));  // my own (the agent's) comment
        Assert.Equal(quiet, Next(Add(EventKind.Comment, bot: true), r));  // a bot's comment
        Assert.Equal(quiet, Next(Add(EventKind.CiPassed), r));
    }

    [Fact]
    public void TestStops()
    {
        var off = settings;
        off = off with { ReminderMinutes = 0 };
        Assert.Null(Reminders.NextReminder(pr: Requested(), settings: off, now: T0));
        var pr = Requested();
        pr = pr with { Roles = [Role.Reviewer] };
        Assert.True(Reminders.NextReminder(pr: pr, settings: settings, now: T0) is null, "request gone");
        pr = Requested();
        pr = pr with { IsDraft = true };
        Assert.True(Reminders.NextReminder(pr: pr, settings: settings, now: T0) is null, "draft");
        pr = Requested();
        pr = pr with { State = PRState.Closed };
        Assert.True(Reminders.NextReminder(pr: pr, settings: settings, now: T0) is null, "closed");
        pr = Requested();
        pr = pr with { Muted = true };
        Assert.True(Reminders.NextReminder(pr: pr, settings: settings, now: T0) is null, "muted");
        pr = Requested();
        pr = pr with { SnoozedUntil = T0.Plus(60) };
        Assert.True(Reminders.NextReminder(pr: pr, settings: settings, now: T0) is null, "snoozed");
        Assert.True(Reminders.NextReminder(pr: pr, settings: settings, now: T0.Plus(61)) is not null, "snooze over");
    }

    // Approved 288 s before the reminder, on state from the poll before the approval. Due only right after a poll.
    [Fact]
    public void TestDueOnlyOnFreshlyPolledState()
    {
        var now = T0.Plus(3600);  // one interval after the request: due
        Assert.False(Reminders.IsDue(pr: Requested(), settings: settings, polledAt: now.Plus(-288), now: now), "stale");
        Assert.False(Reminders.IsDue(pr: Requested(), settings: settings, polledAt: null, now: now), "never polled");
        Assert.True(Reminders.IsDue(pr: Requested(), settings: settings, polledAt: now.Plus(-20), now: now));
        Assert.False(Reminders.IsDue(pr: Requested(), settings: settings, polledAt: now, now: now.Plus(-60)), "not due yet");
    }

    // An open panel after the poll that saw my approval: the request, reminder and push ask nothing; a mention still does.
    [Fact]
    public void TestStillAskingAfterApproval()
    {
        PREvent MakeEvent(string id, EventKind kind) => new PREvent(Id: id, PrID: "PR_1", Kind: kind, Actor: "bob", At: T0, Summary: "", Url: null, IsOwn: false);
        ValueList<PREvent> panel = [MakeEvent("rr", EventKind.ReviewRequested), MakeEvent("head:h2", EventKind.NewCommits), MakeEvent("reminder", EventKind.ReviewReminder)];
        var pr = Requested();
        Assert.Equal(["rr", "reminder"], Notify.StillAsking(panel, pr: pr).Select(x => x.Id));  // still requested: push asks nothing new
        pr = pr with { Roles = [Role.Reviewer] };
        pr = pr with { HeadOID = "h2" };
        pr = pr with { MyReview = new MyReview(State: "APPROVED", CommitOID: "h2", SubmittedAt: T0) };
        Assert.Equal([], Notify.StillAsking(panel, pr: pr));  // approved
        Assert.Equal(["m"], Notify.StillAsking([.. panel, MakeEvent("m", EventKind.Mentioned)], pr: pr).Select(x => x.Id));
        pr = Requested();
        pr = pr with { State = PRState.Merged };
        Assert.Equal([], Notify.StillAsking(panel, pr: pr));  // merged
    }

    [Fact]
    public void TestReminderEvent()
    {
        var e = Reminders.EventFor(pr: Requested(), now: T0);
        Assert.Equal($"reminder:{Iso(T0)}", e.Id);
        Assert.Equal(EventKind.ReviewReminder, e.Kind);
        Assert.False(e.IsOwn);
        Assert.Equal("Still waiting on your review (requested 0 min ago)", e.Summary);
        Assert.Equal("Still waiting on your review (requested 3 h ago)", Reminders.EventFor(pr: Requested(), now: T0.Plus(3 * 3600 + 600)).Summary);
    }

    // 0.7.0: also while a re-review waits (updated after my change request, no re-request), and team requests only while
    // their style isn't Off.
    [Fact]
    public void TestReReviewAndTeamScope()
    {
        var pr = Requested();
        pr = pr with { Roles = [Role.Reviewer] };
        pr = pr with { HeadOID = "h2" };
        pr = pr with { MyReview = new MyReview(State: "CHANGES_REQUESTED", CommitOID: "h1", SubmittedAt: T0.Plus(-600)) };
        pr = pr with { Events = [new PREvent(Id: "head:h2", PrID: "PR_1", Kind: EventKind.NewCommits, Actor: "bob", At: T0, Summary: "", Url: null, IsOwn: false)] };
        Assert.Equal(T0.Plus(3600), Reminders.NextReminder(pr: pr, settings: settings, now: T0));  // from the push
        Assert.Equal("Still waiting on your re-review", Reminders.EventFor(pr: pr, now: T0).Summary);
        pr = pr with { MyReview = pr.MyReview! with { State = "APPROVED" } };
        Assert.True(Reminders.NextReminder(pr: pr, settings: settings, now: T0) is null, "approved, they pushed: not my turn");
        var team = Requested();
        team = team with { Roles = [Role.TeamReviewRequested] };
        Assert.Equal(T0.Plus(3600), Reminders.NextReminder(pr: team, settings: settings, now: T0));
        var quiet = settings;
        quiet = quiet with { NeedStyles = quiet.NeedStyles.SetItem(NeedReason.TeamToReview, NotificationStyle.Off) };
        Assert.Null(Reminders.NextReminder(pr: team, settings: quiet, now: T0));
    }

    // Remind Me

    [Fact]
    public void TestRemindOptionDates()
    {
        var now = T0;  // 2027-01-15 08:00 UTC
        Assert.Equal(now.Plus(3600), Remind.Date(Remind.Option.Hour1, now, TimeZoneInfo.Utc));
        Assert.Equal(now.Plus(3 * 3600), Remind.Date(Remind.Option.Hours3, now, TimeZoneInfo.Utc));
        Assert.Equal("2027-01-16T09:00:00Z", Iso(Remind.Date(Remind.Option.Tomorrow, now, TimeZoneInfo.Utc)));
        Assert.Equal("2027-01-22T09:00:00Z", Iso(Remind.Date(Remind.Option.Week, now, TimeZoneInfo.Utc)));
        Assert.Equal(["In 1 Hour", "In 3 Hours", "Tomorrow at 9:00", "Next Week at 9:00"], Enum.GetValues<Remind.Option>().Select(Remind.Title));
    }

    [Fact]
    public void TestRemindFire()
    {
        var pr = Requested();
        Assert.Null(Remind.Fire(ref pr, now: T0));
        pr = pr with { RemindAt = T0.Plus(60) };
        var before = pr;
        Assert.True(Remind.Fire(ref pr, now: T0) is null, "not due");
        Assert.Equal(before, pr);
        pr = pr with { Events = (Enumerable.Range(0, 50)).Select(x => new PREvent(Id: $"e{x}", PrID: "PR_1", Kind: EventKind.Comment, Actor: "bob", At: T0, Summary: "", Url: null, IsOwn: false)).ToValueList() };
        var e = Assert.IsType<PREvent>(Remind.Fire(ref pr, now: T0.Plus(90)));
        Assert.Equal(EventKind.Reminder, e.Kind);
        Assert.StartsWith("remind:", e.Id);
        Assert.False(e.IsOwn);
        Assert.Equal(T0.Plus(90), e.At);
        Assert.Null(pr.RemindAt);
        Assert.Equal(50, pr.Events.Count);  // event cap held
        Assert.Equal(e, pr.Events.LastOrDefault());
    }

    [Fact]
    public void TestRemindLabel()
    {
        var now = T0;
        var en = CultureInfo.GetCultureInfo("en-US");
        string Label(DateTimeOffset date) => Remind.Label(date, now: now, zone: TimeZoneInfo.Utc, culture: en).Replace(" ", " ", StringComparison.Ordinal);
        Assert.Equal("Today, 3:00 PM", Label(now.Plus(7 * 3600)));
        Assert.Equal("Tomorrow, 9:00 AM", Label(Remind.Date(Remind.Option.Tomorrow, now, TimeZoneInfo.Utc)));
        Assert.Equal("Mon, 9:00 AM", Label(now.Plus(3 * 86_400 + 3600)));
        Assert.Equal("Jan 22, 9:00 AM", Label(Remind.Date(Remind.Option.Week, now, TimeZoneInfo.Utc)));
    }

    // A pop-up snoozed from the pop-up comes back once, with what it showed, when `snoozedUntil` passes; state files from
    // before the field still load.
    [Fact]
    public void TestSnoozeBack()
    {
        var pr = new TrackedPR(Id: "P", AccountID: Guid.NewGuid(), FirstTrackedAt: T0);
        Assert.True(Remind.SnoozeBack(ref pr, now: T0) is null, "none set");
        var shown = new PREvent(Id: "E1", PrID: "P", Kind: EventKind.Mentioned, Actor: "sam", At: T0, Summary: "@dana look", Url: null, IsOwn: false);
        pr = pr with { SnoozedUntil = T0.Plus(3600) };
        pr = pr with { SnoozedPopup = new SnoozedPopup(At: T0, Events: [shown]) };
        Assert.True(Remind.SnoozeBack(ref pr, now: T0.Plus(3599)) is null, "not yet");
        var back = Remind.SnoozeBack(ref pr, now: T0.Plus(3600));
        Assert.Equal([shown], back?.Events);
        Assert.Equal(T0, back?.At);
        Assert.Null(pr.SnoozedPopup);
        Assert.True(Remind.SnoozeBack(ref pr, now: T0.Plus(7200)) is null, "once");
        var json = pr.ToJson();
        json.Remove("snoozedPopup");
        _ = TrackedPR.FromJson(Json.Parse(Json.Bytes(json, JsonStyle.Compact)));
    }
}

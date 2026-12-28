using System.Globalization;

namespace PullPing;

/// <summary>Review reminders. Times are seconds.</summary>
internal static class Reminders
{
    internal const double ReviewedInterval = 24 * 3600;
    internal const double Freshness = 90;
    internal static readonly ValueSet<EventKind> Asks =
        [EventKind.ReviewRequested, EventKind.ReadyForReview, EventKind.ReviewDismissed, EventKind.Comment, EventKind.Mentioned, EventKind.ReviewCommented];

    internal static (DateTimeOffset At, DateTimeOffset? Answer)? LastWord(TrackedPR pr, string me)
    {
        static bool Wrote(PREvent e, string login) =>
            e.Kind is EventKind.Comment or EventKind.Mentioned or EventKind.ReviewApproved or EventKind.ReviewChangesRequested or EventKind.ReviewCommented
            && e.Actor.ToLowerInvariant() == login;
        var known = pr.Events.Count < EventEngine.EventCap || pr.FirstTrackedAt >= pr.Events[0].At
            ? pr.FirstTrackedAt : pr.Events[0].At;
        var login = me.ToLowerInvariant();
        var mine = pr.Events.Where(e => Wrote(e, login)).Select(e => (DateTimeOffset?)e.At).Append(pr.MyReview?.SubmittedAt).Max();
        if (mine is not { } at || at < known) return null;
        var author = pr.AuthorLogin.ToLowerInvariant();
        var answer = pr.Events.Where(e => e.At >= at && (e.Kind is EventKind.NewCommits or EventKind.ReviewRequested or EventKind.ReadyForReview or EventKind.ReviewDismissed
            || (Wrote(e, author) && e.Bot != true))).Min(e => (DateTimeOffset?)e.At);
        return (at, answer);
    }

    internal static DateTimeOffset? NextReminder(TrackedPR pr, AppSettings settings, DateTimeOffset now, IReadOnlyList<Automation>? automations = null, IReadOnlyList<RunRecord>? runs = null,
        string? me = null)
    {
        if (settings.ReminderMinutes <= 0 || pr.Muted || pr.Hidden || (pr.SnoozedUntil ?? Dates.DistantPast) > now || Reason(pr) is not { } reason
            || (reason == NeedReason.TeamToReview && settings.NeedStyle(reason) == NotificationStyle.Off)) return null;
        var word = me is null ? null : LastWord(pr, me);
        if (word is { Answer: null }) return null;
        var requestedAt = Requested(pr, reason);
        var every = settings.ReminderMinutes * 60.0;
        // A new request or an answer restarts the interval.
        var from = new[] { pr.LastReminderAt ?? requestedAt, requestedAt, pr.FirstTrackedAt, word?.Answer ?? Dates.DistantPast }.Max();
        var rules = (automations ?? []).Where(Stacks.Reviews).Select(rule => rule.Id).ToHashSet();
        if (rules.Count > 0 && (runs ?? []).Where(run => run.Ok && run.PrID == pr.Id && rules.Contains(run.AutomationID)).MaxBy(run => run.At) is { } review)
        {
            DateTimeOffset Newest(IReadOnlySet<EventKind> kinds) =>
                pr.Events.Where(e => kinds.Contains(e.Kind) && !e.IsOwn && (e.Bot != true || e.Kind == EventKind.ReviewRequested))
                    .Max(e => (DateTimeOffset?)e.At) ?? Dates.DistantPast;

            // Older run records have no head. They cover the current head until a push follows them.
            var atHead = review.Head is { } head ? head.Length > 0 && head == pr.HeadOID
                : !pr.Events.Any(e => e.Kind == EventKind.NewCommits && e.At > review.At);
            if (atHead && Newest(Asks) <= review.At)
                return (pr.LastReminderAt > review.At ? pr.LastReminderAt.Value : review.At).Plus(Math.Max(every, ReviewedInterval));

            // What ended the quiet period restarts the interval.
            var newest = Newest(Asks.Add(EventKind.NewCommits));
            if (newest > from) from = newest;
        }
        return from.Plus(every);
    }

    internal static bool IsDue(TrackedPR pr, AppSettings settings, DateTimeOffset? polledAt, DateTimeOffset now, IReadOnlyList<Automation>? automations = null, IReadOnlyList<RunRecord>? runs = null,
        string? me = null) =>
        polledAt is { } polled && now.Since(polled) < Freshness && NextReminder(pr, settings, now, automations, runs, me) <= now;

    /// <summary>Swift's `event(for:now:)`.</summary>
    internal static PREvent EventFor(TrackedPR pr, DateTimeOffset now)
    {
        var reason = Reason(pr) ?? NeedReason.ToReview;
        var minutes = (long)(now.Since(Requested(pr, reason)) / 60);
        var waited = minutes < 60 ? $"{minutes} min" : $"{minutes / 60} h";
        var summary = reason == NeedReason.ReReview ? "Still waiting on your re-review" : $"Still waiting on your review (requested {waited} ago)";
        return new($"reminder:{now.Iso()}", pr.Id, EventKind.ReviewReminder, pr.AuthorLogin, now, summary, pr.Url, false);
    }

    internal static NeedReason? Reason(TrackedPR pr) => Attention.BucketOf(pr) switch
    {
        Bucket.Review => NeedReason.ToReview,
        Bucket.ReReview => NeedReason.ReReview,
        Bucket.TeamReview => NeedReason.TeamToReview,
        _ => null,
    };

    internal static DateTimeOffset Requested(TrackedPR pr, NeedReason reason) => Attention.CausedAt(pr, reason) ?? pr.FirstTrackedAt;
}

/// <summary>Remind Me and Snooze.</summary>
internal static class Remind
{
    internal enum Option { Hour1, Hours3, Tomorrow, Week }

    /// <summary>Swift's `Option.title`.</summary>
    internal static string Title(Option option) => option switch
    {
        Option.Hour1 => "In 1 Hour",
        Option.Hours3 => "In 3 Hours",
        Option.Tomorrow => "Tomorrow at 9:00",
        Option.Week => "Next Week at 9:00",
        _ => throw new ArgumentOutOfRangeException(nameof(option)),
    };

    /// <summary>Swift's `Option.date(from:calendar:)`. `zone` null = this computer's; 9:00 tomorrow holds across a clock change.</summary>
    internal static DateTimeOffset Date(Option option, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        if (option == Option.Hour1) return now.Plus(3600);
        if (option == Option.Hours3) return now.Plus(3 * 3600);
        var days = option switch
        {
            Option.Tomorrow => 1,
            Option.Week => 7,
            _ => throw new ArgumentOutOfRangeException(nameof(option)),
        };
        zone ??= TimeZoneInfo.Local;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        if (today > DateTime.MaxValue.Date.AddDays(-days)) return now.Plus(days * 86_400.0);
        var nine = today.AddDays(days).AddHours(9);
        // Use the first occurrence when the clock repeats 9:00.
        var offset = zone.IsAmbiguousTime(nine) ? zone.GetAmbiguousTimeOffsets(nine).Max() : zone.GetUtcOffset(nine);
        var localClock = new DateTimeOffset(nine, TimeSpan.Zero);
        var date = localClock.Plus(-offset.TotalSeconds);
        // Across a skipped date the new offset can land on the previous day.
        if (TimeZoneInfo.ConvertTime(date, zone).DateTime < nine)
            date = localClock.Plus(-zone.GetUtcOffset(nine.AddDays(-1)).TotalSeconds);
        return date;
    }

    internal static PREvent? Fire(ref TrackedPR pr, DateTimeOffset now)
    {
        if (pr.RemindAt is not { } at || at > now) return null;
        var e = new PREvent($"remind:{now.Iso()}", pr.Id, EventKind.Reminder, "PullPing", now, "You asked to be reminded", pr.Url, false);
        // A reminder the user asked for brings the item back.
        pr = pr with { Events = pr.Events.Append(e).TakeLast(EventEngine.EventCap).ToValueList(), RemindAt = null, Hidden = false };
        return e;
    }

    internal static SnoozedPopup? SnoozeBack(ref TrackedPR pr, DateTimeOffset now)
    {
        if (pr.SnoozedPopup is not { } back || (pr.SnoozedUntil ?? Dates.DistantPast) > now) return null;
        pr = pr with { SnoozedPopup = null };
        return back;
    }

    internal static string Label(DateTimeOffset date, DateTimeOffset now, TimeZoneInfo? zone = null, CultureInfo? culture = null)
    {
        zone ??= TimeZoneInfo.Local;
        culture ??= CultureInfo.CurrentCulture;
        var local = TimeZoneInfo.ConvertTime(date, zone);
        var days = (local.Date - TimeZoneInfo.ConvertTime(now, zone).Date).Days;
        var day = days switch
        {
            0 => "Today",
            1 => "Tomorrow",
            >= 2 and < 7 => local.ToString("ddd", culture),
            _ => local.ToString(culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), culture),
        };
        var label = $"{day}, {local.ToString("t", culture)}";
        var digits = culture.NumberFormat.NativeDigits;
        // .NET formats dates with ASCII digits even for cultures that use other digits.
        return digits[0] == "0" ? label : string.Concat(label.Select(c => char.IsAsciiDigit(c) ? digits[c - '0'] : c.ToString()));
    }
}

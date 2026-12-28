namespace PullPing;

/// <summary>A push during my first review waits for it. Pure.</summary>
internal static class FirstReview
{
    internal abstract record End
    {
        internal sealed record Wait(QueuedRun Queued) : End;
        internal sealed record Drop(string Why) : End;
        internal sealed record Run(PREvent Event, Automation Automation) : End;
    }

    internal static bool IsMissing(TrackedPR pr, DateTimeOffset since) =>
        pr.MyReview is not { } mine || (mine.State == "DISMISSED" && (mine.SubmittedAt ?? Dates.DistantFuture) < since);

    /// <summary>Swift's `run(on:…)`: the first review that is under way.</summary>
    internal static RunRecord? RunOn(TrackedPR pr, IReadOnlyList<Automation> automations, IReadOnlyList<RunRecord> runs, DateTimeOffset now)
    {
        if (pr.IsDiscussion || !MyReviewCondition.NotReviewed.Holds(pr.MyReview?.State) || pr.Roles.Contains(Role.Author)) return null;
        // After a dismissed review, only an explicit rule for pull requests without my review starts it again.
        var rules = automations.Where(a => !a.IsHook && Stacks.Reviews(a) &&
            (a.MyReview == MyReviewCondition.NotReviewed || (a.MyReview is null && pr.MyReview is null))).ToArray();
        return runs.LastOrDefault(run => run.Ok && run.PrID == pr.Id &&
            rules.FirstOrDefault(a => a.Id == run.AutomationID) is { } rule &&
            now.Since(run.At) < rule.LongestWait && IsMissing(pr, run.At));
    }

    internal static ValueList<Automation> ReReviews(IReadOnlyList<Automation> automations, TrackedPR pr, PREvent push, string me, IReadOnlyList<SessionLink> sessions) =>
        automations.Where(a =>
        {
            if (a.Mode != RunMode.Auto || !Stacks.Reviews(a) || a.MyReview is null or MyReviewCondition.NotReviewed) return false;
            var any = a with { MyReview = null };
            // Removing the condition can make a linked-session rule require a link.
            if (any.UsesLinkedSession) any = any with { SessionID = null };
            return AutomationMatcher.Matches(any, pr, push, me, sessions);
        }).ToValueList();

    /// <summary>Swift's `end(_:…)`.</summary>
    internal static End EndOf(QueuedRun q, TrackedPR pr, IReadOnlyList<Automation> automations, IReadOnlyList<RunRecord> runs, DateTimeOffset now, string me, IReadOnlyList<SessionLink> sessions)
    {
        if (Unfit(pr) is { } why) return new End.Drop(why);
        if (q.FirstReview is { } began && !IsMissing(pr, began))
        {
            if (pr.MyReview?.CommitOID == pr.HeadOID) return new End.Drop("your review already covers this commit");
            var rule = ReReviews(automations, pr, q.Event, me, sessions).FirstOrDefault(a => a.MyReview?.Takes(q.Event, pr) == true);
            return rule is null ? new End.Drop("no re-review rule fits the review you posted") : new End.Run(q.Event, rule);
        }

        // If the rule is gone, use the built-in times before checking whether it can still run.
        var reviewer = automations.FirstOrDefault(a => a.Id == q.AutomationID) ?? new Automation("", [], "");
        if (q.FirstReview is not { } since || now.Since(since) >= reviewer.LongestWait)
            return new End.Drop($"the first review did not end within {reviewer.LongestWaitWords}");
        var lastTold = q.HeadsUp is { } told && told > since ? told : since;
        if (now.Since(lastTold) < reviewer.Seconds(Limit.FirstReviewMinutes)) return new End.Wait(q);
        if (AutomationMatcher.Current(q.AutomationID, automations, now) is not { } current) return new End.Drop("no review was posted, and its rule is off");
        var mine = runs.Where(r => r.AutomationID == current.Id && r.PrID == pr.Id).ToArray();
        if (mine.Any(r => r.Ok && r.Head == pr.HeadOID)) return new End.Drop("a run already covered this commit");
        if (mine.Max(r => (DateTimeOffset?)r.At) is { } last && now.Since(last) < current.Seconds(Limit.MinutesBetweenRuns)) return new End.Wait(q);

        // Replay the review request for the newest commit if the rule does not take pushes.
        EventKind[] kinds = [EventKind.NewCommits, EventKind.ReviewRequested, EventKind.ReadyForReview];
        var kind = kinds.FirstOrDefault(current.Kinds.Contains, q.Event.Kind);
        return new End.Run(q.Event with { Kind = kind }, current);
    }

    internal static string? Unfit(TrackedPR pr) =>
        pr.State != PRState.Open ? "the pull request was closed or merged" : pr.IsDraft ? "the pull request is a draft" : null;
}

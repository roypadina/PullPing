namespace PullPing;

/// <summary>What an event asks of me, and which one of several leads a panel. Pure.</summary>
internal static class Notify
{
    internal static NeedReason? Reason(PREvent e, TrackedPR pr, UpdateRules updates) =>
        e.IsOwn ? null : Turn(e, pr) ?? (updates.Allow(e, pr) ? NeedReason.Update : null);

    private static NeedReason? Turn(PREvent e, TrackedPR pr)
    {
        // What people say on a merged or closed item still counts.
        if (pr.State != PRState.Open && e.Kind is not (EventKind.Mentioned or EventKind.Assigned or EventKind.Reminder or EventKind.Comment or EventKind.ReviewCommented))
            return null;
        var bucket = Attention.BucketOf(pr);
        var mine = Attention.Mine(pr);
        return e.Kind switch
        {
            EventKind.ReviewRequested => e.Summary.StartsWith("via team", StringComparison.Ordinal) ? NeedReason.TeamToReview
                : pr.MyReview is not null ? NeedReason.ReReview : NeedReason.ToReview,
            EventKind.ReviewReminder => bucket == Bucket.TeamReview ? NeedReason.TeamToReview
                : bucket == Bucket.ReReview ? NeedReason.ReReview : NeedReason.ToReview,
            EventKind.ReadyForReview when bucket == Bucket.Review => NeedReason.ToReview,
            EventKind.ReadyForReview or EventKind.NewCommits or EventKind.ReviewDismissed when bucket == Bucket.ReReview => NeedReason.ReReview,
            EventKind.ReviewChangesRequested when mine => NeedReason.ChangesRequested,
            EventKind.CiFailed when mine => NeedReason.CiFailed,
            EventKind.Conflicts when mine => NeedReason.Conflicts,
            EventKind.Comment or EventKind.ReviewCommented when mine => NeedReason.NewComments,
            EventKind.ReviewApproved or EventKind.CiPassed or EventKind.ReadyToMerge when mine && bucket == Bucket.Merge => NeedReason.ReadyToMerge,
            EventKind.Mentioned => NeedReason.Mentioned,
            EventKind.Assigned => NeedReason.Assigned,
            EventKind.Reminder => NeedReason.Reminder,
            EventKind.IssueOpened => NeedReason.ToTriage,
            _ => null,
        };
    }

    internal static ValueList<PREvent> StillAsking(IReadOnlyList<PREvent> events, TrackedPR pr)
    {
        var waiting = Reminders.Reason(pr) is not null;
        return events.Where(e => e.Kind is EventKind.ReviewRequested or EventKind.ReviewReminder
            ? waiting : Reason(e, pr, UpdateRules.Everything) is not null).ToValueList();
    }

    internal static (PREvent Event, NeedReason? Reason)? Lead(IReadOnlyList<PREvent> events, TrackedPR pr) =>
        events.Count == 0 ? null : events.Reverse().Select(e => (Event: e, Reason: Reason(e, pr, UpdateRules.Everything)))
            .MinBy(item => (int?)item.Reason ?? int.MaxValue);

    /// <summary>Swift's `popupCase`.</summary>
    internal static PopupCase CaseOf(IReadOnlyList<PREvent> events, TrackedPR pr) => PopupCase.Of(Lead(events, pr)?.Reason);
}

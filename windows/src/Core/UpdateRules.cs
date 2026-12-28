namespace PullPing;

/// <summary>
/// Which events that are nobody's turn still alert, as "Updates" (`NeedReason.Update`): one checklist of kinds for every
/// repository (`AppSettings.UpdateKinds`), and a list of its own for the repositories that have one
/// (`AppSettings.UpdateKindsByRepo`). Pure.
/// </summary>
internal sealed record UpdateRules
{
    /// <summary>The kinds a checklist can hold, in the order lists show them. The rest have a reason of their own wherever they matter.</summary>
    internal static readonly ValueList<EventKind> Choices =
    [
        EventKind.DiscussionOpened, EventKind.PullOpened, EventKind.Comment, EventKind.ReviewApproved, EventKind.ReviewChangesRequested, EventKind.ReviewCommented,
        EventKind.Merged, EventKind.Closed, EventKind.Reopened, EventKind.Answered, EventKind.NewCommits, EventKind.CiPassed, EventKind.CiFailed, EventKind.Retitled,
        EventKind.Labeled, EventKind.ReadyForReview, EventKind.ConvertedToDraft, EventKind.ReviewDismissed,
    ];
    /// <summary>Talk and outcomes.</summary>
    internal static readonly ValueSet<EventKind> Defaults =
    [
        EventKind.DiscussionOpened, EventKind.PullOpened, EventKind.Comment, EventKind.ReviewApproved, EventKind.ReviewChangesRequested, EventKind.ReviewCommented,
        EventKind.Merged, EventKind.Closed, EventKind.Reopened, EventKind.Answered,
    ];
    /// <summary>
    /// What the checklist decides on my own items. Not what they already say in their own way or on purpose don't: comments and
    /// reviews (New comments), an approval that is not enough to merge yet, failing CI.
    /// </summary>
    internal static readonly ValueSet<EventKind> OnMine =
    [
        EventKind.Merged, EventKind.Closed, EventKind.Reopened, EventKind.Answered, EventKind.NewCommits, EventKind.CiPassed, EventKind.Retitled, EventKind.Labeled,
        EventKind.ReadyForReview, EventKind.ConvertedToDraft, EventKind.ReviewDismissed,
    ];
    /// <summary>Every kind ticked: what an event already on screen is about, whatever the checklist says by now.</summary>
    internal static readonly UpdateRules Everything = new(Choices.ToValueSet());

    internal ValueSet<EventKind> Kinds { get; init; }
    /// <summary>`owner/name` or `owner/*`: the kinds there instead of `Kinds`.</summary>
    internal ValueMap<string, ValueSet<EventKind>> ByRepo { get; init; }

    internal UpdateRules(ValueSet<EventKind>? kinds = null, ValueMap<string, ValueSet<EventKind>>? byRepo = null)
    {
        Kinds = kinds ?? Defaults;
        ByRepo = byRepo ?? [];
    }

    /// <summary>The repository's own list, else its owner's (`owner/*`), else the default one.</summary>
    internal ValueSet<EventKind> KindsFor(string repo)
    {
        var hits = ByRepo.Where(entry => AutomationMatcher.RepoMatches(entry.Key, repo)).ToArray();
        return hits.FirstOrDefault(entry => !entry.Key.EndsWith("/*", StringComparison.Ordinal)).Value ?? hits.FirstOrDefault().Value ?? Kinds;
    }

    /// <summary>Whether an event by someone else that is not my turn alerts.</summary>
    internal bool Allow(PREvent e, TrackedPR pr)
    {
        if (!KindsFor(pr.Repo).Contains(e.Kind)) return false;
        if (Attention.Own(pr) && OnMine.Contains(e.Kind)) return true;
        // CI has its own tick in the checklist.
        if (e.App == true || (e.Bot == true && e.Kind is not (EventKind.CiPassed or EventKind.CiFailed))) return false;
        return e.Kind is EventKind.DiscussionOpened or EventKind.PullOpened || pr.Everything;
    }
}

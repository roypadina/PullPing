namespace PullPing;

/// <summary>What the header says, for one account or all.</summary>
/// <param name="Counts">Open items by whose turn it is, in the ring's order; only the ones that exist.</param>
/// <param name="Breakdown">"2 to review · 1 ready to merge": the reasons in full, the ring's tooltip.</param>
/// <param name="Status">"2 min ago · 11 new"; "" without an account.</param>
/// <param name="Problem">The status is a problem: in the fix colour, with the offline sign.</param>
internal sealed record LookSummary(ValueList<LookCount> Counts, string Headline, string Breakdown, int New, string Status, bool Problem)
{
    internal const string RefreshTip = "Refresh now (Ctrl+R)";

    /// <summary>"1 to fix · 5 your turn · 1 ready": what needs me, or all when nothing does.</summary>
    internal string Legend
    {
        get
        {
            var shown = Counts.Where(x => x.Role.NeedsYou).ToList();
            return string.Join(" · ", (shown.Count > 0 ? shown : [.. Counts]).Select(x => $"{x.Count} {x.Words}"));
        }
    }

    internal static LookSummary Of(Store store, Scope scope)
    {
        var counting = store.Settings.BadgeReasons;
        var open = store.Prs.Where(x => scope.Matches(x) && x.State == PRState.Open && !x.Muted && !x.Hidden).ToList();
        var roles = open.CountBy(x => LookRole.Of(x, counting)).ToDictionary();
        var counts = RawValue.All<LookRole>().Where(roles.ContainsKey).Select(x => new LookCount(x, roles[x], x.CountWords)).ToValueList();
        var failed = store.Offline || store.ErrorAccounts.Any(scope.Covers);
        var fresh = store.SignalsIn(scope).Values.Sum(x => x.New);
        var age = store.LastPollAt is { } at ? Ages.RelativeAge(at, store.Now) : null;
        var (status, problem) = store.Accounts.Count == 0 ? ("", false)
            : store.Syncing ? ("Refreshing…", store.Offline)
            : store.Offline ? (age is null ? "Offline" : $"Offline · from {age}", true)
            : ((age ?? "Not updated yet") + (fresh > 0 ? $" · {fresh} new" : ""), false);
        return new(counts, LookText.Headline(counts.Where(x => x.Role.NeedsYou).Sum(x => x.Count), open.Count, store.Accounts.Count > 0, store.FirstSync.Any(scope.Covers), failed),
            Attention.Breakdown(store.PrsIn(scope, Filter.NeedsMe), counting), fresh, status, problem);
    }
}

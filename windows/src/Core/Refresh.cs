using System.Text.Json.Nodes;

namespace PullPing;

internal sealed partial class GitHubClient
{
    internal const int RefreshBatch = 20;
    internal const int MaxTimelinePages = 10;

    /// <summary>
    /// Full refresh of at most 20 PRs or issues (the caller batches); one with more timeline gets follow-up calls alone.
    /// Null nodes are skipped (the next `StampsOf` call drops them). `known`: what is stored
    /// (`FillCommitDetails`, which can leave one out until the next poll, and `FillTeams`).
    /// </summary>
    internal async Task<ValueList<PRSnapshot>> Refresh(IReadOnlyList<string> ids, DateTimeOffset? since, IReadOnlyDictionary<string, TrackedPR>? known = null)
    {
        Task<NodesData<RawPR>> PageOf(IEnumerable<string> pageIDs, string? cursor = null)
        {
            var variables = new JsonObject { ["ids"] = Json.Array(pageIDs), ["since"] = since?.Iso() };
            if (cursor is not null) variables["after"] = cursor;
            return Run(GraphQL.Refresh, x => NodesData<RawPR>.FromJson(x, RawPR.FromJson), variables);
        }

        var data = await PageOf(ids);
        var teamsRefused = TeamsRefused;
        var result = new List<PRSnapshot>();
        foreach (var raw in data.Nodes.OfType<RawPR>())
        {
            var old = known?.Find(raw.Id);
            var snapshot = await FillCommitDetails(SnapshotOf(raw), raw, old);
            if (snapshot is null)
            {
                Held.Add(raw.Id);
                continue;
            }
            if (teamsRefused) snapshot = await FillTeams(snapshot, raw, old);

            var pageInfo = raw.TimelineItems.PageInfo;
            // Stops after 500 timeline items per pull request in one poll.
            for (var pages = 1; pages < MaxTimelinePages && pageInfo.HasNextPage && pageInfo.EndCursor is { } cursor; pages++)
            {
                var more = await PageOf([raw.Id], cursor);
                if (more.Nodes.FirstOrDefault() is not { } next) break;
                snapshot = snapshot with { Timeline = snapshot.Timeline.AddRange(TimelineOf(next)) };
                pageInfo = next.TimelineItems.PageInfo;
            }
            result.Add(snapshot);
        }
        return result.ToValueList();
    }

    /// <param name="now">null = the time of the call.</param>
    internal static PRSnapshot SnapshotOf(RawPR raw, DateTimeOffset? now = null)
    {
        var isIssue = raw.Typename == "Issue";
        var author = raw.Author?.Name ?? "ghost";
        var commit = raw.Commits?.Items.FirstOrDefault();
        var ci = CIState.FromRollup(raw.StatusCheckRollup?.State);
        var contexts = raw.StatusCheckRollup?.Contexts.Items ?? [];
        var allContexts = contexts.Count == raw.StatusCheckRollup?.Contexts.TotalCount;
        var checks = contexts.Select(x => (Check: x, State: CheckRules.StateOf(x))).ToValueList();
        // GitHub counts a cancelled check as a failure even when a newer run replaced it. Correct it only when every check was read and none is stale.
        if (ci == CIState.Failure && allContexts && contexts.Any(x => x.Conclusion == "CANCELLED") && !contexts.Any(x => x.Conclusion == "STALE"))
        {
            checks = CheckRules.Settle(contexts, now ?? DateTimeOffset.UtcNow);
            ci = checks.Any(x => x.State == CIState.Failure) ? CIState.Failure
                : checks.Any(x => x.State == CIState.Pending) ? CIState.Pending : CIState.Success;
        }
        var ends = contexts.Select(x => x.CompletedAt ?? x.CreatedAt).ToArray();

        var requests = raw.ReviewRequests ?? [];
        var requestedUsers = requests.Select(x => x?.Login).OfType<string>().ToValueList();
        ReviewSummary? Summary(RawPR.Review review) => review.Author is { } who
            ? new(who.Name, review.State, review.SubmittedAt, requestedUsers.Contains(who.Name), review.Commit) : null;

        // A later comment-only review must not hide a change request.
        var opinionated = raw.LatestOpinionatedReviews?.Items ?? [];
        var reviewers = opinionated.Select(Summary).OfType<ReviewSummary>().ToValueList();
        var latest = (raw.LatestReviews?.Items ?? []).Select(Summary).OfType<ReviewSummary>();
        reviewers = reviewers.AddRange(latest.Where(review => !reviewers.Any(x => x.Login == review.Login)));
        reviewers = reviewers.AddRange(requestedUsers.Where(login => !reviewers.Any(x => x.Login == login))
            .Select(login => new ReviewSummary(login, "", null, true)));

        MyReview? myReview = null;
        if (raw.ViewerLatestReview is { Author.Name: var login } viewer && login.ToLowerInvariant() != author.ToLowerInvariant())
        {
            var mine = opinionated.FirstOrDefault(x => x.Author?.Name == login) ?? (viewer.State == "PENDING" ? null : viewer);
            if (mine is not null) myReview = new(mine.State, mine.Commit, mine.SubmittedAt);
        }

        return new(raw.Id)
        {
            Repo = raw.Repository.NameWithOwner, Number = raw.Number, Title = raw.Title, Url = raw.Url,
            AuthorLogin = author, AuthorIsBot = raw.Author?.IsBot ?? false, Body = raw.Body, IsIssue = isIssue, IsDraft = raw.IsDraft ?? false,
            State = raw.Merged == true ? PRState.Merged : RawValue.Parse<PRState>((raw.State ?? raw.IssueState)?.ToLowerInvariant()) ?? PRState.Open,
            StateReason = raw.StateReason, ReviewDecision = raw.ReviewDecision, MergeState = raw.MergeStateStatus ?? "",
            UpdatedAt = raw.UpdatedAt, ClosedAt = raw.ClosedAt ?? raw.MergedAt, CreatedAt = raw.CreatedAt,
            HeadOID = raw.HeadRefOid ?? "", HeadRef = raw.HeadRefName, BaseRef = raw.BaseRefName, DefaultBranch = raw.Repository.DefaultBranch,
            HeadAuthorLogin = commit?.AuthorLogin ?? commit?.AuthorName, Ci = ci,
            CiEndedAt = allContexts && ends.All(x => x is not null) ? ends.Max() : null,
            Checks = checks.Select(x => new CheckSummary(x.Check.Name ?? x.Check.ContextName ?? "", x.State, Url.Parse(x.Check.DetailsUrl ?? x.Check.TargetUrl))).ToValueList(),
            RequestedTeams = requests.Select(x => x?.Slug).OfType<string>().ToValueList(), Reviewers = reviewers, MyReview = myReview,
            AutoMerge = isIssue ? null : raw.IsInMergeQueue == true || raw.HasAutoMergeRequest,
            Assignees = raw.Assignees.Items.Select(x => x.Name).ToValueList(), Timeline = TimelineOf(raw),
        };
    }

    private static ValueList<TimelineNode> TimelineOf(RawPR raw) => raw.TimelineItems.Items.Select(NodeOf).OfType<TimelineNode>().ToValueList();

    /// <summary>Swift's `timelineNode`.</summary>
    internal static TimelineNode? NodeOf(RawPR.Item item)
    {
        if (item.Id is not { } id || (item.CreatedAt ?? item.SubmittedAt) is not { } at) return null;
        var comment = item.Comments?.First;
        return new(id, item.Typename, at, (item.Author ?? item.Actor)?.Name ?? "ghost", item.Body ?? "", Url.Parse(item.Url),
            item.State, item.Comments?.TotalCount ?? 0, comment?.Path, comment?.Body)
        {
            Detail = item.AfterCommit ?? item.CurrentTitle ?? item.Label ?? item.StateReason?.ToLowerInvariant().Replace('_', ' '),
            ActorIsBot = item.Author?.IsBot ?? false,
            DoneByBot = item.Actor?.IsBot ?? false,
        };
    }
}

/// <summary>What a check says (Swift's extensions of `RawPR.Context` and `CIState`).</summary>
internal static class CheckRules
{
    /// <summary>Seconds.</summary>
    internal const double CancellingLimit = 900, ReplacementDelay = 120;

    extension(CIState)
    {
        internal static CIState FromRollup(string? state) => state switch
        {
            null => CIState.None,
            "SUCCESS" => CIState.Success,
            "FAILURE" or "ERROR" => CIState.Failure,
            _ => CIState.Pending,
        };

        internal static CIState FromConclusion(string? conclusion) => conclusion switch
        {
            "SUCCESS" or "NEUTRAL" or "SKIPPED" => CIState.Success,
            "FAILURE" or "TIMED_OUT" or "CANCELLED" or "ACTION_REQUIRED" or "STARTUP_FAILURE" => CIState.Failure,
            _ => CIState.Pending,
        };
    }

    /// <summary>Swift's `ciState`.</summary>
    internal static CIState StateOf(RawPR.Context check) => check.Typename == "CheckRun"
        ? CIState.FromConclusion(check.Conclusion) : CIState.FromRollup(check.State);

    internal static ValueList<(RawPR.Context Check, CIState State)> Settle(IReadOnlyList<RawPR.Context> all, DateTimeOffset now)
    {
        var settled = new List<(RawPR.Context Check, CIState State)>();
        bool Recent(DateTimeOffset? end, double limit) => end is { } date && now.Since(date) < limit;
        foreach (var check in all)
        {
            if (check.Conclusion != "CANCELLED" || check.CheckSuite?.Run is not { } run)
            {
                settled.Add((check, StateOf(check)));
                continue;
            }

            var runs = all.Where(x => x.CheckSuite?.Run is { } other && other.Workflow == run.Workflow && other.Event == run.Event).ToArray();
            var others = runs.Where(x => x.CheckSuite?.Run?.RunNumber != run.RunNumber).ToArray();
            if (others.Any(x => Text.Same(x.Name, check.Name) && IsNewer(x, check) && Replaces(x, check, others))) continue;

            var waiting = others.Any(x => x.CheckSuite?.Status != "COMPLETED")
                || (check.CheckSuite.Status == "COMPLETED"
                    ? Recent(runs.Where(x => x.CheckSuite?.Run?.RunNumber == run.RunNumber).Max(x => x.CompletedAt), ReplacementDelay)
                    : Recent(check.CompletedAt, CancellingLimit));
            settled.Add((check, waiting ? CIState.Pending : CIState.Failure));
        }
        return settled.ToValueList();
    }

    // Two runs can be created at once and the one with the lower number can go on.
    private static bool IsNewer(RawPR.Context check, RawPR.Context old) =>
        check.CheckSuite?.Run?.RunNumber > old.CheckSuite?.Run?.RunNumber || check.StartedAt >= old.CompletedAt;

    // Skipped replaces a check that never started only when the new run did something.
    private static bool Replaces(RawPR.Context check, RawPR.Context old, IReadOnlyList<RawPR.Context> others) =>
        check.Conclusion != "SKIPPED" ? check.Conclusion != "CANCELLED"
            : old.CompletedAt <= old.StartedAt && others.Any(x => x.CheckSuite?.Run?.RunNumber == check.CheckSuite?.Run?.RunNumber
                && x.Conclusion is not ("SKIPPED" or "CANCELLED"));
}

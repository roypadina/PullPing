using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>What a read-only token does not get through GraphQL, asked through REST.</summary>
internal sealed partial class GitHubClient
{
    internal const int MaxListedCommits = 250;
    internal const int MaxOutages = 3;

    /// <summary>The snapshot with what was missing; null = left out until the next poll. (Swift: `inout` and false.)</summary>
    internal async Task<PRSnapshot?> FillCommitDetails(PRSnapshot s, RawPR raw, TrackedPR? old)
    {
        if (raw.Commits is not { TotalCount: > 0 and var count, Items.Count: 0 } || !LaunchPlanner.IsValidRepo(s.Repo)) return s;
        var pull = FormattableString.Invariant($"/repos/{s.Repo}/pulls/{s.Number}");
        if (old is { HeadOID.Length: > 0 } && old.HeadOID != s.HeadOID)
        {
            var path = FormattableString.Invariant($"{pull}/commits?per_page=1&page={Math.Min(count, MaxListedCommits)}");
            var (commits, answer) = await Rest(path, x => Json.List(x, ReadRestCommit));
            if (commits?.LastOrDefault() is { } head && head.Sha == s.HeadOID)
                s = s with { HeadAuthorLogin = head.AuthorLogin ?? head.AuthorName };
            // The list can lag behind the push. Past its limit it never has the head.
            else if ((answer == RestAnswer.Later || (answer == RestAnswer.Found && count <= MaxListedCommits)) && !Overdue.Contains(raw.Id))
                return null;
        }

        // A renamed default branch retargets the pull requests on it.
        s = s with { DefaultBranch = await DefaultBranch(s.Repo, known: old?.BaseRef == s.BaseRef ? old?.DefaultBranch : null) };
        if (s.MyReview is { CommitOID: null } mine)
        {
            if (old?.MyReview is { } earlier && earlier.SubmittedAt == mine.SubmittedAt) mine = mine with { CommitOID = earlier.CommitOID };
            if (mine.CommitOID is null)
            {
                mine = mine with { CommitUnknown = true };
                if (s.State == PRState.Open && ReviewID(raw, mine.SubmittedAt) is { } id)
                {
                    var (review, answer) = await Rest($"{pull}/reviews/{id}", x => new RestReview(Json.Object(x).Read("commit_id", Json.Text)));
                    if (review is not null) mine = mine with { CommitOID = review.CommitID, CommitUnknown = false };
                    else if (answer == RestAnswer.Later) mine = mine with { CommitUnknown = null }; // Ask again next poll.
                }
            }
            s = s with { MyReview = mine };
        }
        return s;
    }

    internal async Task<PRSnapshot> FillTeams(PRSnapshot s, RawPR raw, TrackedPR? old)
    {
        if (s.State != PRState.Open || s.RequestedTeams.Count != 0 || raw.ReviewRequests?.Contains(null) != true || !LaunchPlanner.IsValidRepo(s.Repo)) return s;
        s = s with { RequestedTeams = old?.RequestedTeams ?? [], TeamsUnknown = true };
        var (teams, answer) = await Rest(FormattableString.Invariant($"/repos/{s.Repo}/pulls/{s.Number}/requested_reviewers"),
            x => Json.Object(x).Need("teams", y => Json.List(y, team => Json.Object(team).Need("slug", Json.Text))));
        if (teams is not null) return s with { RequestedTeams = teams, TeamsUnknown = false };
        if (answer == RestAnswer.Refused) Warning ??= AccountStatus.MissingPermission("");
        return s;
    }

    private static string? ReviewID(RawPR raw, DateTimeOffset? submittedAt)
    {
        var viewer = raw.ViewerLatestReview;
        var reviews = (raw.LatestOpinionatedReviews?.Items ?? []).Where(x => x.Author?.Name == viewer?.Author?.Name);
        if (viewer is not null) reviews = reviews.Prepend(viewer);
        var id = reviews.FirstOrDefault(x => x.SubmittedAt == submittedAt)?.FullDatabaseId;
        return id is not null && StringInfo.ParseCombiningCharacters(id).All(index => CharUnicodeInfo.GetNumericValue(id, index) != -1) ? id : null;
    }

    private async Task<string?> DefaultBranch(string repo, string? known)
    {
        if (known is not null) return known;
        if (DefaultBranches.TryGetValue(repo, out var name)) return name;
        var (answer, _) = await Rest($"/repos/{repo}", x => new RestRepo(Json.Object(x).Read("default_branch", Json.Text)));
        DefaultBranches[repo] = answer?.DefaultBranch;
        return answer?.DefaultBranch;
    }

    private sealed record RestCommit(string Sha, string? AuthorLogin, string? AuthorName);
    private sealed record RestAuthor(string? Login, string? Name);
    private sealed record RestReview(string? CommitID);
    private sealed record RestRepo(string? DefaultBranch);

    private static RestCommit ReadRestCommit(JsonNode? node)
    {
        static RestAuthor ReadAuthor(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("login", Json.Text), o.Read("name", Json.Text));
        }
        var o = Json.Object(node);
        var author = o.Read("author", ReadAuthor);
        var commitAuthor = o.Read("commit", Json.Object)?.Read("author", ReadAuthor);
        return new(o.Need("sha", Json.Text), author?.Login, commitAuthor?.Name);
    }

    private enum RestAnswer { Found, Refused, Later }

    private async Task<(T? Value, RestAnswer Answer)> Rest<T>(string path, Func<JsonNode?, T> read) where T : class
    {
        if (Outages >= MaxOutages) return (null, RestAnswer.Later);
        HttpReply reply;
        try { reply = await Send(RestRequest(path)); }
        catch (AccountStatusException)
        {
            Outages++;
            return (null, RestAnswer.Later);
        }
        if (reply.IsOk) return Json.TryRead(reply.Body, read) is { } data ? (data, RestAnswer.Found) : (null, RestAnswer.Refused);
        // A secondary rate limit can be a 403 that only the body identifies.
        if (reply.Status == 429 || (reply.Status == 403 && (reply.Header("x-ratelimit-remaining") == "0" || reply.Header("Retry-After") is not null
            || Encoding.UTF8.GetString(reply.Body).Contains("rate limit", StringComparison.OrdinalIgnoreCase))))
        {
            Outages = MaxOutages;
            return (null, RestAnswer.Later);
        }
        if (reply.Status is >= 400 and < 500 and not 401) return (null, RestAnswer.Refused);
        Outages++;
        return (null, RestAnswer.Later);
    }
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private Reply Rest(Request request)
    {
        var path = request.Path;
        var read = request.Method == "GET";
        var write = request.Method == "POST";
        var repoRoute = RepoPath().Match(path);
        var issueRoute = IssueCommentsPath().Match(path);
        var orgRoute = OrgTeamsPath().Match(path);
        var tail = repoRoute.Groups[3].Value;
        var recognized = read && (path is "/user" or "/user/installations" or "/user/teams" ||
            orgRoute.Success || repoRoute.Success && (tail is "" or "commits" or "requested_reviewers" || tail.StartsWith("reviews/", StringComparison.Ordinal))) ||
            write && (issueRoute.Success || repoRoute.Success && tail == "reviews");
        if (!recognized) return Unknown("path", path);
        if (SignedIn(request) is not { } account) return Reply.Error(401, "Bad credentials.");

        var reply = path switch
        {
            "/user" => Reply.Json(RestPerson(account.Login)!),
            "/user/installations" => Reply.Json(Installations(account)),
            "/user/teams" => RestTeams(account, null),
            _ when orgRoute.Success => RestTeams(account, orgRoute.Groups[1].Value),
            _ => RepoRest(request, account, issueRoute.Success ? issueRoute : repoRoute, issueRoute.Success)
        };
        return WithScopes(reply, account);
    }

    private JsonObject? RestPerson(string? login) => login is null ? null : new JsonObject
    {
        ["login"] = login,
        ["avatar_url"] = world.At("people").At(login).Str("avatarUrl")
    };

    private static JsonObject Installations(Account account)
    {
        var entries = account.Settings.Records("installations").ToList();
        return new JsonObject
        {
            ["total_count"] = entries.Count,
            ["installations"] = Array(entries.Select(entry => new JsonObject
            {
                ["account"] = entry.Value.Bool("enterprise") == true
                    ? new JsonObject { ["slug"] = entry.Key }
                    : new JsonObject { ["login"] = entry.Key },
                ["suspended_at"] = entry.Value.Str("suspendedAt")
            }))
        };
    }

    private Reply RestTeams(Account account, string? owner)
    {
        if (!account.Allows("members")) return Reply.Error(403, "Resource not accessible by integration.");
        var teams = Repositories.Where(repo => repo.Visible(account) && (owner is null || Same(repo.Owner, owner)))
            .SelectMany(repo => repo.Teams.Select(team => (repo.Owner, team.Key, team.Value)))
            .Where(team => owner is not null || team.Value.Strings("members").Contains(account.Login, StringComparer.OrdinalIgnoreCase))
            .DistinctBy(team => (team.Owner.ToLowerInvariant(), team.Key.ToLowerInvariant()));
        return Reply.Json(Array(teams.Select(team => Team(team.Key, team.Value))));
    }

    private Reply RepoRest(Request request, Account account, Match route, bool issueComment)
    {
        if (Repo(route.Groups[1].Value) is not { } repo || !repo.Visible(account))
            return Reply.Error(404, "Repository not found.");

        var numberText = route.Groups[2].Value;
        if (numberText.Length == 0)
            return Reply.Json(new JsonObject
            {
                ["full_name"] = repo.Name, ["html_url"] = repo.Url, ["private"] = repo.Private, ["default_branch"] = repo.Branch
            });

        if (!int.TryParse(numberText, out var number)) return Reply.Error(404, "Item not found.");
        var item = Items().FirstOrDefault(item => item.Number == number && Same(item.Repo.Name, repo.Name) &&
            (issueComment ? !item.IsDiscussion : item.IsPull));
        if (item is null) return Reply.Error(404, "Item not found.");

        if (request.Method == "POST")
        {
            var input = ObjectBody(request);
            try
            {
                if (issueComment)
                {
                    var comment = SaveComment(item, account, input.Str("body"));
                    return Reply.Json(new JsonObject
                    {
                        ["id"] = comment.Fields.Int("databaseId"), ["html_url"] = item.CommentUrl(comment.Id, comment.Fields),
                        ["created_at"] = comment.Fields.Str("createdAt"), ["body"] = comment.Fields.Str("body"),
                        ["user"] = RestPerson(account.Login)
                    }, 201);
                }

                var review = SaveReview(item, account, input.Str("commit_id") ?? item.Head, input.Str("event"), input.Str("body"),
                    input.At("comments") as JsonArray);
                return Reply.Json(RestReview(item, review.Id, review.Fields), 200);
            }
            catch (PostRefused error) { return Reply.Error(error.Status, error.Message); }
        }

        var tail = route.Groups[3].Value;
        if (tail.StartsWith("reviews/", StringComparison.Ordinal))
        {
            var requested = tail["reviews/".Length..];
            var review = item.Reviews.FirstOrDefault(entry => entry.Value.Int("databaseId")?.ToString() == requested || entry.Key == requested);
            return review.Value is null ? Reply.Error(404, "Review not found.") : Reply.Json(RestReview(item, review.Key, review.Value));
        }

        return tail switch
        {
            "commits" => Reply.Json(Array(RestPage(request, item.Commits.Take(250)).Select(commit => RestCommit(commit.Key, commit.Value)))),
            "requested_reviewers" => account.Allows("restMembers") ? Reply.Json(RequestedReviewers(item)) : Reply.Error(403, "Resource not accessible by integration."),
            _ when (request.Headers.GetValueOrDefault("Accept") ?? "").Contains("application/vnd.github.diff", StringComparison.OrdinalIgnoreCase) =>
                item.Fields.Int("diffStatus") is 406 or 422
                    ? Reply.Error(item.Fields.Int("diffStatus")!.Value, "Diff unavailable.")
                    : Reply.Text(item.Fields.Str("diff") ?? "", 200, "application/vnd.github.diff"),
            _ => Reply.Json(new JsonObject
            {
                ["node_id"] = item.Id, ["number"] = item.Number, ["title"] = item.Fields.Str("title"),
                ["body"] = item.Fields.Str("body") ?? "", ["html_url"] = item.Url, ["draft"] = item.Draft,
                ["state"] = item.State == "OPEN" ? "open" : "closed", ["merged"] = item.State == "MERGED",
                ["merged_at"] = item.MergedAt, ["closed_at"] = item.ClosedAt,
                ["created_at"] = item.Created, ["updated_at"] = item.Updated, ["user"] = RestPerson(item.Author),
                ["head"] = new JsonObject { ["sha"] = item.Head, ["ref"] = HeadRef(item) },
                ["base"] = new JsonObject { ["ref"] = BaseRef(item) }
            })
        };
    }

    private static IEnumerable<T> RestPage<T>(Request request, IEnumerable<T> entries)
    {
        var size = int.TryParse(request.Query.GetValueOrDefault("per_page"), out var count) ? Math.Clamp(count, 1, 100) : 30;
        var page = int.TryParse(request.Query.GetValueOrDefault("page"), out var index) ? Math.Max(1, index) : 1;
        var skip = (long)(page - 1) * size;
        return skip > int.MaxValue ? [] : entries.Skip((int)skip).Take(size);
    }

    private JsonObject RestCommit(string oid, JsonObject commit) => new()
    {
        ["sha"] = oid,
        ["author"] = RestPerson(commit.Str("author")),
        ["commit"] = new JsonObject
        {
            ["message"] = commit.Str("message") ?? "",
            ["author"] = new JsonObject { ["name"] = CommitName(commit), ["date"] = commit.Str("committedDate") }
        }
    };

    private JsonObject RestReview(Item item, string id, JsonObject review) => new()
    {
        ["id"] = review.Int("databaseId"), ["node_id"] = id,
        ["user"] = RestPerson(review.Str("author")), ["body"] = review.Str("body") ?? "",
        ["state"] = ReviewState(review), ["submitted_at"] = review.Str("submittedAt"),
        ["commit_id"] = review.Str("commitOid"), ["html_url"] = item.CommentUrl(id, review, review: true)
    };

    private JsonObject RequestedReviewers(Item item) => new()
    {
        ["users"] = Array(item.Fields.Strings("reviewRequests").Where(request => !request.Contains('/')).Select(RestPerson)),
        ["teams"] = Array(item.Fields.Strings("reviewRequests").Where(request => request.Contains('/')).Select(request =>
        {
            var slug = request.Split('/')[1];
            return Team(slug, item.Repo.Fields.At("teams").At(slug));
        }))
    };

    private static JsonObject Team(string slug, JsonNode? team) => new()
    {
        ["slug"] = slug,
        ["name"] = team.Str("name") ?? slug
    };

    [GeneratedRegex(@"\A/repos/([^/]+/[^/]+)(?:/pulls/([0-9]+)(?:/(commits|requested_reviewers|reviews(?:/[0-9]+)?))?)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex RepoPath();

    [GeneratedRegex(@"\A/repos/([^/]+/[^/]+)/issues/([0-9]+)/comments\z", RegexOptions.CultureInvariant)]
    private static partial Regex IssueCommentsPath();

    [GeneratedRegex(@"\A/orgs/([^/]+)/teams\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrgTeamsPath();
}

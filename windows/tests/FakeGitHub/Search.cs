using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private JsonObject Search(string operation, JsonObject vars, Account account, JsonArray errors)
    {
        var discussion = operation == "DiscoverDiscussions";
        var query = vars.Str("q") ?? throw new BadRequest("Search requires q.");
        var terms = SearchTerm().Matches(query).Select(match => match.Value.Replace("\"", "", StringComparison.Ordinal))
            .Select(term => term.Split(':', 2))
            .Select(pair => pair.Length == 2
                ? new Qualifier(pair[0].TrimStart('-'), Same(pair[1], "@me") ? account.Login : pair[1], pair[0].StartsWith('-'))
                : new Qualifier("", pair[0], false))
            .ToList();
        var sort = terms.FirstOrDefault(term => term.Name == "sort")?.Value ?? "updated-desc";
        var scope = terms.Where(term => !term.Negated && (term.Name is "repo" or "user" or "org")).ToList();
        var filters = terms.Except(scope).Where(term => term.Name != "sort").ToList();
        var allowed = !discussion || account.Allows("discussions");
        if (!allowed) errors.Add(Error("FORBIDDEN", "Resource not accessible by integration.", "search"));

        var matches = Items().Where(item => allowed && item.IsDiscussion == discussion && item.Repo.Visible(account))
            .Where(item => scope.Count == 0 || scope.Any(term => Matches(item, term)))
            .Where(item => filters.All(term => Matches(item, term) != term.Negated));
        Func<Item, DateTimeOffset?> date = item => Date(sort.StartsWith("created-", StringComparison.Ordinal) ? item.Created : item.Updated);
        var ordered = sort.EndsWith("-asc", StringComparison.Ordinal) ? matches.OrderBy(date) : matches.OrderByDescending(date);
        var rows = ordered.ThenBy(item => item.Id, StringComparer.Ordinal).ToList();

        var result = Page(rows, Offset(vars.Str("after")), 100, discussion ? DiscussionStamp : item => Stamp(item));
        if (discussion) result["discussionCount"] = rows.Count;
        else if (operation == "Discover") result["issueCount"] = rows.Count;
        return result;
    }

    private sealed record Qualifier(string Name, string Value, bool Negated);

    private static bool Matches(Item item, Qualifier term)
    {
        var value = term.Value;
        var comments = item.Comments.Concat(item.Comments.SelectMany(comment => comment.Value.Records("replies")));
        var reviews = item.Reviews.Where(review => ReviewState(review.Value) != "PENDING");
        var participants = comments.Concat(reviews.Where(review => !string.IsNullOrEmpty(review.Value.Str("body")) ||
            review.Value.List("comments").Any()));
        var body = item.Fields.Str("body") ?? "";
        bool Assigned() => item.Fields.Strings("assignees").Contains(value, StringComparer.OrdinalIgnoreCase);
        bool Commented() => participants.Any(entry => Same(entry.Value.Str("author"), value));
        bool Mentioned() => item.Fields.Strings("mentions").Contains(value, StringComparer.OrdinalIgnoreCase) ||
            Mentions(body, value) || participants.Any(entry => Mentions(entry.Value.Str("body"), value)) ||
            reviews.Any(review => review.Value.List("comments").Any(comment => Mentions(comment.Str("body"), value)));
        return term.Name switch
        {
            "is" or "type" => value.ToLowerInvariant() switch
            {
                "pr" => item.IsPull,
                "issue" => !item.IsPull && !item.IsDiscussion,
                "discussion" => item.IsDiscussion,
                "open" => item.State == "OPEN",
                "closed" => item.State != "OPEN",
                "merged" => item.State == "MERGED",
                "unmerged" => item.IsPull && item.State != "MERGED",
                "draft" => item.Draft,
                "answered" => item.Answer.Value is not null,
                _ => false
            },
            "state" => Same(item.State, value),
            "draft" => Same(item.Draft.ToString(), value),
            "archived" => Same((item.Repo.Fields.Bool("archived") ?? false).ToString(), value),
            "author" => Same(item.Author, value),
            "assignee" => Assigned(),
            "mentions" => Mentioned(),
            "commenter" => Commented(),
            "involves" => Same(item.Author, value) || Assigned() || Mentioned() || Commented(),
            "review-requested" => item.IsPull && item.Fields.Strings("reviewRequests").Any(request => Same(request, value) ||
                item.Repo.Teams.Any(team => Same(request, item.Repo.Owner + "/" + team.Key) &&
                    team.Value.Strings("members").Contains(value, StringComparer.OrdinalIgnoreCase))),
            "team-review-requested" => item.IsPull && item.Fields.Strings("reviewRequests").Contains(value, StringComparer.OrdinalIgnoreCase),
            "reviewed-by" => reviews.Any(review => Same(review.Value.Str("author"), value)),
            "repo" => Same(item.Repo.Name, value),
            "user" or "org" => Same(item.Repo.Owner, value),
            "closed" => DateMatches(item.ClosedAt, value),
            "merged" => DateMatches(item.MergedAt, value),
            "created" => DateMatches(item.Created, value),
            "updated" => DateMatches(item.Updated, value),
            "label" => item.Fields.Strings("labels").Contains(value, StringComparer.OrdinalIgnoreCase),
            "" => body.Contains(value, StringComparison.OrdinalIgnoreCase) ||
                item.Fields.Str("title")?.Contains(value, StringComparison.OrdinalIgnoreCase) == true,
            _ => false
        };
    }

    private static bool Mentions(string? body, string value) =>
        body is not null && Mention().Matches(body).Any(match => Same(match.Groups[1].Value, value));

    private static bool DateMatches(string? dateText, string term)
    {
        if (Date(dateText) is not { } date) return false;
        var range = term.Split("..", 2, StringSplitOptions.None);
        if (range.Length == 2)
            return (range[0] == "*" || DateMatches(dateText, ">=" + range[0])) &&
                (range[1] == "*" || DateMatches(dateText, "<=" + range[1]));

        var boundary = term.TrimStart('<', '>', '=');
        if (Date(boundary) is not { } at) return false;
        if (boundary.Length == 10) date = new DateTimeOffset(date.UtcDateTime.Date, TimeSpan.Zero);
        return term[..(term.Length - boundary.Length)] switch
        {
            ">" => date > at,
            ">=" => date >= at,
            "<" => date < at,
            "<=" => date <= at,
            "" or "=" => date == at,
            _ => false
        };
    }

    [GeneratedRegex(@"(?:[^\s""]|""[^""]*"")+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SearchTerm();

    [GeneratedRegex(@"(?:\A|[^a-zA-Z0-9_@-])@([a-zA-Z0-9_-]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Mention();
}

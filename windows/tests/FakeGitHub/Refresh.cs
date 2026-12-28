using System.Text.Json.Nodes;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private static readonly HashSet<string> IssueEvents = new(StringComparer.Ordinal)
    {
        "ClosedEvent", "ReopenedEvent", "RenamedTitleEvent", "LabeledEvent", "UnlabeledEvent"
    };

    private static readonly HashSet<string> PullEvents = new(StringComparer.Ordinal)
    {
        "ReadyForReviewEvent", "ConvertToDraftEvent", "MergedEvent", "HeadRefForcePushedEvent", "ReviewDismissedEvent"
    };

    private JsonObject Refresh(Item item, Account account, JsonObject vars, JsonArray errors, int index)
    {
        var result = new JsonObject { ["__typename"] = item.Type };
        if (item.IsDiscussion) return result;
        AddDescription(result, item);
        result["id"] = item.Id;
        result["updatedAt"] = item.Updated;
        result["closedAt"] = item.ClosedAt;
        result["author"] = Person(item.Author, type: true, avatar: true);
        var repository = new JsonObject
        {
            ["nameWithOwner"] = item.Repo.Name, ["url"] = item.Repo.Url, ["isPrivate"] = item.Repo.Private
        };
        result["repository"] = repository;
        result["assignees"] = Nodes(item.Fields.Strings("assignees").Take(10).Select(login => Person(login)));
        result["timelineItems"] = Timeline(item, account, vars);
        if (!item.IsPull)
        {
            result["issueState"] = item.State;
            result["stateReason"] = item.Fields.Str("stateReason");
            return result;
        }

        AddHead(result, item);
        result["merged"] = item.State == "MERGED";
        result["mergedAt"] = item.MergedAt;
        result["reviewDecision"] = item.Fields.Str("reviewDecision");
        result["mergeStateStatus"] = item.Fields.Str("mergeStateStatus") ?? (item.Draft ? "DRAFT" : "CLEAN");
        result["isInMergeQueue"] = item.Fields.Bool("isInMergeQueue") ?? false;
        result["autoMergeRequest"] = item.Fields.Str("autoMergeEnabledAt") is { } enabled
            ? new JsonObject { ["enabledAt"] = enabled } : null;

        var contents = !item.Repo.Private || account.Allows("contents");
        var history = item.Commits.ToList();
        var head = history.LastOrDefault(commit => commit.Key == item.Head);
        repository["defaultBranchRef"] = contents ? new JsonObject { ["name"] = item.Repo.Branch } : null;
        result["commits"] = Nodes(contents && head.Value is not null
            ? [new JsonObject { ["commit"] = Commit(head.Key, head.Value) }] : [], history.Count);
        if (!contents)
        {
            errors.Add(Error("FORBIDDEN", "Resource not accessible by integration.", "nodes", index, "commits", "nodes"));
            errors.Add(Error("FORBIDDEN", "Resource not accessible by integration.", "nodes", index, "repository", "defaultBranchRef"));
        }

        result["reviewRequests"] = Nodes(item.Fields.Strings("reviewRequests").Take(20)
            .Select((request, offset) => ReviewRequest(item, account, request, index, offset, errors)));
        var reviews = item.Reviews.Reverse().ToList();
        var submitted = reviews.Where(entry => ReviewState(entry.Value) != "PENDING");
        result["latestReviews"] = Nodes(submitted.DistinctBy(ReviewerKey, StringComparer.OrdinalIgnoreCase).Reverse().Take(20)
            .Select(entry => ReviewSummary(item, entry.Key, entry.Value, latest: true, contents)));
        var deciding = submitted.Where(entry => ReviewState(entry.Value) is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED")
            .DistinctBy(ReviewerKey, StringComparer.OrdinalIgnoreCase)
            .Where(entry => ReviewState(entry.Value) != "DISMISSED");
        result["latestOpinionatedReviews"] = Nodes(deciding.Reverse().Take(20)
            .Select(entry => ReviewSummary(item, entry.Key, entry.Value, latest: false, contents)));
        var mine = reviews.FirstOrDefault(entry => Same(entry.Value.Str("author"), account.Login));
        var pending = reviews.FirstOrDefault(entry => Same(entry.Value.Str("author"), account.Login) && ReviewState(entry.Value) == "PENDING");
        if (pending.Value is not null) mine = pending;
        result["viewerLatestReview"] = mine.Value is null ? null : ReviewSummary(item, mine.Key, mine.Value, latest: false, contents);
        result["statusCheckRollup"] = CheckRollup(item);
        return result;
    }

    private static string ReviewerKey((string Key, JsonObject Value) entry) => entry.Value.Str("author") ?? entry.Key;
    private static string ReviewState(JsonObject review) => review.Str("state") ?? "COMMENTED";
    private static string HeadRef(Item item) => item.Fields.Str("headRefName") ?? $"work-{item.Number}";
    private static string BaseRef(Item item) => item.Fields.Str("baseRefName") ?? item.Repo.Branch;

    private static void AddDescription(JsonObject result, Item item)
    {
        result["number"] = item.Number;
        result["title"] = item.Fields.Str("title") ?? $"{item.Type} {item.Number}";
        result["body"] = item.Fields.Str("body") ?? "";
        result["createdAt"] = item.Created;
        result["url"] = item.Url;
    }

    private static void AddHead(JsonObject result, Item item)
    {
        result["state"] = item.State;
        result["isDraft"] = item.Draft;
        result["headRefOid"] = item.Head;
        result["headRefName"] = HeadRef(item);
        result["baseRefName"] = BaseRef(item);
    }

    private JsonObject ReviewRequest(Item item, Account account, string request, int index, int offset, JsonArray errors)
    {
        var parts = request.Split('/', 2);
        JsonObject? reviewer;
        if (parts.Length == 1)
        {
            reviewer = Person(request, type: true);
            if (reviewer.Str("__typename") != "User") reviewer!.Remove("login");
        }
        else if (!account.Allows("members"))
        {
            errors.Add(Error("FORBIDDEN", "Resource not accessible by integration.", "nodes", index, "reviewRequests", "nodes", offset, "requestedReviewer"));
            reviewer = null;
        }
        else
        {
            reviewer = Team(parts[1], item.Repo.Fields.At("teams").At(parts[1]));
            reviewer["__typename"] = "Team";
        }

        return new JsonObject { ["requestedReviewer"] = reviewer };
    }

    private JsonObject ReviewSummary(Item item, string id, JsonObject review, bool latest, bool contents)
    {
        var result = new JsonObject
        {
            ["author"] = Person(review.Str("author")), ["state"] = ReviewState(review), ["submittedAt"] = review.Str("submittedAt"),
            ["commit"] = contents && review.Str("commitOid") is { } oid ? new JsonObject { ["oid"] = oid } : null
        };
        if (latest) result["url"] = item.CommentUrl(id, review, review: true);
        else result["fullDatabaseId"] = review.Int("databaseId")?.ToString();
        return result;
    }

    private string? CommitName(JsonObject commit) => commit.Str("authorName") ?? world.At("people").At(commit.Str("author") ?? "").Str("name");

    private JsonObject Commit(string oid, JsonObject commit) => new()
    {
        ["oid"] = oid, ["committedDate"] = commit.Str("committedDate"),
        ["author"] = new JsonObject { ["user"] = Person(commit.Str("author")), ["name"] = CommitName(commit) }
    };

    private static JsonObject? CheckRollup(Item item)
    {
        var checks = item.Fields.Records("checks").Select(entry => Check(entry.Key, entry.Value)).ToList();
        var state = item.Fields.Str("checkState");
        if (checks.Count == 0 && state is null) return null;
        var states = checks.Select(check => check.Str("__typename") == "StatusContext" ? check.Str("state") switch
        {
            "ERROR" or "FAILURE" => "FAILURE",
            "SUCCESS" => "SUCCESS",
            _ => "PENDING"
        } : check.Str("conclusion") switch
        {
            "FAILURE" or "TIMED_OUT" or "CANCELLED" or "ACTION_REQUIRED" or "STARTUP_FAILURE" or "STALE" => "FAILURE",
            "SUCCESS" or "NEUTRAL" or "SKIPPED" => "SUCCESS",
            _ => "PENDING"
        }).ToList();
        state ??= states.Contains("FAILURE") ? "FAILURE" : states.Contains("PENDING") ? "PENDING" : "SUCCESS";
        return new JsonObject { ["state"] = state, ["contexts"] = Nodes(checks.Take(100), checks.Count) };
    }

    private static JsonObject Check(string key, JsonObject fields)
    {
        if (fields.Str("type") == "StatusContext")
            return new JsonObject
            {
                ["__typename"] = "StatusContext", ["context"] = fields.Str("context") ?? key,
                ["state"] = fields.Str("state") ?? "PENDING", ["targetUrl"] = fields.Str("targetUrl"), ["createdAt"] = fields.Str("createdAt")
            };

        var check = fields.Pick("conclusion", "detailsUrl", "startedAt", "completedAt");
        check["__typename"] = "CheckRun";
        check["name"] = fields.Str("name") ?? key;
        check["status"] = fields.Str("status") ?? (fields.Str("conclusion") is null ? "IN_PROGRESS" : "COMPLETED");
        var suite = fields.At("checkSuite");
        var run = suite.At("workflowRun");
        check["checkSuite"] = suite is null ? null : new JsonObject
        {
            ["status"] = suite.Str("status"),
            ["workflowRun"] = run is null ? null : new JsonObject
            {
                ["runNumber"] = run.Int("runNumber"), ["event"] = run.Str("event"),
                ["workflow"] = run.At("workflow").Pick("id")
            }
        };
        return check;
    }

    private JsonObject Timeline(Item item, Account account, JsonObject vars)
    {
        var timeline = new List<(DateTimeOffset? At, JsonObject Node)>();
        foreach (var (id, comment) in item.Comments)
        {
            var node = GraphComment(item, id, comment, full: true);
            node["__typename"] = "IssueComment";
            timeline.Add((Date(node.Str("createdAt")), node));
        }

        foreach (var (id, review) in VisibleReviews(item, account))
        {
            var lines = review.List("comments").ToList();
            var node = new JsonObject
            {
                ["__typename"] = "PullRequestReview", ["id"] = id, ["url"] = item.CommentUrl(id, review, review: true),
                ["body"] = review.Str("body") ?? "", ["state"] = ReviewState(review), ["submittedAt"] = review.Str("submittedAt"),
                ["author"] = Person(review.Str("author"), type: true),
                ["comments"] = Nodes(lines.Take(1).Select(line => LineComment(line, full: false)), lines.Count)
            };
            timeline.Add((Date(review.Str("submittedAt")), node));
        }

        foreach (var (id, fields) in item.Fields.Records("timeline"))
        {
            var type = fields.Str("type");
            if (type is null || !IssueEvents.Contains(type) && !(item.IsPull && PullEvents.Contains(type))) continue;
            var date = fields.Str("createdAt") ?? item.Updated;
            var node = new JsonObject
            {
                ["__typename"] = type, ["id"] = id, ["createdAt"] = date, ["actor"] = Person(fields.Str("actor"), type: true)
            };
            switch (type)
            {
                case "ClosedEvent" when !item.IsPull:
                    node["stateReason"] = fields.Str("stateReason");
                    break;
                case "RenamedTitleEvent":
                    node["currentTitle"] = fields.Str("currentTitle") ?? item.Fields.Str("title");
                    break;
                case "LabeledEvent":
                case "UnlabeledEvent":
                    node["label"] = new JsonObject { ["name"] = fields.Str("label") ?? "" };
                    break;
                case "HeadRefForcePushedEvent":
                    var oid = fields.Str("afterOid");
                    node["afterCommit"] = oid is null ? null : new JsonObject { ["abbreviatedOid"] = oid[..Math.Min(7, oid.Length)] };
                    break;
            }
            timeline.Add((Date(date), node));
        }

        var since = Date(vars.Str("since"));
        var ordered = timeline.Where(entry => since is null || entry.At is null || entry.At >= since)
            .OrderBy(entry => entry.At ?? DateTimeOffset.MaxValue).Select(entry => entry.Node).ToList();
        return Page(ordered, Offset(vars.Str("after")), 50, node => node);
    }

    private static IEnumerable<(string Key, JsonObject Value)> VisibleReviews(Item item, Account account) =>
        item.IsPull ? item.Reviews.Where(review => ReviewState(review.Value) != "PENDING" ||
            Same(review.Value.Str("author"), account.Login)) : [];

    private JsonObject LineComment(JsonNode? line, bool full)
    {
        var node = new JsonObject { ["path"] = line.Str("path"), ["body"] = line.Str("body") ?? "" };
        if (full)
        {
            node["line"] = line.Int("line");
            node["author"] = Person(line.Str("author"));
        }
        return node;
    }

    private JsonObject GraphComment(Item item, string id, JsonObject comment, bool full)
    {
        var result = new JsonObject
        {
            ["createdAt"] = comment.Str("createdAt") ?? item.Updated,
            ["author"] = Person(comment.Str("author"), type: full),
            ["body"] = comment.Str("body") ?? ""
        };
        if (full)
        {
            result["id"] = id;
            result["url"] = item.CommentUrl(id, comment);
        }
        return result;
    }
}

using System.Text.Json.Nodes;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private sealed class PostRefused(int status, string message) : Exception(message)
    {
        internal int Status => status;
    }

    private static JsonObject Posted(Item item, Account account)
    {
        if (!item.IsPull)
            return new JsonObject
            {
                ["comments"] = Nodes(item.Comments.TakeLast(50).Select(x => new JsonObject
                {
                    ["body"] = x.Value.Str("body") ?? "", ["createdAt"] = x.Value.Str("createdAt"), ["viewerDidAuthor"] = Same(x.Value.Str("author"), account.Login)
                }))
            };
        var mine = item.Reviews.LastOrDefault(x => Same(x.Value.Str("author"), account.Login)).Value;
        return new JsonObject
        {
            ["viewerLatestReview"] = mine is null ? null : new JsonObject { ["state"] = ReviewState(mine), ["body"] = mine.Str("body") ?? "", ["submittedAt"] = mine.Str("submittedAt"),
                ["commit"] = mine.Str("commitOid") is { } oid ? new JsonObject { ["oid"] = oid } : null }
        };
    }

    private JsonObject Mutation(string operation, JsonNode? input, Account account, JsonArray errors)
    {
        var field = operation switch
        {
            "AddReview" => "addPullRequestReview",
            "AddComment" => "addComment",
            _ => "addDiscussionComment"
        };
        var id = input.Str(operation switch
        {
            "AddReview" => "pullRequestId",
            "AddComment" => "subjectId",
            _ => "discussionId"
        });
        var result = new JsonObject();
        try
        {
            var item = Items().FirstOrDefault(item => item.Id == id && item.Repo.Visible(account));
            if (item is null || item.IsDiscussion != (operation == "AddDiscussionComment") || operation == "AddReview" && !item.IsPull)
                throw new PostRefused(404, "Could not resolve the subject.");
            if (operation == "AddReview")
            {
                var review = SaveReview(item, account, input.Str("commitOID"), input.Str("event"), input.Str("body"), input.At("comments") as JsonArray);
                result[field] = new JsonObject
                {
                    ["pullRequestReview"] = new JsonObject
                    {
                        ["url"] = item.CommentUrl(review.Id, review.Fields, review: true), ["state"] = ReviewState(review.Fields)
                    }
                };
            }
            else
            {
                var comment = SaveComment(item, account, input.Str("body"));
                var url = new JsonObject { ["url"] = item.CommentUrl(comment.Id, comment.Fields) };
                result[field] = item.IsDiscussion
                    ? new JsonObject { ["comment"] = url }
                    : new JsonObject { ["commentEdge"] = new JsonObject { ["node"] = url } };
            }
        }
        catch (PostRefused error)
        {
            var type = error.Status switch { 403 => "FORBIDDEN", 404 => "NOT_FOUND", _ => "UNPROCESSABLE" };
            errors.Add(Error(type, error.Message, field));
            result[field] = null;
        }
        return result;
    }

    private (string Id, JsonObject Fields) SaveReview(Item item, Account account, string? oid, string? action, string? body,
        JsonArray? lines)
    {
        var canWrite = account.Allows("pullRequestsWrite", account.Kind != "app");
        if (!canWrite) throw new PostRefused(403, "Resource not accessible by integration.");
        if (item.State != "OPEN") throw new PostRefused(422, "Pull request is closed.");
        var state = action switch
        {
            "APPROVE" => "APPROVED",
            "REQUEST_CHANGES" => "CHANGES_REQUESTED",
            "COMMENT" => "COMMENTED",
            _ => throw new PostRefused(422, "Unsupported review event.")
        };
        if (action != "COMMENT" && Same(item.Author, account.Login))
            throw new PostRefused(422, "You cannot review your own pull request with this event.");
        if (string.IsNullOrEmpty(oid) || oid != item.Head && !item.Commits.Any(entry => entry.Key == oid))
            throw new PostRefused(422, "Unknown review commit.");
        if (action != "APPROVE" && string.IsNullOrWhiteSpace(body) && (lines?.Count ?? 0) == 0)
            throw new PostRefused(422, "Review body is required.");

        var at = NowText;
        var fields = new JsonObject
        {
            ["author"] = account.Login, ["submittedAt"] = at, ["state"] = state, ["commitOid"] = oid, ["body"] = body ?? ""
        };
        if (lines is not null)
        {
            fields["comments"] = Array(lines.OfType<JsonObject>().Select(line =>
            {
                var copy = line.Pick("body", "path", "line");
                copy["author"] = account.Login;
                return copy;
            }));
        }
        var id = Insert(item, "reviews", "review", fields, at);
        if (item.Fields.At("reviewRequests") is JsonArray requests)
            foreach (var request in requests.Where(request => Same(request.String(), account.Login)).ToList())
                requests.Remove(request);

        RecordPost(item, account, id, fields.Str("body")!, item.CommentUrl(id, fields, review: true), at, action, oid);
        return (id, fields);
    }

    private (string Id, JsonObject Fields) SaveComment(Item item, Account account, string? body)
    {
        var permission = item.IsDiscussion ? "discussionsWrite" : item.IsPull ? "pullRequestsWrite" : "issuesWrite";
        if (!account.Allows(permission, account.Kind != "app") || item.IsDiscussion && !account.Allows("discussions"))
            throw new PostRefused(403, "Resource not accessible by integration.");
        if (item.Fields.Bool("locked") == true || item.IsDiscussion && item.State != "OPEN")
            throw new PostRefused(422, "This conversation is closed to comments.");
        if (string.IsNullOrWhiteSpace(body)) throw new PostRefused(422, "Comment body is required.");

        var at = NowText;
        var fields = new JsonObject { ["author"] = account.Login, ["createdAt"] = at, ["body"] = body };
        var id = Insert(item, "comments", "comment", fields, at);
        RecordPost(item, account, id, body, item.CommentUrl(id, fields), at);
        return (id, fields);
    }

    private string Insert(Item item, string collection, string prefix, JsonObject fields, string at)
    {
        var next = item.Fields.Records(collection).Select(entry => entry.Value.Int("databaseId") ?? 0).DefaultIfEmpty().Max() + 1;
        var records = Collection(item.Fields, collection);
        var id = NextId(prefix);
        while (records.ContainsKey(id)) id = NextId(prefix);
        fields["databaseId"] = next;
        records[id] = fields;
        item.Fields["updatedAt"] = at;
        return id;
    }

    private void RecordPost(Item item, Account account, string id, string body, string url, string at,
        string? action = null, string? oid = null)
    {
        var post = new JsonObject
        {
            ["kind"] = action is not null ? "review" : item.IsDiscussion ? "discussion-comment" : "comment",
            ["account"] = account.Login, ["subjectId"] = item.Id, ["repo"] = item.Repo.Name, ["number"] = item.Number,
            ["id"] = id, ["body"] = body, ["url"] = url, ["createdAt"] = at
        };
        if (action is not null)
        {
            post["event"] = action;
            post["commitOID"] = oid;
        }
        posts.Add(post);
    }
}

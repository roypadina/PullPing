using System.Text.Json.Nodes;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private JsonObject LastWords(Item item)
    {
        var comments = item.Comments.ToList();
        return new JsonObject
        {
            ["id"] = item.Id, ["createdAt"] = item.Created, ["author"] = Person(item.Author, type: true),
            ["comments"] = Nodes(comments.TakeLast(5).Select(comment => new JsonObject
            {
                ["createdAt"] = comment.Value.Str("createdAt") ?? item.Updated,
                ["author"] = Person(comment.Value.Str("author"), type: true)
            }), comments.Count)
        };
    }

    private JsonObject PullDiscussion(Item item, Account account)
    {
        var result = new JsonObject();
        AddDescription(result, item);
        AddHead(result, item);
        result["author"] = Person(item.Author);
        result["reviews"] = Nodes(VisibleReviews(item, account).TakeLast(50).Select(review => new JsonObject
        {
            ["author"] = Person(review.Value.Str("author")),
            ["state"] = ReviewState(review.Value), ["submittedAt"] = review.Value.Str("submittedAt"),
            ["body"] = review.Value.Str("body") ?? "",
            ["comments"] = Nodes(review.Value.List("comments").Take(50).Select(line => LineComment(line, full: true)))
        }));
        result["comments"] = Nodes(item.Comments.TakeLast(100).Select(comment => GraphComment(item, comment.Key, comment.Value, full: false)));
        return result;
    }

    private JsonObject IssueDiscussion(Item item)
    {
        var result = new JsonObject { ["state"] = item.State };
        AddDescription(result, item);
        result["author"] = Person(item.Author);
        result["labels"] = Labels(item.Fields, 20);
        result["repository"] = new JsonObject { ["labels"] = Labels(item.Repo.Fields, 50) };
        result["comments"] = Nodes(item.Comments.TakeLast(100).Select(comment => GraphComment(item, comment.Key, comment.Value, full: false)));
        return result;
    }

    private static JsonObject Labels(JsonNode holder, int limit) =>
        Nodes(holder.Strings("labels").Take(limit).Select(label => new JsonObject { ["name"] = label }));

    private JsonObject RefreshDiscussion(Item item, Account account)
    {
        var result = DiscussionStamp(item);
        AddDescription(result, item);
        // The RefreshDiscussions fixture includes url, but the current Swift query only asks for it on comments and answers.
        result.Remove("url");
        result["closedAt"] = item.ClosedAt;
        result["stateReason"] = item.Fields.Str("stateReason");
        var canManage = Same(account.Login, item.Author) || Same(account.Login, item.Repo.Owner);
        result["viewerCanClose"] = item.Fields.Bool("viewerCanClose") ?? (canManage && item.State == "OPEN");
        result["viewerCanReopen"] = item.Fields.Bool("viewerCanReopen") ?? (canManage && item.State != "OPEN");
        result["author"] = Person(item.Author, type: true);
        result["category"] = Category(item, full: true);
        result["repository"] = new JsonObject { ["nameWithOwner"] = item.Repo.Name };
        var answer = item.Answer;
        result["answer"] = answer.Value is null ? null : new JsonObject { ["id"] = answer.Key, ["url"] = item.CommentUrl(answer.Key, answer.Value) };
        result["answerChosenAt"] = item.Fields.Str("answerChosenAt");
        result["answerChosenBy"] = Person(item.Fields.Str("answerChosenBy"), type: true);
        result["comments"] = ThreadComments(item, full: true);
        return result;
    }

    private JsonObject DiscussionThread(Item item)
    {
        var result = new JsonObject();
        AddDescription(result, item);
        result["closed"] = item.State != "OPEN";
        result["locked"] = item.Fields.Bool("locked") ?? false;
        result["author"] = Person(item.Author);
        result["category"] = Category(item, full: false);
        var answer = item.Answer;
        result["answer"] = answer.Value is null ? null : GraphComment(item, answer.Key, answer.Value, full: false);
        result["comments"] = ThreadComments(item, full: false);
        return result;
    }

    private static JsonObject Category(Item item, bool full)
    {
        var category = item.Fields.At("category");
        var result = new JsonObject { ["name"] = category.Str("name") ?? "General" };
        if (full) result["isAnswerable"] = category.Bool("isAnswerable") ?? false;
        return result;
    }

    private JsonObject ThreadComments(Item item, bool full)
    {
        var comments = item.Comments.ToList();
        JsonObject Comment((string Key, JsonObject Value) entry)
        {
            var comment = GraphComment(item, entry.Key, entry.Value, full);
            if (!full) comment["isAnswer"] = entry.Key == item.AnswerId;
            return comment;
        }

        return Nodes(comments.TakeLast(full ? 20 : 100).Select(entry =>
        {
            var comment = Comment(entry);
            var replies = Item.Chronological(entry.Value, "replies", "createdAt", item.Updated).ToList();
            comment["replies"] = Nodes(replies.TakeLast(full ? 10 : 50).Select(Comment), full ? replies.Count : null);
            return comment;
        }), full ? comments.Count : null);
    }
}

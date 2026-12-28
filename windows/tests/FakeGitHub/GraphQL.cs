using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        "Me", "Discover", "Page", "Stamps", "Refresh", "Items",
        "DiscoverDiscussions", "DiscussionStamps", "RefreshDiscussions", "LastWords",
        "Discussion", "IssueDiscussion", "DiscussionThread", "Head", "Posted",
        "AddReview", "AddComment", "AddDiscussionComment"
    };

    private Reply GraphQL(string operation, JsonObject envelope, Account account)
    {
        var vars = envelope.At("variables") as JsonObject ?? new JsonObject();
        var errors = new JsonArray();
        var data = new JsonObject();
        var reportsRate = operation is not ("Items" or "AddReview" or "AddComment" or "AddDiscussionComment");
        AdvanceRateWindow();
        var used = spent.GetValueOrDefault(account.Login);
        if (used >= Budget) return WithScopes(Limited(), account);

        switch (operation)
        {
            case "Me":
                data["viewer"] = Person(account.Login, avatar: true);
                break;
            case "Discover":
            case "Page":
            case "DiscoverDiscussions":
                if (operation == "Discover") data["viewer"] = Person(account.Login);
                data["search"] = Search(operation, vars, account, errors);
                break;
            case "Stamps":
            case "Refresh":
            case "DiscussionStamps":
            case "RefreshDiscussions":
            case "LastWords":
                data["nodes"] = Array(vars.List("ids").Select((id, index) =>
                    One(id.String(), account, errors, ["nodes", index], item => operation switch
                    {
                        "Stamps" => item.IsDiscussion ? new JsonObject() : Stamp(item, state: true),
                        "Refresh" => Refresh(item, account, vars, errors, index),
                        "DiscussionStamps" => item.IsDiscussion ? DiscussionStamp(item) : new JsonObject(),
                        "RefreshDiscussions" => item.IsDiscussion ? RefreshDiscussion(item, account) : new JsonObject(),
                        _ => !item.IsPull && !item.IsDiscussion ? LastWords(item) : new JsonObject()
                    })));
                break;
            case "Discussion":
            case "IssueDiscussion":
            case "DiscussionThread":
            case "Head":
            case "Posted":
                data["node"] = One(vars.Str("id"), account, errors, ["node"], item => operation switch
                {
                    "Discussion" when item.IsPull => PullDiscussion(item, account),
                    "IssueDiscussion" when !item.IsPull && !item.IsDiscussion => IssueDiscussion(item),
                    "DiscussionThread" when item.IsDiscussion => DiscussionThread(item),
                    "Head" when item.IsPull => new JsonObject { ["headRefOid"] = item.Head, ["state"] = item.State },
                    "Posted" => Posted(item, account),
                    _ => new JsonObject()
                });
                break;
            case "Items":
                data = CleanupItems(envelope.Str("query") ?? "", vars, account, errors);
                break;
            default:
                data = Mutation(operation, vars.At("input"), account, errors);
                break;
        }

        spent[account.Login] = used + 1;
        if (reportsRate)
            data["rateLimit"] = new JsonObject { ["cost"] = 1, ["remaining"] = Budget - used - 1, ["resetAt"] = Iso(resetAt) };

        var response = new JsonObject { ["data"] = data };
        if (errors.Count > 0) response["errors"] = errors;
        return WithScopes(Reply.Json(response), account);
    }

    private JsonObject? One(string? id, Account account, JsonArray errors, JsonNode?[] path, Func<Item, JsonObject> project)
    {
        var item = Items().FirstOrDefault(item => item.Id == id && item.Repo.Visible(account));
        if (item is null)
            errors.Add(Error("NOT_FOUND", $"Could not resolve to a node with the global id of '{Redact(id ?? "")}'", path));
        else if (item.IsDiscussion && !account.Allows("discussions"))
            errors.Add(Error("FORBIDDEN", "Resource not accessible by integration.", path));
        else
            return project(item);
        return null;
    }

    private JsonObject CleanupItems(string query, JsonObject vars, Account account, JsonArray errors)
    {
        var data = new JsonObject();
        foreach (Match match in ItemAlias().Matches(query))
        {
            var alias = match.Groups[1].Value;
            var kind = match.Groups[4].Value;
            var repoName = vars.Str(match.Groups[2].Value) + "/" + vars.Str(match.Groups[3].Value);
            var number = vars.Int(match.Groups[5].Value);
            var repo = Repo(repoName);
            if (repo is null || !repo.Visible(account))
            {
                data[alias] = null;
                errors.Add(Error("NOT_FOUND", "Could not resolve to a repository.", alias));
                continue;
            }

            var discussion = kind == "discussion";
            var item = Items().FirstOrDefault(item => item.Number == number && item.IsDiscussion == discussion && Same(item.Repo.Name, repoName));
            JsonObject? state = null;
            if (item is null)
                errors.Add(Error("NOT_FOUND", "Could not resolve to an item.", alias, kind));
            else if (discussion && !account.Allows("discussions"))
                errors.Add(Error("FORBIDDEN", "Resource not accessible by integration.", alias, kind));
            else
            {
                state = new JsonObject { ["closedAt"] = item.ClosedAt };
                if (discussion)
                    state["closed"] = item.State != "OPEN";
                else if (item.IsPull)
                {
                    state["state"] = item.State;
                    state["mergedAt"] = item.MergedAt;
                }
                else
                    state["issueState"] = item.State;
            }
            data[alias] = new JsonObject { [kind] = state };
        }
        return data;
    }

    private static JsonObject Stamp(Item item, bool state = false)
    {
        var result = new JsonObject { ["id"] = item.Id, ["updatedAt"] = item.Updated };
        if (state) result[item.IsPull ? "state" : "issueState"] = item.State;
        return result;
    }

    private static JsonObject DiscussionStamp(Item item) => new()
    {
        ["id"] = item.Id, ["updatedAt"] = item.Updated,
        ["closed"] = item.State != "OPEN", ["isAnswered"] = item.Answer.Value is not null
    };

    [GeneratedRegex(@"\b(i[0-9]+)\s*:\s*repository\s*\(\s*owner\s*:\s*\$(o[0-9]+)\s*,\s*name\s*:\s*\$(n[0-9]+)\s*\)\s*\{\s*(discussion|issueOrPullRequest)\s*\(\s*number\s*:\s*\$(k[0-9]+)\s*\)",
        RegexOptions.CultureInvariant)]
    private static partial Regex ItemAlias();
}

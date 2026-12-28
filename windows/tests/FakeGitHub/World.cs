using System.Globalization;
using System.Text.Json.Nodes;

namespace PullPing.FakeGitHub;

internal static class Shape
{
    internal static JsonNode? At(this JsonNode? node, string key) =>
        node is JsonObject obj && obj.TryGetPropertyValue(key, out var value) ? value : null;

    internal static string? Str(this JsonNode? node, string key) => node.At(key).String();
    internal static string? String(this JsonNode? node) =>
        node is JsonValue val && val.TryGetValue<string>(out var value) ? value : null;

    internal static bool? Bool(this JsonNode? node, string key) =>
        node.At(key) is JsonValue val && val.TryGetValue<bool>(out var value) ? value : null;

    internal static int? Int(this JsonNode? node, string key) =>
        node.At(key) is JsonValue val && val.TryGetValue<int>(out var value) ? value : null;

    internal static IEnumerable<JsonNode?> List(this JsonNode? node, string key) =>
        node.At(key) is JsonArray list ? list : [];

    internal static IEnumerable<string> Strings(this JsonNode? node, string key) =>
        node.List(key).Select(String).OfType<string>();

    internal static IEnumerable<(string Key, JsonObject Value)> Records(this JsonNode? node, string key) =>
        node.At(key) is JsonObject obj
            ? obj.Where(pair => pair.Value is JsonObject).Select(pair => (pair.Key, (JsonObject)pair.Value!))
            : [];

    internal static JsonObject Pick(this JsonNode? node, params string[] keys)
    {
        var result = new JsonObject();
        foreach (var key in keys) result[key] = node.At(key)?.DeepClone();
        return result;
    }

    internal static JsonArray Array(IEnumerable<JsonNode?> nodes) => new(nodes.ToArray());

    internal static JsonObject Nodes(IEnumerable<JsonNode?> nodes, int? total = null)
    {
        var result = new JsonObject { ["nodes"] = Array(nodes) };
        if (total is int count) result["totalCount"] = count;
        return result;
    }

    internal static JsonObject Page<T>(IReadOnlyList<T> rows, int offset, int limit, Func<T, JsonObject> project)
    {
        var count = Math.Clamp(rows.Count - offset, 0, limit);
        return new JsonObject
        {
            ["pageInfo"] = new JsonObject
            {
                ["hasNextPage"] = count > 0 && offset + count < rows.Count,
                ["endCursor"] = count > 0 ? $"offset:{offset + count}" : null
            },
            ["nodes"] = Array(rows.Skip(offset).Take(count).Select(project))
        };
    }

    internal static int Offset(string? cursor)
    {
        if (cursor is null) return 0;
        if (!cursor.StartsWith("offset:", StringComparison.Ordinal) ||
            !int.TryParse(cursor.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
            throw new BadRequest("Unknown cursor.");
        return offset;
    }

    internal static DateTimeOffset? Date(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.ToUniversalTime() : null;

    internal static string Iso(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static bool Same(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    internal static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is null)
                target.Remove(key);
            else if (value is JsonObject child)
            {
                if (target[key] is not JsonObject existing)
                    target[key] = existing = new JsonObject();
                Merge(existing, child);
            }
            else
                target[key] = value.DeepClone();
        }
    }

    internal static JsonObject Collection(JsonObject target, string name)
    {
        if (target[name] is not JsonObject child) target[name] = child = new JsonObject();
        return child;
    }
}

internal sealed class BadRequest(string message) : Exception(message);

internal sealed record Account(string Login, JsonObject Settings)
{
    internal string Kind => Settings.Str("kind") ?? "classic";
    internal string? Token => Settings.Str("token");
    internal string? Refresh => Settings.Str("refreshToken");
    internal string? ClientId => Settings.Str("clientId");
    internal IEnumerable<string> Scopes => Settings.Strings("scopes");
    internal bool Allows(string permission, bool fallback = true) => Settings.At("permissions").Bool(permission) ?? fallback;
}

internal sealed record Repository(string Name, JsonObject Fields)
{
    internal string Owner => Name.Split('/')[0];
    internal string Url => $"https://github.com/{Name}";
    internal string Branch => Fields.Str("defaultBranch") ?? "main";
    internal bool Private => Fields.Bool("private") ?? false;

    internal bool Visible(Account account) => !Private || Fields.Strings("readers").Contains(account.Login, StringComparer.OrdinalIgnoreCase) ||
        Shape.Same(account.Login, Owner) || account.Settings.Records("installations").Any(installation =>
            Shape.Same(installation.Key, Owner) && installation.Value.Str("suspendedAt") is null);

    internal IEnumerable<(string Key, JsonObject Value)> Teams => Fields.Records("teams");
}

internal sealed record Item(string Id, string Type, Repository Repo, JsonObject Fields, string WorldDate)
{
    internal int Number => Fields.Int("number") ?? 0;
    internal string? Author => Fields.Str("author");
    internal string State => IsDiscussion ? Fields.Bool("closed") == true ? "CLOSED" : "OPEN" : Fields.Str("state") ?? "OPEN";
    internal string Created => Fields.Str("createdAt") ?? WorldDate;
    internal string Updated => Fields.Str("updatedAt") ?? Created;
    internal string? ClosedAt => State == "OPEN" ? null : Fields.Str("closedAt") ?? Fields.Str("mergedAt") ?? Updated;
    internal string? MergedAt => State == "MERGED" ? Fields.Str("mergedAt") ?? ClosedAt : null;
    internal bool Draft => Fields.Bool("isDraft") ?? false;
    internal bool IsPull => Type == "PullRequest";
    internal bool IsDiscussion => Type == "Discussion";
    internal string Url => Fields.Str("url") ?? $"{Repo.Url}/{(IsPull ? "pull" : IsDiscussion ? "discussions" : "issues")}/{Number}";
    internal string Head => Fields.Str("headRefOid") ?? Commits.LastOrDefault().Key ?? "";
    internal IEnumerable<(string Key, JsonObject Value)> Commits => Fields.Records("commits")
        .OrderBy(commit => Shape.Date(commit.Value.Str("committedDate")));
    internal IEnumerable<(string Key, JsonObject Value)> Comments => Chronological(Fields, "comments", "createdAt", Updated);
    internal IEnumerable<(string Key, JsonObject Value)> Reviews => Chronological(Fields, "reviews", "submittedAt");
    internal string? AnswerId => Fields.Str("answerId");
    internal (string Key, JsonObject Value) Answer => Comments
        .SelectMany(comment => Chronological(comment.Value, "replies", "createdAt", Updated).Prepend(comment))
        .FirstOrDefault(comment => comment.Key == AnswerId);

    internal string CommentUrl(string id, JsonObject comment, bool review = false) =>
        comment.Str("url") ?? $"{Url}#{(review ? "pullrequestreview" : IsDiscussion ? "discussioncomment" : "issuecomment")}-{comment.Int("databaseId")?.ToString(CultureInfo.InvariantCulture) ?? id}";

    internal static IEnumerable<(string Key, JsonObject Value)> Chronological(JsonNode node, string collection, string date,
        string? fallback = null) =>
        node.Records(collection).OrderBy(record => Shape.Date(record.Value.Str(date) ?? fallback));
}

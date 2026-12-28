using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static PullPing.FakeGitHub.Shape;

namespace PullPing.FakeGitHub;

internal sealed partial class GitHub
{
    private static readonly (string Collection, string Type)[] ItemKinds =
        [("pullRequests", "PullRequest"), ("issues", "Issue"), ("discussions", "Discussion")];

    private readonly JsonObject world;
    private readonly TextWriter log;
    private readonly object gate = new();
    private readonly JsonArray requests = [];
    private readonly JsonArray posts = [];
    private readonly JsonArray messages = [];
    private readonly HashSet<string> secrets = new(StringComparer.Ordinal);
    private readonly HashSet<string> expired = new(StringComparer.Ordinal);
    private readonly List<Rule> failures = [];
    private readonly List<Rule> delays = [];
    private readonly Dictionary<string, int> spent = new(StringComparer.Ordinal);
    private readonly string worldDate;
    private DateTimeOffset? clock;
    private DateTimeOffset resetAt;
    private int sequence;

    internal GitHub(JsonObject world, TextWriter log)
    {
        this.world = world;
        this.log = log;
        clock = Date(world.Str("time"));
        worldDate = Iso(Now);
        resetAt = Date(world.At("rateLimit").Str("resetAt")) ?? Now.AddHours(1);
        RememberAccounts();
    }

    internal string Address { get; set; } = "";
    private DateTimeOffset Now => clock ?? DateTimeOffset.UtcNow;
    private string NowText => Iso(Now);
    private IEnumerable<Account> Accounts => world.Records("accounts").Select(pair => new Account(pair.Key, pair.Value));
    private IEnumerable<Repository> Repositories => world.Records("repositories").Select(pair => new Repository(pair.Key, pair.Value));

    private Repository? Repo(string? name) => Repositories.FirstOrDefault(repo => Same(repo.Name, name));

    private IEnumerable<Item> Items()
    {
        foreach (var (collection, type) in ItemKinds)
        foreach (var (id, fields) in world.Records(collection))
            if (Repo(fields.Str("repo")) is { } repo)
                yield return new Item(id, type, repo, fields, worldDate);
    }

    private Account? SignedIn(Request request) => string.IsNullOrEmpty(request.Token) || expired.Contains(request.Token)
        ? null : Accounts.FirstOrDefault(candidate => candidate.Token == request.Token);

    internal async Task<Reply?> Handle(Request request, CancellationToken stop)
    {
        var control = request.Path == "/_test" || request.Path.StartsWith("/_test/", StringComparison.Ordinal);
        JsonObject? envelope = null;
        string? operation = null;
        if (request is { Method: "POST", Path: "/graphql" })
        {
            try
            {
                envelope = JsonNode.Parse(request.Body) as JsonObject;
                operation = envelope.Str("operationName") ?? OperationPattern().Match(envelope.Str("query") ?? "").Groups[1].Value;
            }
            catch (JsonException) { }
        }

        Rule? delay;
        Rule? failure;
        lock (gate)
        {
            Remember(request.Token);
            if (control) return RouteSafely(() => Control(request));

            Record(request, operation, envelope.At("variables"));
            delay = Take(delays, request, operation);
            failure = Take(failures, request, operation);
        }

        if (delay is not null) await Task.Delay(delay.Milliseconds, stop);

        lock (gate)
        {
            if (failure is not null) return Fail(failure.Kind);
            return RouteSafely(() => Route(request, operation, envelope));
        }
    }

    private static Reply? RouteSafely(Func<Reply?> route)
    {
        try { return route(); }
        catch (JsonException) { return Reply.Error(400, "Invalid JSON."); }
        catch (BadRequest error) { return Reply.Error(400, error.Message); }
    }

    private Reply Route(Request request, string? operation, JsonObject? envelope)
    {
        if (request is { Method: "POST", Path: "/graphql" })
        {
            if (envelope is null) return Reply.Error(400, "Invalid GraphQL JSON.");
            if (!Operations.Contains(operation ?? "")) return Unknown("operation", string.IsNullOrEmpty(operation) ? "(unnamed)" : operation);
            if (SignedIn(request) is not { } account) return Reply.Error(401, "Bad credentials.");
            return GraphQL(operation!, envelope, account);
        }

        if (request is { Method: "POST", Path: "/login/device/code" }) return StartDevice(request);
        if (request is { Method: "POST", Path: "/login/oauth/access_token" }) return DeviceToken(request);
        if (request is { Method: "GET", Path: "/login/device" })
            return Reply.Text("Use POST /_test/approve-device to approve the test code.\n", 200);

        if (request.Method == "POST" && (request.Path == "/" || IsTopic(request.Path)))
            return Publish(request);
        return Rest(request);
    }

    private Reply Control(Request request)
    {
        if (request.Method == "GET")
        {
            return request.Path switch
            {
                "/_test/requests" => Reply.Json(Redacted(requests)!),
                "/_test/posts" => Reply.Json(posts),
                "/_test/ntfy" => Reply.Json(messages),
                _ => Unknown("path", request.Path)
            };
        }

        if (request.Method != "POST") return Unknown("path", request.Path);
        switch (request.Path)
        {
            case "/_test/patch":
                Patch(ObjectBody(request));
                break;
            case "/_test/fail":
                QueueRule(ObjectBody(request), failures, delay: false);
                break;
            case "/_test/slow":
                QueueRule(ObjectBody(request), delays, delay: true);
                break;
            case "/_test/time":
                clock = Date(ObjectBody(request).Str("time")) ?? throw new BadRequest("Expected an ISO 8601 time.");
                return Reply.Json(new JsonObject { ["time"] = NowText });
            case "/_test/approve-device":
                ApproveDevice(ObjectBody(request));
                break;
            case "/_test/expire-token":
                var account = FindAccount(ObjectBody(request));
                if (string.IsNullOrEmpty(account.Token)) throw new BadRequest("Account has no token.");
                expired.Add(account.Token);
                break;
            default:
                return Unknown("path", request.Path);
        }

        return Reply.Json(new JsonObject { ["ok"] = true });
    }

    private void Patch(JsonObject patch)
    {
        foreach (var (collection, _) in ItemKinds)
        foreach (var (id, changes) in patch.Records(collection))
        {
            if (changes.ContainsKey("updatedAt") || world.At(collection).At(id) is not JsonObject existing) continue;
            var updated = (JsonObject)existing.DeepClone();
            Merge(updated, changes);
            if (!JsonNode.DeepEquals(updated, existing))
                changes["updatedAt"] = NowText;
        }

        Merge(world, patch);
        RememberAccounts();
        if (patch.ContainsKey("rateLimit"))
        {
            spent.Clear();
            resetAt = Date(world.At("rateLimit").Str("resetAt")) ?? Now.AddHours(1);
        }
    }

    private static JsonObject ObjectBody(Request request) =>
        JsonNode.Parse(request.Body) as JsonObject ?? throw new BadRequest("Expected a JSON object.");

    private Account FindAccount(JsonObject body) =>
        Accounts.FirstOrDefault(account => Same(account.Login, body.Str("account")))
        ?? throw new BadRequest("Unknown account.");

    private sealed class Rule(string kind, int count, int milliseconds, string? path, string? operation)
    {
        internal string Kind => kind;
        internal int Milliseconds => milliseconds;
        internal int Remaining { get; set; } = count;
        internal bool Matches(Request request, string? name) =>
            (path is null || path == request.Path) && (operation is null || operation == name);
    }

    private static void QueueRule(JsonObject body, List<Rule> rules, bool delay)
    {
        var count = body.Int("count") ?? 1;
        var kind = body.Str("kind") ?? body.Int("kind")?.ToString() ?? "";
        var milliseconds = body.Int("milliseconds") ?? -1;
        if (count < 1 || (delay ? milliseconds < 0 : kind is not ("401" or "403" or "500" or "502" or "drop" or "rate-limited")))
            throw new BadRequest("Invalid rule count, failure kind, or delay.");
        rules.Add(new Rule(kind, count, milliseconds, body.Str("path"), body.Str("operation")));
    }

    private static Rule? Take(List<Rule> rules, Request request, string? operation)
    {
        var next = rules.FindIndex(rule => rule.Matches(request, operation));
        if (next < 0) return null;
        var rule = rules[next];
        rule.Remaining--;
        if (rule.Remaining == 0) rules.RemoveAt(next);
        return rule;
    }

    private Reply? Fail(string kind)
    {
        switch (kind)
        {
            case "drop":
                return null;
            case "403":
                var sso = Reply.Json(new JsonObject
                {
                    ["message"] = "Resource protected by organization SAML enforcement.",
                    ["errors"] = new JsonArray(Error("FORBIDDEN", "Resource protected by organization SAML enforcement."))
                }, 403);
                sso.Headers["X-GitHub-SSO"] = "required";
                return sso;
            case "rate-limited":
                return Limited();
            default:
                return Reply.Error(int.Parse(kind), kind == "401" ? "Bad credentials." : "Injected failure.");
        }
    }

    private Reply Limited()
    {
        AdvanceRateWindow();
        var reply = Reply.Json(new JsonObject
        {
            ["message"] = "API rate limit exceeded.",
            ["errors"] = new JsonArray(Error("RATE_LIMITED", "API rate limit exceeded."))
        }, 403);
        reply.Headers["X-RateLimit-Remaining"] = "0";
        reply.Headers["X-RateLimit-Reset"] = resetAt.ToUnixTimeSeconds().ToString();
        return reply;
    }

    private void AdvanceRateWindow()
    {
        if (Now < resetAt) return;
        resetAt = Now.AddHours(1);
        spent.Clear();
    }

    private int Budget => Math.Max(0, world.At("rateLimit").Int("remaining") ?? 5000);

    private Reply WithScopes(Reply reply, Account account)
    {
        if (account.Kind == "classic")
            reply.Headers["X-OAuth-Scopes"] = string.Join(", ", account.Scopes.Where(scope => ScopePattern().IsMatch(scope)));
        else if (account.Kind == "app")
            reply.Headers["X-OAuth-Scopes"] = "";
        return reply;
    }

    private JsonObject? Person(string? login, bool type = false, bool avatar = false)
    {
        if (login is null) return null;
        var person = world.At("people").At(login);
        var result = new JsonObject { ["login"] = login };
        if (type) result["__typename"] = person.Str("type") ?? "User";
        if (avatar) result["avatarUrl"] = person.Str("avatarUrl");
        return result;
    }

    private bool IsTopic(string path) => path.StartsWith('/') && world.Strings("ntfyTopics").Contains(path[1..], StringComparer.Ordinal);

    private Reply Publish(Request request)
    {
        var message = request.Body.TrimStart().StartsWith('{') || request.Headers.GetValueOrDefault("Content-Type")?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true
            ? ObjectBody(request)
            : new JsonObject { ["message"] = request.Body };
        var topic = request.Path == "/" ? message.Str("topic") : request.Path[1..];
        if (string.IsNullOrEmpty(topic) || !IsTopic("/" + topic)) return Unknown("path", request.Path);
        var id = NextId("message");
        message["topic"] = topic;
        messages.Add(message);
        return Reply.Json(new JsonObject { ["id"] = id, ["event"] = "message", ["topic"] = topic });
    }

    private string NextId(string prefix) => $"fake-{prefix}-{++sequence}";

    private void RememberAccounts()
    {
        foreach (var account in Accounts)
        {
            Remember(account.Token);
            Remember(account.Refresh);
        }
    }

    private void Remember(string? value)
    {
        if (!string.IsNullOrEmpty(value)) secrets.Add(value);
    }

    private string Redact(string value)
    {
        foreach (var secret in secrets.OrderByDescending(secret => secret.Length))
            value = value.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return value;
    }

    private JsonNode? Redacted(JsonNode? value) => value switch
    {
        JsonArray list => Array(list.Select(Redacted)),
        JsonObject obj => new JsonObject(obj.Select(pair => KeyValuePair.Create(pair.Key, Redacted(pair.Value)))),
        JsonValue scalar when scalar.String() is { } text => JsonValue.Create(Redact(text)),
        _ => value?.DeepClone()
    };

    private void Record(Request request, string? operation, JsonNode? variables)
    {
        var row = new JsonObject
        {
            ["method"] = request.Method,
            ["path"] = IsTopic(request.Path) ? "/<topic>" : request.Path
        };
        if (operation is not null) row["operation"] = operation;
        if (SignedIn(request) is { } account) row["account"] = account.Login;
        if (operation is "Discover" or "Page" or "DiscoverDiscussions")
            row["search"] = variables.Str("q");
        if (variables.At("ids") is JsonArray ids)
            row["ids"] = Array(ids.Select(id => (JsonNode?)JsonValue.Create(id.String())));
        if (variables.Str("id") is { } id)
            row["id"] = id;
        foreach (var key in new[] { "per_page", "page" })
            if (request.Query.TryGetValue(key, out var raw) && int.TryParse(raw, out var number))
                row[key] = number;
        requests.Add(row);
        if (log != Console.Error) log.WriteLine(Redacted(row)!.ToJsonString());
    }

    private Reply Unknown(string category, string name)
    {
        var message = $"Unknown {category}: {Redact(name)}";
        log.WriteLine(new JsonObject { ["message"] = message }.ToJsonString());
        return Reply.Error(501, message);
    }

    private static JsonObject Error(string type, string message, params JsonNode?[] path)
    {
        var result = new JsonObject { ["type"] = type, ["message"] = message };
        if (path.Length > 0) result["path"] = new JsonArray(path);
        return result;
    }

    [GeneratedRegex(@"\A\s*(?:query|mutation)\s+([_A-Za-z][_0-9A-Za-z]*)", RegexOptions.CultureInvariant)]
    private static partial Regex OperationPattern();

    [GeneratedRegex(@"\A[a-zA-Z0-9_:\-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ScopePattern();
}

using System.Globalization;
using System.Text.Json.Nodes;

namespace PullPing;

/// <param name="Scopes">`X-OAuth-Scopes`; null for fine-grained and GitHub App tokens, which have permissions instead.</param>
/// <param name="Status">`Ok`, or `MissingScope("repo")` when a classic or OAuth token has neither `repo` nor `public_repo`.</param>
internal sealed record Viewer(string Login, Url? AvatarURL, ValueList<string>? Scopes, AccountStatus Status);

/// <summary>
/// One client per poll: it sums the GraphQL cost and keeps the last rate limit and scopes, plus a partial-data warning.
/// Throws `AccountStatusException`. Its parts are in Discovery, Refresh, RefreshDiscussions, CommitDetails, LastWord, Review and SessionCleanup.
/// </summary>
internal sealed partial class GitHubClient(IHttp http, string token)
{
    internal IHttp Http { get; } = http;
    internal string Token { get; } = token;
    internal int Cost { get; private set; }
    internal RateLimit? RateLimit { get; private set; }
    /// <summary>GitHub returned data plus errors (SAML, missing access): the data is used, this status is shown.</summary>
    internal AccountStatus? Warning { get; set; }
    /// <summary>The last answer left out the team of a review request: that needs Members: Read (`FillTeams` asks elsewhere).</summary>
    internal bool TeamsRefused { get; private set; }
    internal ValueList<string>? Scopes { get; private set; }
    /// <summary>Repository: its default branch, asked once per poll (`FillCommitDetails`).</summary>
    internal Dictionary<string, string?> DefaultBranches { get; } = new(StringComparer.Ordinal);
    /// <summary>REST calls that failed in this poll (`MaxOutages`).</summary>
    internal int Outages { get; set; }
    /// <summary>Pull requests a refresh left out until the next poll, and those that waited long enough (`FillCommitDetails`).</summary>
    internal HashSet<string> Held { get; set; } = new(StringComparer.Ordinal);
    internal HashSet<string> Overdue { get; set; } = new(StringComparer.Ordinal);

    internal sealed record Installation(string Owner, bool Suspended);

    /// <summary>Wait before the one retry of a 502/503/504 (GitHub's transient gateway errors); tests set 0.</summary>
    internal static TimeSpan RetryDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Fields a refresh can do without. Commits and the default branch need Contents: Read on a private repository
    /// (`FillCommitDetails` asks elsewhere), and the team of a review request Members: Read (`FillTeams`).
    /// `workflowRun` only tells replaced checks apart: without it GitHub's own CI state is used.
    /// </summary>
    internal static readonly ValueSet<string> Spared = ["commits", "commit", "afterCommit", "defaultBranchRef", "requestedReviewer", "workflowRun"];

    internal async Task<Viewer> Me()
    {
        var data = await Run(GraphQL.Me, MeData.FromJson);
        var scopes = HasScopes(Token) ? Scopes : null;
        return new(data.Viewer.Login, data.Viewer.AvatarUrl, scopes, ScopeStatus(scopes) ?? AccountStatus.Ok);
    }

    internal async Task<ValueList<Installation>> Installations()
    {
        var reply = await Send(RestRequest("/user/installations?per_page=100"));
        var installations = reply.Status == 200 ? Json.TryRead(reply.Body, node => Json.Object(node).Need("installations", x => Json.List(x, item =>
        {
            var o = Json.Object(item);
            var account = o.Read("account", Json.Object);
            var login = account?.Read("login", Json.Text);
            var slug = account?.Read("slug", Json.Text);
            return new Installation(login ?? slug ?? "an enterprise", o.Read("suspended_at", Json.Text) is not null);
        }))) : null;
        if (installations is null) throw new AccountStatusException(StatusOf(reply, [], hasData: false) ?? AccountStatus.Failed($"HTTP {reply.Status}"));
        if (reply.Header("X-GitHub-SSO") is not null) throw new AccountStatusException(AccountStatus.SsoRequired);
        return installations.OrderBy(x => x.Owner, StringComparer.Ordinal).ToValueList();
    }

    /// <summary>A GraphQL POST with this client's token.</summary>
    internal HttpCall Request(string query, JsonObject? variables = null)
    {
        var body = Json.Object(("query", query), ("variables", variables?.DeepClone() ?? new JsonObject()));
        return new HttpCall("POST", GitHubServer.GraphQL, [], Json.Bytes(body, JsonStyle.Compact))
            .With("Authorization", $"bearer {Token}").With("Content-Type", "application/json");
    }

    private HttpCall RestRequest(string path, string accept = "application/vnd.github+json") =>
        new HttpCall("GET", GitHubServer.Api(path), []).With("Authorization", $"bearer {Token}").With("Accept", accept);

    /// <summary>Sends it, once more after a transient gateway error.</summary>
    internal async Task<HttpReply> Send(HttpCall call)
    {
        var reply = await SendOnce(call);
        if (reply.Status is not (502 or 503 or 504)) return reply;
        await Task.Delay(RetryDelay);
        return await SendOnce(call);
    }

    private async Task<HttpReply> SendOnce(HttpCall call)
    {
        try { return await Http.Send(call); }
        catch (AccountStatusException) { throw; }
        catch (Exception e) { throw new AccountStatusException(StatusOf(e)); }
    }

    /// <summary>`await client.Run(GraphQL.Me, MeData.FromJson)`.</summary>
    internal async Task<T> Run<T>(string query, Func<JsonNode?, T> read, JsonObject? variables = null) where T : class
    {
        var reply = await Send(Request(query, variables));
        Scopes = ScopesOf(reply);
        GraphQLResponse<T>? body = null;
        JsonNode? json = null;
        try
        {
            json = Json.Parse(reply.Body);
            body = GraphQLResponse<T>.FromJson(json, read);
        }
        catch (DecodeException e)
        {
            if (reply.IsOk) throw new AccountStatusException(AccountStatus.Failed($"Unexpected response: {e.Message}"));
        }

        var errors = body?.Errors ?? [];
        var status = StatusOf(reply, errors, body?.Data is not null);
        if (body?.Data is not { } payload || !reply.IsOk)
            throw new AccountStatusException(status ?? AccountStatus.Failed($"HTTP {reply.Status}"));

        // The cost is decoded separately so a malformed rate limit can't discard the payload.
        try
        {
            if (GraphQLResponse<RateLimitHolder>.FromJson(json, RateLimitHolder.FromJson).Data?.RateLimit is { } limit)
            {
                Cost += limit.Cost;
                RateLimit = limit;
            }
        }
        catch (DecodeException) { }

        if (status is not null) Warning = status;
        TeamsRefused = errors.Any(e => PermissionRefused(e) && e.Path?.Contains("requestedReviewer") == true);
        return payload;
    }

    /// <summary>Maps an HTTP response and its GraphQL errors; null = fine (partial data with unknown errors is used as is). (Swift's `status(_:errors:hasData:)`.)</summary>
    internal static AccountStatus? StatusOf(HttpReply reply, IReadOnlyList<GraphQLError> errors, bool hasData)
    {
        if (reply.Status == 401) return AccountStatus.BadToken;
        if ((reply.Status is 403 or 429 && reply.Header("x-ratelimit-remaining") == "0") || errors.Any(e => e.Type == "RATE_LIMITED"))
        {
            var resetAt = double.TryParse(reply.Header("x-ratelimit-reset"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds)
                ? Dates.FromUnix(seconds) : DateTimeOffset.UtcNow.Plus(60);
            return AccountStatus.RateLimited(resetAt);
        }
        if (errors.Any(e => e.Message.Contains("SAML", StringComparison.Ordinal))) return AccountStatus.SsoRequired;
        if (errors.Any(e => PermissionRefused(e) && (e.Path is null || !e.Path.Any(Spared.Contains)))) return AccountStatus.MissingPermission("");
        if (!reply.IsOk) return AccountStatus.Failed($"HTTP {reply.Status}");
        return hasData ? null : AccountStatus.Failed(errors.FirstOrDefault()?.Message ?? "Empty response");
    }

    private static bool PermissionRefused(GraphQLError error) => error.Message.Contains("Resource not accessible", StringComparison.Ordinal);

    /// <summary>Swift's `status(for:)`: `AccountStatusException`'s own, `OfflineException` = `Offline`, else `Failed` with its message.</summary>
    internal static AccountStatus StatusOf(Exception e) => e switch
    {
        AccountStatusException mapped => mapped.Status,
        OfflineException => AccountStatus.Offline,
        _ => AccountStatus.Failed(e.Message),
    };
    /// <summary>Classic and OAuth tokens list their scopes; fine-grained tokens send no header (null).</summary>
    internal static ValueList<string>? ScopesOf(HttpReply reply) =>
        reply.Header("X-OAuth-Scopes")?.Split(',').Select(Text.TrimSpaces).Where(scope => scope.Length != 0).ToValueList();
    /// <summary>
    /// GitHub App user (`ghu_`) and installation (`ghs_`) tokens have permissions, not scopes: GitHub still sends an
    /// empty `X-OAuth-Scopes` header for them. Fine-grained tokens send none.
    /// </summary>
    internal static bool HasScopes(string token) => !token.StartsWith("ghu_", StringComparison.Ordinal) && !token.StartsWith("ghs_", StringComparison.Ordinal);
    internal static AccountStatus? ScopeStatus(IReadOnlyList<string>? scopes) =>
        scopes is not null && !scopes.Contains("repo") && !scopes.Contains("public_repo") ? AccountStatus.MissingScope("repo") : null;
}

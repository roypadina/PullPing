using System.Globalization;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>Drops the session links of items that ended a while ago, looking up on GitHub the ones PullPing no longer tracks.</summary>
internal static class SessionCleanup
{
    internal sealed record Item(PRState State, DateTimeOffset? ClosedAt);

    /// <summary>An account that may be asked, with its token. `ToString` hides that.</summary>
    internal sealed record Reader(string Login, string Token, ValueSet<string>? Owners = null, IHttp? Http = null)
    {
        public override string ToString() => $"Reader {Login}";
    }

    internal sealed record Outcome
    {
        internal ValueList<(SessionLink Link, Item Item)> Removed { get; init; } = [];
        internal ValueList<SessionLink> Unknown { get; init; } = [];
        internal ValueList<SessionLink> Running { get; init; } = [];
    }

    internal const int Batch = 20;

    /// <summary>The conversations that are open now.</summary>
    internal static Task<ValueSet<string>> OpenNow(IReadOnlyList<SessionLink> links)
    {
        if (links.Count == 0) return Task.FromResult(ValueSet<string>.Empty);
        var env = Paths.Environment;
        var live = new Live(Live.DirectoryOf(env)).Agents().Select(agent => agent.Conversation).ToHashSet(StringComparer.Ordinal);
        return Task.FromResult(links.Where(link => live.Contains(link.SessionID)
            || DeliveryDesk.Running(link.SessionID, link.Agent, env, DateTimeOffset.UtcNow, Processes.Current)).Select(link => link.SessionID).ToValueSet());
    }

    internal static ValueList<Reader> Readers(IReadOnlyList<Account> accounts, TrackedState state, GitHubAccess github)
    {
        return accounts.Where(account => account.Enabled).Select(account =>
        {
            var connection = github.Connect(account);
            var owners = state.Prs.Values.Where(pr => pr.AccountID == account.Id)
                .Select(pr => Owner(pr.Repo)).OfType<string>().ToValueSet();
            return new Reader(account.Login, connection.Token, owners, connection);
        }).ToValueList();
    }

    private static string? Owner(string repo) => repo.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant();

    internal static string Key(PRRef pr) => pr.Text.ToLowerInvariant();

    internal static ValueMap<string, Item> Tracked(TrackedState state)
    {
        var known = new Dictionary<string, Item>(StringComparer.Ordinal);
        foreach (var pr in state.Prs.Values) known.TryAdd(Key(pr.Ref), new(pr.State, pr.ClosedAt));
        return known.ToValueMap();
    }

    internal static ValueList<SessionLink> Drops(IReadOnlyList<SessionLink> links, IReadOnlyDictionary<string, Item> known, int days, DateTimeOffset now) =>
        links.Where(link => known.TryGetValue(Key(link.Pr), out var item) && item.State != PRState.Open && item.ClosedAt is { } closed
            && now.Since(closed) >= days * 86_400.0).ToValueList();

    internal static async Task<ValueMap<string, Item>> Resolve(IReadOnlyList<SessionLink> links, IReadOnlyDictionary<string, Item> known, IReadOnlyList<Reader> readers, IHttp http)
    {
        var result = new Dictionary<string, Item>(known, StringComparer.Ordinal);
        var left = links.Select(link => link.Pr).Where(pr => !result.ContainsKey(Key(pr)) && pr.Repo.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 2)
            .Distinct().ToList();
        int Score(Reader reader)
        {
            var login = reader.Login.ToLowerInvariant();
            return left.Count(pr => Owner(pr.Repo) is { } owner && (owner == login || reader.Owners?.Contains(owner) == true));
        }

        foreach (var reader in readers.Where(reader => reader.Token.Length != 0).OrderByDescending(Score))
        {
            if (left.Count == 0) break;
            var client = new GitHubClient(reader.Http ?? http, reader.Token);
            foreach (var chunk in left.Chunk(Batch))
            {
                try
                {
                    foreach (var (pr, item) in await client.Items(chunk)) result[Key(pr)] = item;
                }
                catch (AccountStatusException) { break; } // A bad token or a rate limit fails the rest too.
            }
            left.RemoveAll(pr => result.ContainsKey(Key(pr)));
        }
        return result.ToValueMap();
    }

    internal static async Task<Outcome> Run(AutomationStore store, TrackedState state, IReadOnlyList<Reader> readers, int days, DateTimeOffset now, bool dryRun, IHttp http,
        Func<IReadOnlyList<SessionLink>, Task<ValueSet<string>>>? running = null)
    {
        var links = store.Load().Sessions;
        var known = await Resolve(links, Tracked(state), readers, http);
        var candidates = Drops(links, known, days, now);
        var busy = candidates.Count > 0 && running is not null ? await running(candidates) : ValueSet<string>.Empty;
        var toDrop = candidates.Where(link => !busy.Contains(link.SessionID)).ToValueSet();
        var removed = dryRun ? candidates.Where(toDrop.Contains).ToValueList() : store.Mutate(file =>
        {
            // Recheck whole links under the lock. A link changed since the lookup belongs to another run.
            var gone = file.Sessions.Where(toDrop.Contains).ToValueList();
            file.Sessions = file.Sessions.RemoveAll(toDrop.Contains);
            return gone;
        });
        return new()
        {
            Removed = removed.Select(link => (link, known[Key(link.Pr)])).ToValueList(),
            Unknown = links.Where(link => !known.ContainsKey(Key(link.Pr))).ToValueList(),
            Running = candidates.Where(link => busy.Contains(link.SessionID)).ToValueList(),
        };
    }

    internal static ValueList<ActivityEntry> Entries(Outcome outcome, DateTimeOffset at) =>
        outcome.Removed.Select(removed => ActivityEntry.OfLinkRemoved(removed.Link, removed.Item, at)).ToValueList();
}

internal sealed partial class GitHubClient
{
    internal Task<ValueMap<PRRef, SessionCleanup.Item>> Items(IReadOnlyList<PRRef> refs)
    {
        var variables = new JsonObject();
        for (var i = 0; i < refs.Count; i++)
        {
            var parts = refs[i].Repo.Split('/', StringSplitOptions.RemoveEmptyEntries);
            variables[$"o{i}"] = parts[0];
            variables[$"n{i}"] = parts[1];
            variables[$"k{i}"] = refs[i].Number;
        }
        return Run(GraphQL.Items(refs), Read, variables);

        ValueMap<PRRef, SessionCleanup.Item> Read(JsonNode? node)
        {
            var data = Json.Object(node);
            var result = new Dictionary<PRRef, SessionCleanup.Item>();
            for (var i = 0; i < refs.Count; i++)
            {
                var repo = data.Read($"i{i}", Json.Object);
                var pullOrIssue = repo?.Read("issueOrPullRequest", ReadNode);
                var discussion = repo?.Read("discussion", ReadNode);
                if ((pullOrIssue ?? discussion)?.ToItem() is { } item) result[refs[i]] = item;
            }
            return result.ToValueMap();
        }
    }

    private sealed record ItemNode(string? State, string? IssueState, DateTimeOffset? ClosedAt, DateTimeOffset? MergedAt, bool? Closed)
    {
        internal SessionCleanup.Item? ToItem() => (State ?? IssueState ?? (Closed is { } flag ? (flag ? "CLOSED" : "OPEN") : null)) switch
        {
            "OPEN" => new(PRState.Open, null),
            "MERGED" => new(PRState.Merged, MergedAt ?? ClosedAt),
            "CLOSED" => new(PRState.Closed, ClosedAt),
            _ => null,
        };
    }

    private static ItemNode ReadNode(JsonNode? node)
    {
        var item = Json.Object(node);
        return new(item.Read("state", Json.Text), item.Read("issueState", Json.Text), item.Read("closedAt", Json.IsoDate),
            item.Read("mergedAt", Json.IsoDate), item.Read("closed", Json.Flag));
    }
}

internal static partial class AutomationCLI
{
    internal static (int? Days, bool DryRun, bool Json) ParsePrune(IReadOnlyList<string> args)
    {
        var (values, flags, positional) = Parse(args, ValueSet.Create<string>(["older-than"]), ValueSet.Create<string>(["dry-run", "json"]));
        NoArguments(positional);
        int? days = null;
        if (values.TryGetValue("older-than", out var raw))
        {
            days = Text.Int(raw);
            if (days is null or < 0 or > 365) throw new Usage("--older-than must be 0 to 365 days");
        }
        return (days, flags.Contains("dry-run"), flags.Contains("json"));
    }

    /// <summary>`pullping session prune`.</summary>
    internal static async Task<CliResult> Prune(IReadOnlyList<string> args, AutomationStore store, TrackedState state, Prefs prefs, GitHubAccess github, string? log, DateTimeOffset now,
        Func<IReadOnlyList<SessionLink>, Task<ValueSet<string>>>? running = null)
    {
        (int? Days, bool DryRun, bool Json) options;
        try { options = ParsePrune(args); }
        catch (Exception e) when (e is Usage or HelpRequested) { return Outcome(e, "session"); }
        var days = options.Days ?? prefs.Settings.SessionCleanupDays;
        var accounts = prefs.Accounts.Where(account => account.Enabled).ToValueList();
        var readers = SessionCleanup.Readers(accounts, state, github);
        SessionCleanup.Outcome result;
        try
        {
            result = await SessionCleanup.Run(store, state, readers, days, now, options.DryRun, github.Http, running);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return new("", $"pullping: {store.Failure ?? e.Message}", 1);
        }
        if (store.Failure is { } failure) return new("", $"pullping: {failure}", 1);
        if (!options.DryRun && log is not null) ActivityLog.Write(SessionCleanup.Entries(result, now), log);

        if (options.Json)
        {
            static JsonObject Row(SessionLink link) => PullPing.Json.Object(("repo", link.Pr.Repo), ("number", link.Pr.Number),
                ("discussion", link.Pr.Discussion == true), ("session", link.SessionID));
            var removed = result.Removed.Select(entry =>
            {
                var row = Row(entry.Link);
                row["state"] = entry.Item.State.Raw();
                row["closedAt"] = entry.Item.ClosedAt?.Iso() ?? "";
                return row;
            });
            return CliResult.Done(JsonText(Json.Object(("dryRun", options.DryRun), ("days", days), ("removed", Json.Array(removed)),
                ("unknown", Json.Array(result.Unknown.Select(Row))), ("running", Json.Array(result.Running.Select(Row))))));
        }

        static string ShortID(SessionLink link) => Text.Prefix(link.SessionID, 8) + "…";
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"{(options.DryRun ? "Would remove" : "Removed")} {result.Removed.Count} links (merged or closed {days}+ days ago){(result.Removed.Count == 0 ? "." : ":")}"),
        };
        lines.AddRange(result.Removed.Select(entry => $"  {entry.Link.Pr.InWords}  {entry.Item.State.Raw()} {(entry.Item.ClosedAt is { } closed ? Stamp(closed)[..10] : "")}  {ShortID(entry.Link)}"));
        if (accounts.Count == 0) lines.Add("No GitHub account in PullPing: only tracked pull requests were checked.");
        if (result.Unknown.Count > 0)
        {
            lines.Add($"Kept {result.Unknown.Count.ToString(CultureInfo.InvariantCulture)} PullPing couldn't look up on GitHub (no account sees them, or GitHub didn't answer):");
            lines.AddRange(result.Unknown.Select(link => $"  {link.Pr.InWords}  {ShortID(link)}"));
        }
        if (result.Running.Count > 0)
            lines.Add($"Kept {result.Running.Count.ToString(CultureInfo.InvariantCulture)} whose session is open now: " + string.Join(", ", result.Running.Select(link => link.Pr.InWords)));
        return CliResult.Done(string.Join('\n', lines));
    }
}

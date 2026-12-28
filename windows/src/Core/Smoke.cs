using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>One poll without a window (`PULLPING_SMOKE=1`).</summary>
internal static class SmokeRunner
{
    internal static readonly Guid AccountID = new("00000000-0000-0000-0000-000000000001");

    internal static Task<int> Run(string token, string? statePath) =>
        Run(token, statePath, WebHttp.Shared, SystemClock.Shared, Environment.GetCommandLineArgs().Contains("--items", StringComparer.Ordinal));

    /// <summary>Exit code 0 for success, 2 for auth or scope, 3 for network, and 1 for other failures.</summary>
    internal static async Task<int> Run(string token, string? statePath, IHttp transport, IClock clock, bool items = false)
    {
        if (token.Length == 0)
        {
            Console.WriteLine("error: PULLPING_TOKEN is empty");
            return 2;
        }

        var readOnly = new ReadOnlyTransport(transport);
        Viewer viewer;
        try { viewer = await new GitHubClient(readOnly, token).Me(); }
        catch (Exception e) { return Fail(GitHubClient.StatusOf(e), token); }
        if (!items)
        {
            Console.WriteLine($"login: {viewer.Login}   accounts: 1");
            if (viewer.Status != AccountStatus.Ok) Console.WriteLine($"status: {StatusText(viewer.Status, token)}");
        }

        var store = new StateStore(statePath);
        var poller = new Poller(readOnly, _ => token, store, () => new AppSettings { TrackDiscussions = true, TrackPullRequests = true }, clock: clock);
        var result = await poller.Poll(new Account(viewer.Login, id: AccountID));
        if (result is null) return 1;
        var s = result.Stats;
        if (!items)
        {
            Print($"discover: involved={s.Involved} requested={s.Requested} reviewed={s.Reviewed} issues={s.Issues} watched={s.Watched} watchedPulls={s.WatchedPulls}  pages={s.Pages}  cost={s.DiscoverCost}");
            Print($"stamps: tracked={s.Tracked} changed={s.Changed} new={s.New} dropped={s.Dropped}");
            Print($"refresh: batches={s.Batches} prs={s.Refreshed} cost={s.RefreshCost} remaining={s.RateLimit?.Remaining.ToString(CultureInfo.InvariantCulture) ?? "?"} resetAt={s.RateLimit?.ResetAt.Iso() ?? "?"}");
            Print($"discussions: found={s.Discussions} refreshed={s.DiscussionsRefreshed}  last words: read={s.LastWords}  cost={s.ExtraCost}");
        }
        switch (result.Status.Case)
        {
            case StatusCase.Ok:
                break;
            case StatusCase.SsoRequired:
            case StatusCase.MissingScope:
            case StatusCase.MissingPermission:
                if (!items) Console.WriteLine($"status: {StatusText(result.Status, token)} (partial data)");
                break;
            default:
                return Fail(result.Status, token);
        }

        var state = store.State;
        var prs = state.Prs.Values.Where(pr => pr.AccountID == AccountID);
        if (items)
        {
            var lines = prs.Select(pr => FormattableString.Invariant(
                $"{pr.Repo}#{pr.Number} {Attention.BucketOf(pr).Raw()} {Attention.NeedReasonOf(pr)?.Raw() ?? "-"}"));
            foreach (var line in lines.OrderBy(line => line, StringComparer.Ordinal)) Console.WriteLine(line);
        }
        else
        {
            var buckets = prs.GroupBy(Attention.BucketOf).ToDictionary(group => group.Key, group => group.Count());
            Console.WriteLine("buckets: " + string.Join(" ", RawValue.All<Bucket>().Where(buckets.ContainsKey)
                .Select(bucket => FormattableString.Invariant($"{bucket.Raw()}={buckets[bucket]}"))));
            var notify = result.Events.Count(e => !e.IsOwn);
            Print($"events (would notify = {notify}, own/silent = {result.Events.Count - notify}):");
            foreach (var e in result.Events)
            {
                var pr = state.Prs.Find(e.PrID);
                Print($"  [{(e.IsOwn ? "silent" : "notify")}] {e.Kind.Raw().PadRight(22)} {pr?.Repo ?? "?"}#{pr?.Number ?? 0}  {e.Actor}  {e.At.Iso()}  \"{e.Summary}\"");
            }
            if (s.Baseline) Console.WriteLine("first run with empty state: baseline, 0 notifications");
        }
        _ = store.Save();
        return 0;
    }

    private static void Print(FormattableString line) => Console.WriteLine(FormattableString.Invariant(line));

    private static int Fail(AccountStatus status, string token)
    {
        Console.WriteLine($"status: {StatusText(status, token)}");
        return status.Case switch
        {
            StatusCase.BadToken or StatusCase.MissingScope or StatusCase.MissingPermission or StatusCase.SsoRequired => 2,
            StatusCase.Offline => 3,
            _ => 1,
        };
    }

    private static string StatusText(AccountStatus status, string token) => status.Case switch
    {
        StatusCase.MissingScope or StatusCase.MissingPermission or StatusCase.Failed =>
            $"{status.Case.Raw()}({Quoted(status.Text.Replace(token, "[redacted]", StringComparison.Ordinal))})",
        StatusCase.RateLimited when status.ResetAt is { } reset =>
            $"rateLimited(resetAt: {reset.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss '+0000'", CultureInfo.InvariantCulture)})",
        _ => status.Case.Raw(),
    };

    // Swift prints the strings in an enum case with their debug escapes.
    private static string Quoted(string text)
    {
        var quoted = new StringBuilder().Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '\0': quoted.Append(@"\0"); break;
                case '\t': quoted.Append(@"\t"); break;
                case '\n': quoted.Append(@"\n"); break;
                case '\r': quoted.Append(@"\r"); break;
                case '\\':
                case '"': quoted.Append('\\').Append(c); break;
                case < ' ' or '\u007F':
                    quoted.Append(@"\u{").Append(((int)c).ToString("X2", CultureInfo.InvariantCulture)).Append('}');
                    break;
                default: quoted.Append(c); break;
            }
        }
        return quoted.Append('"').ToString();
    }

    internal sealed class ReadOnlyTransport(IHttp transport) : IHttp
    {
        // Recognize comments and quoted strings as tokens so their contents cannot be mistaken for operations.
        private static readonly Regex Tokens = new(
            """""
            #[^\r\n]*|"""(?:\\"""|(?!""")[\s\S])*"""|"(?:\\[^\r\n]|[^"\\\r\n])*"|[_A-Za-z][_0-9A-Za-z]*|[^\uFEFF \t\r\n,]
            """"", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        public Task<HttpReply> Send(HttpCall call)
        {
            if (!IsRead(call)) throw new InvalidOperationException("Smoke mode only sends read requests.");
            return transport.Send(call);
        }

        private static bool IsRead(HttpCall call)
        {
            var graphql = new Uri(GitHubServer.GraphQL);
            if (!Uri.TryCreate(call.Url, UriKind.Absolute, out var uri) || uri.Scheme != graphql.Scheme ||
                uri.Host != graphql.Host || uri.Port != graphql.Port || uri.UserInfo.Length != 0) return false;
            if (!Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/').Equals(graphql.AbsolutePath, StringComparison.OrdinalIgnoreCase))
                return call.Method == "GET" && call.Body is null;

            return call.Method == "POST" && call.Url == GitHubServer.GraphQL && call.Body is { } body &&
                ReadQuery(body) is { } query && QueriesOnly(query);
        }

        // Reject duplicate envelope keys before a server could read a different query from the one we checked.
        private static string? ReadQuery(byte[] body)
        {
            try
            {
                var reader = new Utf8JsonReader(body);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
                HashSet<string> keys = new(StringComparer.Ordinal);
                string? query = null;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var key = reader.GetString()!;
                    if (key is not ("query" or "variables" or "operationName") || !keys.Add(key) || !reader.Read()) return null;
                    if (key == "query")
                    {
                        if (reader.TokenType != JsonTokenType.String) return null;
                        query = reader.GetString();
                    }
                    else reader.Skip();
                }
                return reader.TokenType == JsonTokenType.EndObject && !reader.Read() ? query : null;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
        }

        private static bool QueriesOnly(string query)
        {
            // Inspect every definition: operationName can select a mutation after a query.
            var nextDefinition = true;
            var foundQuery = false;
            var braces = 0;
            var parentheses = 0;
            foreach (Match token in Tokens.Matches(query))
            {
                var word = token.Value;
                if (word[0] == '#') continue;
                if (nextDefinition)
                {
                    if (word is "query" or "{") foundQuery = true;
                    else if (word != "fragment") return false;
                    nextDefinition = false;
                }
                switch (word)
                {
                    case "(": parentheses++; break;
                    case ")": if (--parentheses < 0) return false; break;
                    case "{": braces++; break;
                    case "}":
                        if (--braces < 0) return false;
                        nextDefinition = braces == 0 && parentheses == 0;
                        break;
                }
            }
            return foundQuery && nextDefinition;
        }
    }
}

using System.Diagnostics;
using System.Globalization;

namespace PullPing;

internal static partial class AutomationCLI
{
    // A Ghostex coordinator stays open and handles many pull requests. Link the thread doing the work.
    internal static bool CoordinatorSelfLink(string id, IReadOnlyDictionary<string, string> env) =>
        env.GetValueOrDefault("GHOSTEX_COORDINATOR_ROLE") == "coordinator" && id == env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID");

    /// <summary>`pullping session …` but for `resume` and `prune`.</summary>
    /// <param name="args">After the command.</param>
    internal static CliResult SessionCommand(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now, Func<TrackedState> state)
    {
        ValueSet<string> options = command switch
        {
            "set" => ["pr", "session", "agent", "cwd", "by", "focus", "name"],
            "find" => ["pr", "days", "exclude", "by"],
            _ => ["pr"],
        };
        ValueSet<string> switches = command switch
        {
            "set" => ["quiet", "json"],
            "find" => ["link", "json"],
            "rm" => [],
            _ => ["json"],
        };
        var (values, flags, positional) = Parse(args, options, switches);
        NoArguments(positional);
        PRRef Required() => Ref(values.GetValueOrDefault("pr")) ?? throw new Usage("--pr is required");
        var json = flags.Contains("json");
        var home = Paths.Home(env);

        switch (command)
        {
            case "set":
            {
                var pr = Required();
                var id = values.GetValueOrDefault("session") ?? throw new Usage("--session is required");
                if (id.Length == 0) throw new Usage("--session is empty ($CLAUDE_CODE_SESSION_ID is set only inside Claude Code)");
                if (!LaunchPlanner.IsValidSessionID(id) || id == Automation.LinkedSession)
                    throw new Usage("--session may only contain letters, digits, '.', '_' and '-' (at most 128)");
                if (CoordinatorSelfLink(id, env))
                    throw new Failure("not linked: this is a Ghostex coordinator session; link the thread that works on the pull request instead");
                var agent = values.TryGetValue("agent", out var rawAgent) ? Choice<AgentKind>(rawAgent, "--agent") : AgentKind.Claude;
                var live = new Live(Live.DirectoryOf(env)).AgentHolding(id);
                var given = values.GetValueOrDefault("cwd");
                var found = given is null && agent == AgentKind.Claude ? ClaudeSessions.LaunchDirectory(id, env) : null;
                var cwd = DirectoryFor(given ?? found ?? (live is { Cwd.Length: > 0 } ? live.Cwd : null) ??
                    env.GetValueOrDefault("PWD") ?? Environment.CurrentDirectory, hook: true, env);
                var name = PromptTemplate.Clean(values.GetValueOrDefault("name") ?? live?.Name ?? "", 80);
                var focus = values.GetValueOrDefault("focus");
                var link = new SessionLink(pr, agent, id, cwd, now, "cli",
                    PromptTemplate.Clean(values.GetValueOrDefault("by") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "", 64))
                {
                    Name = name.Length == 0 ? null : name,
                    Focus = focus is null ? null : FocusChoice(focus, allowDefault: true),
                };
                link = store.Mutate(file =>
                {
                    file.SetLink(link);
                    var saved = file.Sessions[^1];
                    // An explicit default clears the focus that SetLink would keep.
                    if (focus == "default") file.Sessions = file.Sessions.SetItem(file.Sessions.Count - 1, saved = saved with { Focus = null });
                    return saved;
                });
                return CliResult.Done(flags.Contains("quiet") ? "" : json ? EncodeText(link.ToJson()) :
                    $"Linked {pr.InWords} → {agent.Raw()} {Text.Prefix(id, 8)}… in {cwd}.");
            }
            case "show":
            {
                var pr = Required();
                var link = store.Load().LinkFor(pr) ?? throw new Failure($"No session linked to {pr.InWords}");
                if (json) return CliResult.Done(EncodeText(link.ToJson()));
                var rows = new List<(string, string)>
                {
                    ("repo", link.Pr.Repo), ("number", LaunchPlanner.Number(link.Pr.Number)), ("agent", link.Agent.Raw()), ("session", link.SessionID),
                    ("cwd", link.Cwd), ("set", link.SetAt.Iso()), ("source", link.Source), ("by", link.By),
                    ("focus", link.Focus is { } focus ? FocusWord(focus) : "default"),
                };
                if (link.Name is { } name) rows.Add(("name", name));
                rows.Add(("state", DeliveryDesk.States([link], env, now, Processes.Current).Find(link.SessionID) ?? ""));
                return CliResult.Done(string.Join('\n', Table(rows)));
            }
            case "list":
            {
                var links = store.Load().Sessions.OrderByDescending(x => x.SetAt).ToValueList();
                if (json) return CliResult.Done(EncodeText(Json.Array(links.Select(x => x.ToJson()))));
                if (links.Count == 0) return CliResult.Done("No linked sessions.");
                var states = DeliveryDesk.States(links, env, now, Processes.Current);
                return CliResult.Done(string.Join('\n', links.Select(link =>
                {
                    var fields = new List<string>
                    {
                        link.Pr.InWords, link.Agent.Raw(), $"{Text.Prefix(link.SessionID, 8)}…", Tilde(link.Cwd, home), Stamp(link.SetAt), link.Source,
                        states.Find(link.SessionID) ?? "",
                    };
                    if (link.Name is { } name) fields.Add($"“{name}”");
                    if (link.Focus is { } focus) fields.Add($"focus {focus.Raw()}");
                    return string.Join("  ", fields);
                })));
            }
            case "rm":
            {
                var pr = Required();
                store.Mutate(file =>
                {
                    var links = file.Sessions.RemoveAll(x => x.Pr.Matches(pr));
                    if (links.Count == file.Sessions.Count) throw new Failure($"No session linked to {pr.InWords}");
                    file.Sessions = links;
                });
                return CliResult.Done($"Unlinked {pr.InWords}.");
            }
            case "find":
                return Find(Required(), values, flags.Contains("link"), json, store, env, now, state());
            case "--help" or "help":
                throw new HelpRequested();
            default:
                throw new Usage($"unknown session command {command}");
        }
    }

    private static CliResult Find(PRRef target, IReadOnlyDictionary<string, string> values, bool link, bool json, AutomationStore store,
        IReadOnlyDictionary<string, string> env, DateTimeOffset now, TrackedState state)
    {
        var days = 60;
        if (values.TryGetValue("days", out var raw))
            days = Text.Int(raw) is >= 1 and <= 365 and var n ? n : throw new Usage("--days must be 1 to 365");
        var tracked = Tracked(target, state);
        var pr = tracked?.Ref ?? target;
        var url = tracked?.Url ?? PageURL(values.GetValueOrDefault("pr") ?? "") ??
            new Url($"https://github.com/{pr.Repo}/{(pr.Discussion == true ? "discussions" : "pull")}/{LaunchPlanner.Number(pr.Number)}");
        var exclude = values.GetValueOrDefault("exclude") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID");
        var clock = Stopwatch.StartNew();
        var found = SessionFinder.Find(url, pr.Repo, pr.Number, tracked?.IsPullRequest == true ? tracked.HeadRef : null,
            env, exclude is { Length: > 0 } ? exclude : null, now, tracked?.CreatedAt, days);
        var seconds = clock.Elapsed.TotalSeconds;
        // A session that only mentioned the item can be shown, but needs an explicit link.
        var first = found.Candidates.FirstOrDefault();
        var best = first is { IsWeak: false } ? first : null;
        var made = link ? best?.Link(pr, now, PromptTemplate.Clean(values.GetValueOrDefault("by") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "", 64)) : null;
        if (made is not null) store.Mutate(file => file.SetLink(made));
        var status = first is null ? 1 : 0;
        if (json)
            return new(EncodeText(Json.Object(("candidates", Json.Array(found.Candidates.Select(x => x.ToJson()))),
                ("scanned", found.Scanned), ("truncated", found.Truncated), ("linked", made is not null))), "", status);
        var limit = found.Truncated ? ", stopped at the limit" : "";
        if (first is null) return new($"No earlier session found for {pr.InWords} (scanned {found.Scanned} transcripts{limit}).", "", status);

        var home = Paths.Home(env);
        var lines = new List<string>();
        foreach (var candidate in found.Candidates)
        {
            var notes = $"{candidate.Tier}, {Ago(now.Since(candidate.ModifiedAt))}" + (candidate.MayBeOpen ? ", may be open" : "");
            var title = candidate.Title.Length == 0 ? "" : $" \"{candidate.Title}\"";
            lines.Add($"Found {candidate.Agent.Raw()} {Text.Prefix(candidate.SessionID, 8)}… ({notes}){title} launched in {Tilde(candidate.LaunchDir, home)}, last in {Tilde(candidate.WorkDir, home)}");
            lines.Add($"  {candidate.Transcript}");
        }
        lines.Add(string.Create(CultureInfo.InvariantCulture, $"Scanned {found.Scanned} transcripts in {seconds:F1} s{limit}."));
        if (made is not null) lines.AddRange(["Linked.", $"Continue it: pullping session resume --pr {url.Text}"]);
        else if (link && best is not null) lines.Add("Not linked: its folders are gone.");
        else if (link) lines.Add($"Not linked: it only mentions the pull request. If it is the one: pullping session set --pr {url.Text} --session {first.SessionID} --agent {first.Agent.Raw()}");
        return new(string.Join('\n', lines), "", status);
    }

    internal static TrackedPR? Tracked(PRRef item, TrackedState state) => state.Prs.Values.OrderBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault(item.Matches);

    // Use the item's page, even if the link points at its files or a comment.
    private static Url? PageURL(string text)
    {
        if (Url.Parse(Text.TrimSpaces(text)) is not { Scheme: { } scheme, Host: { } host } url) return null;
        var parts = url.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 4 ? null : Url.Parse($"{scheme}://{host}/{string.Join('/', parts.Take(4))}");
    }

    internal static string Ago(double seconds)
    {
        var s = Math.Max(0, (long)seconds);
        return s < 60 ? $"{s} s ago" : s < 3600 ? $"{s / 60} min ago" : s < 86_400 ? $"{s / 3600} h ago" : $"{s / 86_400} d ago";
    }

    internal static string Tilde(string path, string home)
    {
        if (home.Length == 0 || !Paths.Inside(path, home)) return path;
        if (Paths.Same(path, home)) return "~";
        var prefix = home.TrimEnd('/', '\\').Length;
        return "~" + path[prefix..];
    }
}

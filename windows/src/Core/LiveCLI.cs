using System.Diagnostics;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>`pullping live …`: the agent's side of the live connection. The plugin runs `listen` and `hook`; agents and people run the rest.</summary>
internal static class LiveCLI
{
    internal static string Help => """
        Usage: pullping live status [--session <id>] [--json]
               pullping live show <event id> [--any]
               pullping live retry --pr <url | owner/repo#n>
               pullping live test [--session <id>] [--text <line>] [--prompt <text>]
               pullping live listen [--once] [--agent claude|codex|other] [--session <id>] [--cwd <dir>]
               pullping live hook session-start|stop|ask-open|ask-closed|session-end

        The live connection: PullPing hands an event to an agent session that is open, without typing into its terminal.
        The PullPing plugin for Claude Code runs listen and hook by itself.

        status: this session (or --session): connected; open, no live connection; or not running. Also its linked pull
        requests and the events that wait for it.
        show: the instructions of an event this session was told about, and marks it as read. --any: from anywhere, and
        nothing is marked.
        retry: tries an event again that could not be delivered to the linked session. Prints delivered, resumed, or
        unreachable: <reason> (exit status 3).
        test: sends a test event to this session (or --session) and waits up to 5 seconds. Prints delivered, or why not
        (exit status 3; a session that is open without a listener gets it at the end of its next turn). {id} in --text becomes
        the event's id; without it, a --prompt adds the `pullping live show` command to the line.
        listen: prints one line per event until the agent ends. Without the plugin, run it as a background command;
        --once ends after the first event, for an agent that is told when a background command ends.
        hook: for the plugin's hooks: reads the hook's JSON on standard input and always exits 0.
        """.ReplaceLineEndings("\n");

    private const string BadSession = "--session may only contain letters, digits, '.', '_' and '-' (at most 128)";

    /// <summary>The session asked about, and the process that holds it.</summary>
    private sealed record Session(string Id, LiveAgent? Agent, bool IsSelf);

    /// <param name="args">Without `live`. `listen` is <see cref="Listen"/> (it runs until the agent ends).</param>
    /// <param name="callers">This process's parents; null = asked.</param>
    /// <param name="wait">Seconds.</param>
    internal static CliResult Run(IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now, IProcesses? processes = null,
        IReadOnlyList<LiveProcess>? callers = null, double wait = 5)
    {
        processes ??= Processes.Current;
        var rest = args.Skip(1).ToValueList();
        if (args.FirstOrDefault() == "hook") return CliResult.Done(HookCommand(rest, env, processes));
        var live = new Live(Live.DirectoryOf(env), processes);
        var caller = (callers ?? LiveProcess.Parents(8, processes)).Select(x => live.Registered(x.Pid)).FirstOrDefault(x => x is not null);

        Session Find(string? given)
        {
            if (given is null && caller is not null) return new(caller.Conversation, caller, true);
            var id = given ?? SessionID(env) ?? throw new AutomationCLI.Usage("not inside an agent session; use --session <id>");
            if (!LaunchPlanner.IsValidSessionID(id)) throw new AutomationCLI.Usage(BadSession);
            return new(id, live.AgentHolding(id), id == SessionID(env));
        }
        string StateOf(Session session) => session.Agent is { } agent ? live.Connected(agent) ? "connected" : "open, no live connection"
            : session.IsSelf || ClaudeSessions.RunningNow(session.Id, env, processes).Count > 0 ? "open, no live connection" : "not running";

        switch (args.FirstOrDefault() ?? "--help")
        {
            case "status":
            {
                var (values, flags, positional) = AutomationCLI.Parse(rest, Set("session"), Set("json"));
                AutomationCLI.NoArguments(positional);
                var session = Find(values.GetValueOrDefault("session"));
                var pulls = store.Load().Sessions.Where(x => x.SessionID == session.Id).Select(x => x.Pr.InWords).ToValueList();
                var waiting = session.Agent is { } holder ? live.Inbox(holder.Pid).Where(x => x.Conversation == session.Id).ToValueList() : [];
                return CliResult.Done(flags.Contains("json") ? AutomationCLI.EncodeText(StatusJson(session, StateOf(session), pulls, waiting)) : StatusText(session, StateOf(session), pulls, waiting));
            }
            case "show":
            {
                var (_, flags, positional) = AutomationCLI.Parse(rest, Set(), Set("any"));
                if (positional.Count != 1) throw new AutomationCLI.Usage("show takes one event id");
                return CliResult.Done(Show(live, positional[0], flags.Contains("any"), caller));
            }
            case "test":
            {
                var (values, _, positional) = AutomationCLI.Parse(rest, Set("session", "text", "prompt"), Set());
                AutomationCLI.NoArguments(positional);
                var (session, prompt) = (Find(values.GetValueOrDefault("session")), values.GetValueOrDefault("prompt") ?? "");
                if (session.Agent is not { } agent)
                    return new(StateOf(session) == "not running" ? "not delivered: the session is not running"
                        : "not delivered: the session is open, but the PullPing plugin is not loaded in it and no listener runs", "", 3);
                var id = "pp-" + Guid.NewGuid().ToString("N")[..12];
                var text = values.GetValueOrDefault("text") ?? "PullPing (test): a test event, nothing to do on any pull request.";
                var line = text.Replace("{id}", id, StringComparison.Ordinal)
                    + (prompt.Length == 0 || text.Contains("{id}", StringComparison.Ordinal) ? "" : $" Run `pullping live show {id}` now and follow what it prints.");
                live.Push(new LiveEvent(id, agent.Conversation, "test", line, prompt, now), agent);
                var clock = Stopwatch.StartNew();
                while (live.State(id, agent.Pid) is EventState.Inbox)
                {
                    if (clock.Elapsed.TotalSeconds >= wait)
                        return new($"not delivered yet: {(live.Connected(agent) ? "the listener did not take it" : "the session has no live connection; it gets the event at the end of its next turn")}", "", 3);
                    Thread.Sleep(50);
                }
                return CliResult.Done("delivered");
            }
            case "--help" or "help": throw new AutomationCLI.HelpRequested();
            case var other: throw new AutomationCLI.Usage($"unknown live command {other}");
        }
    }

    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.Ordinal);

    /// <summary>
    /// Reading the instructions and marking them as read is one step under the lock, after the look whether another session took over: so of two sessions one
    /// gets them. The window that is left: a program that dies after the mark is written and before its output reached the agent. PullPing counts the event as
    /// read then; the agent, which got no answer, runs the command again and gets the text with the "fetched already" line.
    /// </summary>
    private static string Show(Live live, string id, bool any, LiveAgent? caller)
    {
        if (any) return Answer();  // nothing is marked, so it needs no right to write
        try { return live.Locked(Answer); }
        // Without the receipt PullPing would tell the session again: better no instructions than the same event twice.
        catch (Exception e) when (Live.IsFileTrouble(e)) { throw new AutomationCLI.Failure($"can't write the read receipt in {live.Folder}; run this command again outside the sandbox"); }

        string Answer()
        {
            if (live.IsRetired(id)) return "PullPing: another session handles this event now. Do nothing for it.";
            if (live.Taken(id) is not { } taken) throw new AutomationCLI.Failure($"no delivered event {PromptTemplate.Clean(id, 40)}");
            if (any) return taken.Event.Prompt;
            if (caller is null || !taken.Went(caller)) throw new AutomationCLI.Failure($"event {taken.Event.Id} was not delivered to this session (--any shows it anyway)");
            if (live.ReadAt(id) is { } at)
                return $"PullPing: this session fetched this event at {at.ToLocalTime():t} already; it is the same one, not a new one.\n\n" + taken.Event.Prompt;
            live.MarkRead(id);
            return taken.Event.Prompt;
        }
    }

    /// <summary>`live retry` (args after it): the oldest event of this pull request that still waits.</summary>
    internal static PendingDelivery Waiting(IReadOnlyList<string> args, AutomationStore store)
    {
        var (values, _, positional) = AutomationCLI.Parse(args, Set("pr"), Set());
        AutomationCLI.NoArguments(positional);
        var pr = AutomationCLI.Ref(values.GetValueOrDefault("pr")) ?? throw new AutomationCLI.Usage("--pr is required");
        var all = store.Load().Deliveries.Where(x => x.Ref.Matches(pr)).ToValueList();
        if (store.Failure is { } failure) throw new AutomationCLI.Failure(failure);
        return all.FirstOrDefault(x => x.TookOverAt is not null) ?? all.FirstOrDefault() ?? throw new AutomationCLI.Failure($"no event waits for {pr.InWords}");
    }

    private static JsonObject StatusJson(Session session, string state, ValueList<string> pulls, ValueList<LiveEvent> waiting) => Json.Object(("session", session.Id), ("state", state),
        ("name", session.Agent?.Name), ("agent", session.Agent?.Agent), ("pid", session.Agent?.Pid), ("cwd", session.Agent?.Cwd), ("pluginVersion", session.Agent?.PluginVersion),
        ("pullRequests", Json.Array(pulls)), ("waiting", Json.Array(waiting.Select(x => (JsonNode?)Json.Object(("id", x.Id), ("line", x.Line))))));

    private static string StatusText(Session session, string state, ValueList<string> pulls, ValueList<LiveEvent> waiting)
    {
        var agent = session.Agent;
        List<(string Name, string Value)> rows = [("session", session.Id), ("state", state)];
        foreach (var (name, value) in new[] { ("name", agent?.Name), ("process", agent is null ? null : FormattableString.Invariant($"{agent.Agent} {agent.Pid}")), ("folder", agent?.Cwd) })
            if (!string.IsNullOrEmpty(value)) rows.Add((name, value));
        rows.Add(("plugin", agent?.PluginVersion ?? "not loaded"));
        rows.Add(("pull requests", pulls.Count == 0 ? "none linked" : string.Join(", ", pulls)));
        rows.Add(("waiting events", waiting.Count == 0 ? "none" : FormattableString.Invariant($"{waiting.Count}")));
        rows.AddRange(waiting.Select(x => ("", $"{x.Id}  {x.Line}")));
        return string.Join("\n", rows.Select(x => x.Name.PadRight(16) + x.Value));
    }

    /// <summary>The session id the agent gives its shells; an agent started from another one's shell inherits the other's too.</summary>
    private static string? SessionID(IReadOnlyDictionary<string, string> env, string agent = "") => agent == "codex"
        ? Paths.Variable(env, "CODEX_THREAD_ID") ?? Paths.Variable(env, "CLAUDE_CODE_SESSION_ID")
        : Paths.Variable(env, "CLAUDE_CODE_SESSION_ID") ?? Paths.Variable(env, "CODEX_THREAD_ID");

    /// <param name="own">Run by the plugin. Claude Code names the plugin's folder to its hooks, not to its monitor; the program itself is in the plugin's `bin`.</param>
    private static string? PluginVersion(IReadOnlyDictionary<string, string> env, bool own)
    {
        var root = Paths.Variable(env, "CLAUDE_PLUGIN_ROOT") ?? (own ? Path.GetDirectoryName(Path.GetDirectoryName(Environment.ProcessPath)) : null);
        return root is null ? null : Name(Path.Combine(Paths.FromGitBash(root), ".claude-plugin", "plugin.json"), "version");
    }

    /// <summary>A text at a key of a small JSON file; null when there is none.</summary>
    private static string? Name(string file, string key)
    {
        try { return Files.Read(file) is { } data ? Json.AsText(Json.TryParse(data).At(key)) : null; }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return null; }
    }

    private static string ConfigFolder(IReadOnlyDictionary<string, string> env) => Paths.Variable(env, "CLAUDE_CONFIG_DIR") ?? Path.Combine(Paths.Home(env), ".claude");

    /// <summary>The hook's title, else Claude Code's own session file, else a title near the end of the transcript (never read whole).</summary>
    private static string? Title(string? given, int pid, string config, string? transcript)
    {
        string? Tail()
        {
            const int most = 256 * 1024;
            if (transcript is null) return null;
            try
            {
                using var file = Files.Open(transcript);
                file.Seek(Math.Max(0, file.Length - most), SeekOrigin.Begin);
                var data = new byte[most];
                var end = data.AsSpan(0, file.ReadAtLeast(data, most, throwOnEndOfStream: false));
                return SessionFinder.JsonString(end, "\"customTitle\":\"", last: true) ?? SessionFinder.JsonString(end, "\"aiTitle\":\"", last: true);
            }
            catch (Exception e) when (Live.IsFileTrouble(e) || e is ArgumentException or NotSupportedException) { return null; }
        }
        var entry = () => Name(Path.Combine(config, "sessions", FormattableString.Invariant($"{pid}.json")), "name");
        foreach (var one in new[] { () => given, entry, Tail })
            if (one() is { } name && PromptTemplate.Clean(name, 80) is { Length: > 0 } clean) return clean;
        return null;
    }

    // Hooks

    /// <summary>All of a hook, its program's start included.</summary>
    private static readonly TimeSpan HookLimit = TimeSpan.FromSeconds(1.9);
    /// <summary>What a hook keeps for its work and its answer after the longest wait for the lock.</summary>
    private static readonly TimeSpan HookReserve = TimeSpan.FromSeconds(0.7);

    /// <summary>The real command: also a standard input that never ends costs no more than the limit.</summary>
    private static string HookCommand(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, IProcesses processes)
    {
        Files.Patience = TimeSpan.FromMilliseconds(300);  // this program is one hook
        var spent = processes.Read(processes.Self) is { } me ? DateTimeOffset.UtcNow - me.StartedAt : TimeSpan.Zero;
        var limit = TimeSpan.FromSeconds(Math.Clamp((HookLimit - spent).TotalSeconds, 0.2, HookLimit.TotalSeconds));
        return Within(limit, late =>
        {
            using var payload = new MemoryStream();
            Console.OpenStandardInput().CopyTo(payload);
            return Answer(args.FirstOrDefault() ?? "", payload.ToArray(), env, LiveProcess.AgentAbove(processes), Paths.Data(env, "PULLPING_AUTOMATIONS", "automations.json"),
                DateTimeOffset.UtcNow, processes, limit - HookReserve, late);
        });
    }

    /// <summary>
    /// What the hook prints: "" or one line of JSON. Every hook but session-end registers the session: the plugin may be loaded into one that is already
    /// running. Never in the way of the session: it ends within 2 seconds, whatever holds a lock, and never throws.
    /// </summary>
    internal static string Hook(string name, byte[] payload, IReadOnlyDictionary<string, string> env, LiveProcess? agent, string? automations, DateTimeOffset now, IProcesses? processes = null) =>
        Within(HookLimit, late => Answer(name, payload, env, agent, automations, now, processes ?? Processes.Current, HookLimit - HookReserve, late));

    /// <summary>`work` on a thread of its own, which the program does not wait for. It is told when it is too late to begin handing over events: nobody would print them.</summary>
    private static string Within(TimeSpan limit, Func<Func<bool>, string> work)
    {
        var (clock, answer) = (Stopwatch.StartNew(), "");
        var thread = new Thread(() =>
        {
            try { answer = work(() => clock.Elapsed > limit - HookReserve / 2); }
            catch (Exception) { answer = ""; }  // a hook that fails must not fail the session
        }) { IsBackground = true };
        thread.Start();
        return thread.Join(limit) ? answer : "";
    }

    private static string Answer(string name, byte[] payload, IReadOnlyDictionary<string, string> env, LiveProcess? process, string? automations, DateTimeOffset now, IProcesses processes,
        TimeSpan lockWait, Func<bool> late)
    {
        if (name is not ("session-start" or "stop" or "ask-open" or "ask-closed" or "session-end") || process is null) return "";
        var input = Json.Object(Json.Parse(payload));
        var (conversation, cwd, transcript, title) = (input.Need("session_id", Json.Text), input.Read("cwd", Json.Text), input.Read("transcript_path", Json.Text), input.Read("session_title", Json.Text));
        if (!LaunchPlanner.IsValidSessionID(conversation)) return "";
        var live = new Live(Live.DirectoryOf(env), processes, lockWait > TimeSpan.Zero ? lockWait : TimeSpan.Zero);
        var old = live.Registered(process.Pid);
        var same = old?.Conversation == conversation;
        if (name == "session-end")
        {
            // `/clear` ends the old conversation and starts the next one in the same process, in either order.
            if (same) Files.Delete(live.AgentFile(process.Pid));
            return "";
        }
        var config = ConfigFolder(env);
        transcript ??= same ? old?.Transcript : null;
        var agent = new LiveAgent("claude", process.Pid, process.Started, conversation,
            // The launch folder, for a resume: the hook's own `cwd` follows the agent's `cd`.
            old?.Cwd ?? Paths.FromGitBash(Paths.Variable(env, "CLAUDE_PROJECT_DIR") ?? cwd ?? ""), now,
            Title(title, process.Pid, config, transcript) ?? (same ? old?.Name : null) ?? "", config, transcript, name == "ask-open", PluginVersion(env, own: true) ?? old?.PluginVersion);
        // Known first, and without waiting for the lock: then `Take` finds the conversation it hands the events to.
        var registered = Register(live, agent);
        var lines = name switch
        {
            "stop" => Pending(live, agent, "stop", 10, now, late),
            "ask-open" => Pending(live, agent, "ask", 0, now, late),
            _ => [],
        };
        if (lines.Count > 0 && agent.Asking) Register(live, agent with { Asking = false });
        switch (name)
        {
            case "stop" when lines.Count > 0: return Line(Json.Object(("decision", "block"), ("reason", string.Join("\n", lines))));
            case "ask-open" when lines.Count > 0:
                return Line(Json.Object(("hookSpecificOutput", Json.Object(("hookEventName", "PreToolUse"), ("permissionDecision", "deny"),
                    ("permissionDecisionReason", string.Join("\n", lines.Add("Handle this first. Ask your question afterwards if it still applies.")))))));
            case "session-start" when registered && Context(live, agent, automations) is { } context:
                return Line(Json.Object(("hookSpecificOutput", Json.Object(("hookEventName", "SessionStart"), ("additionalContext", context)))));
            default: return "";
        }
    }

    private static bool Register(Live live, LiveAgent agent)
    {
        try { live.Register(agent); return true; } catch (Exception e) when (Live.IsFileTrouble(e)) { return false; }
    }

    /// <summary>
    /// The lines of what waits in the inbox, and of what was shown `settled` seconds ago or more but never fetched (once per event;
    /// a line the listener printed a moment ago is still on its way to the agent). All of it is one change: a hook that gets no lock hands over nothing.
    /// </summary>
    private static ValueList<string> Pending(Live live, LiveAgent agent, string by, double settled, DateTimeOffset now, Func<bool> late) => live.Locked(() =>
    {
        var lines = new List<string>();
        foreach (var one in live.Unread(agent).Where(x => now.Since(x.At) >= settled))
            if (!late() && live.ClaimRepeat(one.Event.Id) is { } again) lines.Add(OneLine(again.Event.Line));
        foreach (var one in live.Inbox(agent.Pid).Where(x => x.Conversation == agent.Conversation))
        {
            if (late() || live.Take(one, by, agent, now) is not { } taken) continue;
            lines.Add(OneLine(taken.Event.Line));
            if (taken.Event.Prompt.Length > 0) continue;
            try { live.MarkRead(one.Id); } catch (Exception e) when (Live.IsFileTrouble(e)) { }
        }
        return lines.ToValueList();
    }, []);

    /// <summary>What a starting session is told. The links are read without the store's lock: the app may hold it, and saves are atomic.</summary>
    private static string? Context(Live live, LiveAgent agent, string? automations)
    {
        if (live.Agents().FirstOrDefault(x => x.Conversation == agent.Conversation && x.Pid != agent.Pid) is { } other)
            return FormattableString.Invariant($"PullPing: this conversation is already open in another window (process {other.Pid}, folder {OneLine(other.Cwd)}). Two copies overwrite each other's history. ")
                + "Tell the user and do not continue here unless they say so.";
        AutomationFile file;
        try
        {
            if (automations is null || Files.Read(automations) is not { } data) return null;
            file = AutomationStore.Decode(data);
        }
        catch (Exception e) when (Live.IsFileTrouble(e) || e is DecodeException) { return null; }
        var linked = file.Sessions.Where(x => x.SessionID == agent.Conversation).Select(x => x.Pr.InWords).ToValueList();
        if (linked.Count == 0) return null;
        return $"PullPing: this session is linked to {string.Join(", ", linked)}.\n"
            + "New activity there reaches you by itself, as one line that starts with \"PullPing\"; run the `pullping live show <event id>` it names and follow what that prints.\n"
            + "Check the connection with `pullping live status`; do not poll GitHub for these pull requests.";
    }

    private static string Line(JsonObject answer) => Json.Write(answer, JsonStyle.Value);

    /// <summary>One event is one line, whatever a login or a rule name holds.</summary>
    internal static string OneLine(string text) => PromptTemplate.Clean(string.Join(" ", Text.Lines(text)), int.MaxValue);

    // Listen

    /// <summary>Runs until the agent ends; its standard output is the agent's.</summary>
    /// <param name="args">Without `live listen`.</param>
    internal static CliResult Listen(IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, IProcesses? processes = null)
    {
        processes ??= Processes.Current;
        try
        {
            var (values, flags, positional) = AutomationCLI.Parse(args, Set("agent", "session", "cwd"), Set("once"));
            AutomationCLI.NoArguments(positional);
            var (named, session) = (values.GetValueOrDefault("agent"), values.GetValueOrDefault("session"));
            if (named is not (null or "claude" or "codex" or "other")) throw new AutomationCLI.Usage("--agent must be claude, codex or other");
            var agent = LiveProcess.AgentAbove(processes) ?? throw new AutomationCLI.Failure("no agent runs this command");
            var live = new Live(Live.DirectoryOf(env), processes);
            var old = live.Registered(agent.Pid);
            // An agent that `node` runs is named in its arguments.
            var program = $"{agent.Path} {(agent.IsNode ? string.Join(" ", processes.Arguments(agent.Pid)) : "")}".ToLowerInvariant();
            var kind = named ?? old?.Agent ?? new[] { "codex", "claude" }.FirstOrDefault(x => program.Contains(x, StringComparison.Ordinal))
                ?? (env.ContainsKey("CODEX_THREAD_ID") ? "codex" : env.ContainsKey("CLAUDE_CODE_SESSION_ID") ? "claude" : "other");
            // How the plugin's monitor runs it. Only then is the program's own folder the plugin of this session: the `pullping` on PATH is in one too.
            var plain = named is null && session is null && !flags.Contains("once");
            LiveAgent? own = null;
            if ((session ?? SessionID(env, kind)) is { } id)
            {
                if (!LaunchPlanner.IsValidSessionID(id)) throw new AutomationCLI.Usage(BadSession);
                var config = kind == "claude" ? ConfigFolder(env) : null;
                own = new LiveAgent(kind, agent.Pid, agent.Started, id,
                    values.TryGetValue("cwd", out var cwd) ? AutomationCLI.PathOf(cwd, env)
                        : old?.Cwd ?? (kind == "claude" ? ClaudeSessions.LaunchDirectory(id, env) : null) ?? AutomationCLI.PathOf(".", env),
                    DateTimeOffset.UtcNow, config is null ? "" : Title(null, agent.Pid, config, null) ?? "", config, PluginVersion: PluginVersion(env, own: plain && kind == "claude"));
            }
            // The plugin's hooks register the session (`PluginVersion`), and the id in this environment may be the one from before a
            // `/clear`. Run by an agent without them, or with a session named, this command keeps the registration right.
            var hooked = old is not null ? old.PluginVersion is not null : named is null && !flags.Contains("once");
            if (own is not null && own.Conversation != old?.Conversation && (session is not null || !hooked)) live.Register(own);
            // Nothing to catch at the end: Windows gives no notice, and a name whose process is gone counts for nobody.
            if (new LiveListener(agent, live, ListenerOutput.WriteLine, flags.Contains("once"), fallback: own).Run() is { } problem) throw new AutomationCLI.Failure(problem);
            return CliResult.Done("");
        }
        catch (Exception e) { return AutomationCLI.Outcome(e, "live"); }
    }
}

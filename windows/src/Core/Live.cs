using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>One running agent process, `agents/&lt;pid&gt;.json` in the live folder. Dates here: seconds since 1970 with a fraction.</summary>
/// <param name="Started">The process start time (seconds since 1970): a reused pid has another one.</param>
/// <param name="Conversation">The session id it holds now.</param>
internal sealed record LiveAgent(string Agent, int Pid, double Started, string Conversation, string Cwd, DateTimeOffset UpdatedAt, string Name = "", string? ConfigDir = null,
    string? Transcript = null, bool Asking = false, string? PluginVersion = null)
{
    internal static LiveAgent FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("agent", Json.Text), o.Need("pid", Json.Int), o.Need("started", Json.Double), o.Need("conversation", Json.Text), o.Need("cwd", Json.Text), o.Need("updatedAt", Json.Date1970),
            o.Need("name", Json.Text), o.Read("configDir", Json.Text), o.Read("transcript", Json.Text), o.Need("asking", Json.Flag), o.Read("pluginVersion", Json.Text));
    }
    internal JsonObject ToJson() => Json.Object(("agent", Agent), ("pid", Pid), ("started", Started), ("conversation", Conversation), ("name", Name), ("cwd", Cwd), ("configDir", ConfigDir),
        ("transcript", Transcript), ("asking", Asking), ("pluginVersion", PluginVersion), ("updatedAt", UpdatedAt.Unix()));
}

/// <summary>One event for one conversation, `inbox/&lt;pid&gt;/&lt;id&gt;.json`. `Line` is all the listener prints; `Prompt` is what `pullping live show` prints.</summary>
/// <param name="Prompt">"" for a line that needs no instructions (the heads-up): it counts as read when it is delivered.</param>
internal sealed record LiveEvent(string Id, string Conversation, string Pr, string Line, string Prompt, DateTimeOffset CreatedAt, bool Again = false)
{
    internal static LiveEvent FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("id", Json.Text), o.Need("conversation", Json.Text), o.Need("pr", Json.Text), o.Need("line", Json.Text), o.Need("prompt", Json.Text), o.Need("createdAt", Json.Date1970), o.Need("again", Json.Flag));
    }
    internal JsonObject ToJson() => Json.Object(("id", Id), ("conversation", Conversation), ("pr", Pr), ("line", Line), ("prompt", Prompt), ("createdAt", CreatedAt.Unix()), ("again", Again));
}

/// <summary>
/// `taken/&lt;id&gt;.json`: the event plus who delivered it (`By`: "listener", "stop" or "ask"), when and to which agent process.
/// `Event.Again`: its one repeat is used up.
/// </summary>
internal sealed record TakenEvent(LiveEvent Event, string By, DateTimeOffset At, int AgentPid, double AgentStarted)
{
    internal TakenEvent(LiveEvent e, string by, DateTimeOffset at, LiveAgent agent) : this(e, by, at, agent.Pid, agent.Started) { }

    /// <summary>Delivered to this process, which still holds the conversation.</summary>
    internal bool Went(LiveAgent to) => AgentPid == to.Pid && Math.Abs(AgentStarted - to.Started) < 0.001 && Event.Conversation == to.Conversation;

    /// <summary>One flat object. A file moved but not completed yet (or never: a crash) has only the event.</summary>
    internal static TakenEvent FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        var e = LiveEvent.FromJson(node);
        return new(e, o.Read("by", Json.Text) ?? "", o.Read("at", Json.Date1970) ?? e.CreatedAt, o.Read("agentPid", Json.Int) ?? 0, o.Read("agentStarted", Json.Double) ?? 0);
    }
    internal JsonObject ToJson()
    {
        var o = Event.ToJson();
        (o["by"], o["at"], o["agentPid"], o["agentStarted"]) = (By, At.Unix(), AgentPid, AgentStarted);
        return o;
    }
}

internal abstract record EventState
{
    internal sealed record Inbox : EventState;
    internal sealed record Taken(string By, DateTimeOffset At) : EventState;
    internal sealed record Read : EventState;
    internal sealed record Withdrawn : EventState;
    internal sealed record Unknown : EventState;
}

/// <summary>
/// A running process as the live folder names it: `{"pid":…,"started":…}` is what the listener's info file holds. The facts come from `IProcesses`
/// (`ProcessFacts`); start times are compared to 0.001 s.
/// </summary>
/// <param name="Path">The program's path, or its bare name when the path is not available. Not stored, like `Parent`.</param>
internal sealed record LiveProcess(int Pid, double Started, int Parent = 0, string Path = "")
{
    internal static LiveProcess? Of(int pid, IProcesses processes) => processes.Read(pid) is { } x ? new(x.Pid, x.StartedAt.Unix(), x.Parent, x.Path) : null;
    /// <summary>The process with this pid is still the one that started then (float noise aside).</summary>
    internal static bool IsAlive(int pid, double started, IProcesses processes) => Of(pid, processes) is { } now && Math.Abs(now.Started - started) < 0.001;

    internal static LiveProcess FromJson(JsonNode? node) => new(Json.Object(node).Need("pid", Json.Int), Json.Object(node).Need("started", Json.Double));
    internal JsonObject ToJson() => Json.Object(("pid", Pid), ("started", Started));

    /// <summary>The program's name in small letters, without folder, `.exe` and the `-` of a login shell.</summary>
    private string Name
    {
        get
        {
            var name = (Paths.Parts(Path).LastOrDefault() ?? "").ToLowerInvariant().TrimStart('-');
            return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
        }
    }

    /// <summary>Shells and the small programs that run another one: never the agent itself.</summary>
    internal bool IsShell => Name is "sh" or "bash" or "zsh" or "dash" or "fish" or "ksh" or "tcsh" or "csh" or "nu" or "env" or "timeout" or "gtimeout" or "nohup" or "nice"
        or "cmd" or "powershell" or "pwsh" or "conhost" or "openconsole";

    internal bool IsNode => Name == "node";

    /// <summary>`node` runs an agent only when an agent's own script is among its arguments: else it is one of the small programs too.</summary>
    internal static bool IsAgentScript(IReadOnlyList<string> arguments) => arguments.Any(x => x.Replace('\\', '/') is var path &&
        (path.Contains("/@anthropic-ai/claude-code/", StringComparison.OrdinalIgnoreCase) || path.Contains("/@openai/codex/", StringComparison.OrdinalIgnoreCase)));

    /// <summary>This process's parents (or those of `of`), nearest first. A parent that started after its child is a reused number: the chain ends there.</summary>
    internal static ValueList<LiveProcess> Parents(int limit, IProcesses processes, int? of = null)
    {
        var found = new List<LiveProcess>();
        for (var child = Of(of ?? processes.Self, processes); found.Count < limit && child is { Parent: > 1 } && Of(child.Parent, processes) is { } one && one.Started <= child.Started; child = one)
            found.Add(one);
        return found.ToValueList();
    }

    /// <summary>
    /// The agent that runs this command: the nearest parent that is not a shell. Never "the first registered one": an agent
    /// started inside another agent's shell would write over the outer one's file. (Swift's `agent()`, which looks at 6 parents: Git Bash alone puts three between.)
    /// </summary>
    internal static LiveProcess? AgentAbove(IProcesses processes) =>
        Parents(8, processes).FirstOrDefault(x => !x.IsShell && (!x.IsNode || IsAgentScript(processes.Arguments(x.Pid))));
}

/// <summary>
/// The live folder: which agent processes run, and the events that wait for them. Files only, no server. Different from the Mac: every change of an event's
/// place (take, put back, withdraw, repeat, read, retire, push) happens under one lock, `live.lock`, and is decided by which files exist; the lock the
/// listener holds (`agents/&lt;pid&gt;.lock`) and the file others read (`agents/&lt;pid&gt;.listener.json`) are two files.
/// A lock or a file that somebody holds is tried again for a bounded time. Then nothing has changed, and the answer is the one for "no" (null, false);
/// only `Push` and `MarkRead` throw. Whoever has to know why asks `State`: an event nobody could move is still `Inbox`.
/// </summary>
/// <param name="Folder">See <see cref="DirectoryOf"/>.</param>
internal sealed partial class Live(string folder, IProcesses? processes = null, TimeSpan? lockWait = null)
{
    internal sealed class AlreadyDelivered() : Exception("this event was delivered already");
    /// <summary>Seconds.</summary>
    internal const double MaxAge = 7 * 86_400;

    internal string Folder { get; } = folder;
    internal IProcesses Processes { get; } = processes ?? PullPing.Processes.Current;
    /// <summary>How long a change waits for `live.lock`. A hook has 2 seconds in all.</summary>
    internal TimeSpan LockWait { get; } = lockWait ?? TimeSpan.FromSeconds(5);

    /// <summary>`$PULLPING_LIVE_DIR`, else `live` beside `$PULLPING_AUTOMATIONS`, else `live` in the data folder.</summary>
    internal static string DirectoryOf(IReadOnlyDictionary<string, string> env) => Paths.Variable(env, "PULLPING_LIVE_DIR") is not null ? Paths.Data(env, "PULLPING_LIVE_DIR")
        : Path.Combine(Path.GetDirectoryName(Paths.Data(env, "PULLPING_AUTOMATIONS", "automations.json"))!, "live");

    internal static byte[] Encode(JsonObject one) => Json.Bytes(one, JsonStyle.Live);

    // The lock

    private readonly Lock gate = new();
    private bool held;

    /// <summary>One change under `live.lock`. A change inside a change belongs to it. Throws `TimeoutException` when others hold the lock for too long.</summary>
    internal T Locked<T>(Func<T> change)
    {
        if (!gate.TryEnter(LockWait)) throw new TimeoutException("live.lock is held by another thread");
        try
        {
            if (held) return change();
            using var file = Files.Lock(LockFile, LockWait);
            held = true;
            try { return change(); } finally { held = false; }
        }
        finally { gate.Exit(); }
    }

    /// <summary>The same with an answer for a lock or a file that stays held, or a folder that cannot be written.</summary>
    internal T Locked<T>(Func<T> change, T otherwise)
    {
        try { return Locked(change); } catch (Exception e) when (IsFileTrouble(e)) { return otherwise; }
    }

    internal static bool IsFileTrouble(Exception e) => e is IOException or UnauthorizedAccessException or TimeoutException;

    // Agents

    /// <summary>Live processes only, oldest first; removes the files of dead ones.</summary>
    internal ValueList<LiveAgent> Agents()
    {
        var found = new List<LiveAgent>();
        foreach (var pid in Pids(Path.Combine(Folder, "agents"), ".json"))
        {
            if (Read(AgentFile(pid), LiveAgent.FromJson) is not { } agent || agent.Pid != pid) continue;
            if (LiveProcess.IsAlive(pid, agent.Started, Processes)) found.Add(agent);
            else Files.Delete(AgentFile(pid));
        }
        return found.OrderBy(x => x.Started).ToValueList();
    }

    /// <summary>The oldest live process that holds this conversation. (Swift's `agent(holding:in:)`.)</summary>
    internal LiveAgent? AgentHolding(string conversation) => Agents().FirstOrDefault(x => x.Conversation == conversation);

    /// <summary>The listener named in `agents/&lt;pid&gt;.listener.json` is alive.</summary>
    internal bool Connected(LiveAgent agent) => Listener(agent.Pid) is { } one && LiveProcess.IsAlive(one.Pid, one.Started, Processes);

    /// <summary>Who listens for this agent, as written: it may be gone.</summary>
    internal LiveProcess? Listener(int pid) => Read(ListenerFile(pid), LiveProcess.FromJson);

    /// <summary>A session registered or ended here in the last 7 days: the plugin (or a listener) is in use.</summary>
    internal bool Seen(DateTimeOffset now) => Changed(Path.Combine(Folder, "agents")) is { } at && now.Since(at) < MaxAge;

    /// <summary>What is registered for this process now; null when nothing is, or when the file is of an earlier process with this pid.</summary>
    internal LiveAgent? Registered(int pid) =>
        Read(AgentFile(pid), LiveAgent.FromJson) is { } agent && agent.Pid == pid && LiveProcess.IsAlive(pid, agent.Started, Processes) ? agent : null;

    /// <summary>Without the lock: it moves no event, and a session must become known also while the lock is busy.</summary>
    internal void Register(LiveAgent agent) => Files.Write(AgentFile(agent.Pid), Encode(agent.ToJson()));

    // Events

    internal static bool IsValidID(string id) => IDForm().IsMatch(id);
    [GeneratedRegex(@"\App-[0-9a-f]{12}(?:-[0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex IDForm();

    /// <summary>Throws `AlreadyDelivered` when this id was delivered already (`RingAgain` is the one way to repeat it), and when it cannot be written.</summary>
    internal void Push(LiveEvent e, LiveAgent to)
    {
        if (!IsValidID(e.Id)) throw new ArgumentException("not an event id");
        Locked(() =>
        {
            if (Exists(TakenFile(e.Id)) || Exists(ReadMark(e.Id))) throw new AlreadyDelivered();
            var file = InboxFile(e.Id, to.Pid);
            var last = Names(Path.GetDirectoryName(file)!).Select(x => Changed(Path.Combine(Path.GetDirectoryName(file)!, x))).Max();
            Files.Write(file, Encode(e.ToJson()));
            // Windows' file times are coarse, and events of one second are told apart by them alone (`Inbox`).
            if (last is { } before && Changed(file) <= before) Quietly(() => File.SetLastWriteTimeUtc(file, before.UtcDateTime.AddTicks(10)));
            return true;
        });
    }

    /// <summary>An event rung again is `Inbox` until it is taken again. (Swift's `state(of:agentPid:in:)`.)</summary>
    internal EventState State(string id, int agentPid)
    {
        if (!IsValidID(id)) return new EventState.Unknown();
        // Read without the lock. Only an event that was put back between two looks can be missed that way, so "unknown" is asked again under it.
        var seen = Look();
        return seen is EventState.Unknown ? Locked(Look, seen) : seen;

        EventState Look()
        {
            if (Exists(ReadMark(id))) return new EventState.Read();
            if (Exists(InboxFile(id, agentPid))) return new EventState.Inbox();  // before `taken`: files move that way
            if (Taken(id) is { } taken) return new EventState.Taken(taken.By, taken.At);
            if (Exists(TakenFile(id))) return new EventState.Taken("", Changed(TakenFile(id)) ?? DateTimeOffset.UtcNow);  // held: delivered all the same
            return Exists(WithdrawnFile(id)) ? new EventState.Withdrawn() : new EventState.Unknown();
        }
    }

    /// <summary>false: it was delivered in the meantime, or nobody could move it: then `State` still says `Inbox`, and it may be delivered yet.</summary>
    internal bool Withdraw(string id, int agentPid) => IsValidID(id) && Locked(() => Move(InboxFile(id, agentPid), WithdrawnFile(id)), false);

    /// <summary>
    /// Another session handles it now: a late `live show` in the one that was told says so instead of the instructions. false: it was read, was never
    /// delivered, or nobody could move it.
    /// </summary>
    internal bool Retire(string id) => IsValidID(id) && Locked(() =>
    {
        if (Exists(ReadMark(id)) || Taken(id) is not { } taken) return false;
        Files.Delete(InboxFile(id, taken.AgentPid));  // a repeat nobody took yet
        return Move(TakenFile(id), WithdrawnFile(id));
    }, false);

    internal bool IsRetired(string id) => IsValidID(id) && !Exists(TakenFile(id)) && Exists(WithdrawnFile(id));

    /// <summary>A delivered event with its receipt.</summary>
    internal TakenEvent? Taken(string id) => IsValidID(id) ? Read(TakenFile(id), TakenEvent.FromJson) : null;

    /// <summary>
    /// Puts a delivered, unread event into its agent's inbox once more. false: repeated before, read, or the agent is gone or
    /// holds another conversation now.
    /// </summary>
    internal bool RingAgain(string id) => Locked(() =>
    {
        if (Taken(id) is not { } last || Registered(last.AgentPid) is not { } agent || !last.Went(agent) || ClaimRepeat(id) is not { } claimed) return false;
        try { Files.Write(InboxFile(id, agent.Pid), Encode(claimed.Event.ToJson())); }
        catch (Exception e) when (IsFileTrouble(e))
        {
            Files.Write(TakenFile(id), Encode(last.ToJson()));  // the repeat is not used up
            return false;
        }
        return true;
    }, false);

    /// <summary>Events nobody can deliver any more: their agent process is gone, or it holds another conversation (or none) now.</summary>
    internal ValueList<(int AgentPid, LiveEvent Event)> Undelivered() => Pids(Path.Combine(Folder, "inbox")).SelectMany(pid =>
    {
        var holds = Registered(pid)?.Conversation;
        return Inbox(pid).Where(x => x.Conversation != holds).Select(x => (pid, x));
    }).ToValueList();

    /// <summary>Files of dead agents and every event entry older than 7 days. Undelivered events of a dead agent stay for the app.</summary>
    internal void Sweep(DateTimeOffset now)
    {
        _ = Agents();
        var (agents, inbox) = (Path.Combine(Folder, "agents"), Path.Combine(Folder, "inbox"));
        foreach (var suffix in new[] { ".json", ".lock", ".listener.json" })
            foreach (var pid in Pids(agents, suffix).Where(x => Processes.Read(x) is null)) Files.Delete(Path.Combine(agents, Name(pid) + suffix));
        var boxes = Pids(inbox);
        Locked(() =>
        {
            foreach (var folder in new[] { "taken", "read", "withdrawn" }.Select(x => Path.Combine(Folder, x)).Concat(boxes.Select(x => Path.Combine(inbox, Name(x)))))
                foreach (var file in Names(folder).Select(x => Path.Combine(folder, x)))
                    if (Changed(file) is { } at && now.Since(at) > MaxAge) Files.Delete(file);
            foreach (var pid in boxes.Where(x => Processes.Read(x) is null)) Quietly(() => Directory.Delete(Path.Combine(inbox, Name(pid))));  // fails while it holds an event
            return true;
        }, false);
    }

    /// <summary>Oldest first; events written in the same instant in the order they were written.</summary>
    internal ValueList<LiveEvent> Inbox(int pid) =>
        Events(Path.Combine(Folder, "inbox", Name(pid)), LiveEvent.FromJson, x => x.Id).OrderBy(x => x.CreatedAt).ToValueList();

    /// <summary>
    /// Exactly one reader gets it. null: another one did, this id was delivered before, the agent holds another conversation by now, or the event is still in
    /// the inbox because somebody holds its file.
    /// </summary>
    internal TakenEvent? Take(LiveEvent e, string by, LiveAgent agent, DateTimeOffset now) => !IsValidID(e.Id) ? null : Locked(() =>
    {
        var file = InboxFile(e.Id, agent.Pid);
        if (Read(file, LiveEvent.FromJson) is not { } waiting) return null;
        if (Exists(ReadMark(e.Id)) || (!waiting.Again && Exists(TakenFile(e.Id))))
        {
            Files.Delete(file);
            return null;
        }
        if (Registered(agent.Pid)?.Conversation != waiting.Conversation) return null;
        var taken = new TakenEvent(waiting, by, now, agent);
        // Complete before it moves: a program that dies between the two leaves an event in the inbox, never one that nobody is named for.
        Files.Write(file, Encode(taken.ToJson()));
        return Move(file, TakenFile(e.Id)) ? taken : null;
    }, null);

    /// <summary>
    /// Nobody saw it: back to the inbox, for another way to deliver it. false: it was handed over again, read or retired since, or nobody could move it; then
    /// it stays delivered and unread, and is repeated once like every such event.
    /// </summary>
    internal bool PutBack(TakenEvent taken) => Locked(() =>
    {
        var (id, box) = (taken.Event.Id, InboxFile(taken.Event.Id, taken.AgentPid));
        return Taken(id)?.Event.Again == taken.Event.Again && !Exists(ReadMark(id)) && !Exists(box) && Move(TakenFile(id), box);
    }, false);

    /// <summary>When its agent fetched it.</summary>
    internal DateTimeOffset? ReadAt(string id) => IsValidID(id) ? Changed(ReadMark(id)) : null;

    /// <summary>Throws when the mark cannot be written.</summary>
    internal void MarkRead(string id) => Locked(() => { Files.Write(ReadMark(id), []); return true; });

    /// <summary>Delivered to this agent, never read and never repeated, oldest first.</summary>
    internal ValueList<TakenEvent> Unread(LiveAgent agent)
    {
        var read = Names(Path.Combine(Folder, "read")).ToHashSet(StringComparer.Ordinal);
        return Events(Path.Combine(Folder, "taken"), TakenEvent.FromJson, x => x.Event.Id, read).Where(x => !x.Event.Again && x.Went(agent)).OrderBy(x => x.At).ToValueList();
    }

    /// <summary>Uses up an event's one repeat: only one caller, in any process, gets it.</summary>
    internal TakenEvent? ClaimRepeat(string id) => Locked(() =>
    {
        if (Taken(id) is not { Event.Again: false } taken || Exists(ReadMark(id))) return null;
        taken = taken with { Event = taken.Event with { Again = true } };
        Files.Write(TakenFile(id), Encode(taken.ToJson()));
        return taken;
    }, null);

    // Files
    internal string LockFile => Path.Combine(Folder, "live.lock");
    /// <summary>Swift's `registry`.</summary>
    internal string AgentFile(int pid) => Path.Combine(Folder, "agents", FormattableString.Invariant($"{pid}.json"));
    /// <summary>Held by the listener for its whole life, so the next one starts when it is done; nobody reads it.</summary>
    internal string ListenerLock(int pid) => Path.Combine(Folder, "agents", FormattableString.Invariant($"{pid}.lock"));
    /// <summary>Who listens (`LiveProcess`, and `run`: a new word for every listener). The newest listener writes its name here, and only the one named here takes events.</summary>
    internal string ListenerFile(int pid) => Path.Combine(Folder, "agents", FormattableString.Invariant($"{pid}.listener.json"));
    internal string InboxFile(string id, int pid) => Path.Combine(Folder, "inbox", pid.ToString(CultureInfo.InvariantCulture), id + ".json");
    internal string TakenFile(string id) => Path.Combine(Folder, "taken", id + ".json");
    internal string WithdrawnFile(string id) => Path.Combine(Folder, "withdrawn", id + ".json");
    internal string ReadMark(string id) => Path.Combine(Folder, "read", id);

    private static string Name(int pid) => pid.ToString(CultureInfo.InvariantCulture);
    private static bool Exists(string file) => File.Exists(file);

    /// <summary>false: nothing is there. Throws when it stays held: then it is where it was.</summary>
    private static bool Move(string from, string to)
    {
        if (!Exists(from)) return false;
        Files.MakeFolder(Path.GetDirectoryName(to)!);
        Files.Replace(from, to);
        return true;
    }

    private static T? Read<T>(string file, Func<JsonNode?, T> read) where T : class
    {
        try { return Json.TryRead(Files.Read(file), read); } catch (Exception e) when (IsFileTrouble(e)) { return null; }
    }

    private static void Quietly(Action work)
    {
        try { work(); } catch (Exception e) when (IsFileTrouble(e)) { }
    }

    private static IReadOnlyList<string> Names(string folder)
    {
        try { return [.. Directory.EnumerateFileSystemEntries(folder).Select(x => Path.GetFileName(x))]; } catch (Exception e) when (IsFileTrouble(e)) { return []; }
    }

    private static IReadOnlyList<int> Pids(string folder, string suffix = "") =>
        [.. Names(folder).Where(x => x.EndsWith(suffix, StringComparison.Ordinal)).Select(x => Text.Int(x[..^suffix.Length])).OfType<int>()];

    private static DateTimeOffset? Changed(string file)
    {
        try { return File.GetLastWriteTimeUtc(file) is { Year: > 1601 } at ? new DateTimeOffset(at) : null; }  // 1601: there is none
        catch (Exception e) when (IsFileTrouble(e)) { return null; }
    }

    /// <summary>The readable `&lt;id&gt;.json` files of a folder in the order they were written; anything else in it is ignored.</summary>
    private static IEnumerable<T> Events<T>(string folder, Func<JsonNode?, T> read, Func<T, string> id, IReadOnlySet<string>? except = null) where T : class =>
        Names(folder).Where(x => x.EndsWith(".json", StringComparison.Ordinal) && IsValidID(x[..^5]) && except?.Contains(x[..^5]) != true)
            .Select(x => (One: Read(Path.Combine(folder, x), read), At: Changed(Path.Combine(folder, x)) ?? Dates.DistantPast, Id: x[..^5]))
            .Where(x => x.One is not null && id(x.One) == x.Id).OrderBy(x => x.At).Select(x => x.One!);
}

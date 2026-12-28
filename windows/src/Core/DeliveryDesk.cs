using System.Globalization;
using System.Text;

namespace PullPing;

/// <summary>
/// Reads the facts for `Delivery`, saves the list and carries the actions out. For the app and the command line. Every resume it starts was saved as
/// `Launched` with a run id of its own before (`AutomationStore`).
/// </summary>
internal sealed class DeliveryDesk
{
    internal AutomationStore Store { get; }
    internal Live Live { get; }
    internal IReadOnlyDictionary<string, string> Env { get; }
    internal IProcesses Processes => Live.Processes;

    /// <param name="live">null = `Live.DirectoryOf(env)` with this computer's processes.</param>
    internal DeliveryDesk(AutomationStore store, IReadOnlyDictionary<string, string> env, Live? live = null) => (Store, Env, Live) = (store, env, live ?? new Live(Live.DirectoryOf(env)));

    /// <param name="now">null = the time of the call, here and below.</param>
    internal (PendingDelivery Record, ValueList<Delivery.Action> Actions)? Look(PendingDelivery seen, bool retry = false, string? launchError = null, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var facts = FactsOf(seen, Store.Load(), launchError, at);
        // On Windows the ID also has to pass agent-run's file-name check.
        var runID = Guid.NewGuid().Lower();
        var result = Store.Mutate(file =>
        {
            if (Store.Failure is not null) return null;
            var deliveries = file.Deliveries;
            // A resume without a prompt that is on its way is a run, no delivery: its window may not have its agent yet.
            if (seen.State is PendingDelivery.States.Waiting && (file.Runs.Any(x => x.SessionID == seen.Conversation && x.IsStarting && at.Since(x.At) < Delivery.StartLimit) ||
                (Store.RunsDirectory is { } runs && RunCLI.ComingUp(seen.Conversation, file, runs, Processes, at) is not null))) facts = facts with { RunningElsewhere = true };
            var next = retry ? Delivery.Retry(seen, ref deliveries, facts, runID, at) : Delivery.Follow(seen, ref deliveries, facts, runID, at);
            file.Deliveries = deliveries;
            // The run was counted when its event came; it did not start after all.
            if (next is { } step && step.Actions.OfType<Delivery.Action.Failed>().FirstOrDefault() is { } failed &&
                file.Runs.FindLastIndex(x => x.AutomationID == step.Record.RuleID && x.PrID == step.Record.PrID && x.EventID == step.Record.EventID) is >= 0 and var i)
                file.Runs = file.Runs.SetItem(i, file.Runs[i] with { Ok = false, Detail = Delivery.Reason(failed.Failure) });
            // It did after all: else the catch-up starts it once more.
            else if (next is { } last && last.Actions.OfType<Delivery.Action.Done>().Any(x => x.Outcome != Delivery.Outcome.TookOver) &&
                file.Runs.FindLastIndex(x => x.AutomationID == last.Record.RuleID && x.PrID == last.Record.PrID && x.EventID == last.Record.EventID && !x.Ok) is >= 0 and var j)
                file.Runs = file.Runs.SetItem(j, file.Runs[j] with { Ok = true, Detail = "Started after a failed try" });
            return next;
        });
        if (result is not { } saved) return null;
        // The window of the resume before this one may still come up. From here on it starts nothing.
        if (saved.Actions.Any(x => x is Delivery.Action.Resume)) GiveUpWindow(seen);
        foreach (var action in saved.Actions)
        {
            switch (action)
            {
                case Delivery.Action.Push push:
                    // Drop or TakeOver may have won since the save. Check under the same lock they use before writing an inbox file.
                    Store.Mutate(file =>
                    {
                        if (!file.Deliveries.Any(x => x.Id == saved.Record.Id && x.State == saved.Record.State && x.TookOverAt is null)) return;
                        try { new Live(Live.Folder, Processes, TimeSpan.FromMilliseconds(200)).Push(saved.Record.LiveEvent, push.Agent); }
                        catch (Exception e) when (e is Live.AlreadyDelivered || Live.IsFileTrouble(e)) { }  // An unwritten event can be pushed on the next look.
                    });
                    break;
                case Delivery.Action.Ring:
                    Live.RingAgain(saved.Record.Id);
                    break;
                case Delivery.Action.Withdraw withdraw:
                    Live.Withdraw(seen.Id, withdraw.Pid);
                    break;
                case Delivery.Action.Done { Outcome: Delivery.Outcome.TookOver }:
                    Live.Retire(seen.Id);
                    break;
            }
        }
        return saved;
    }

    private void GiveUpWindow(PendingDelivery r)
    {
        if (r.RunID is { } id && AgentRun.IsValidID(id) && Store.RunsDirectory is { } folder) Files.Claim(AgentRun.ClaimedPath(folder, id));
    }

    internal Delivery.Facts FactsOf(PendingDelivery r, AutomationFile file, string? launchError, DateTimeOffset now)
    {
        var agents = Live.Agents();
        var agent = agents.FirstOrDefault(x => x.Conversation == r.Conversation);
        // A resume proves itself by its session. Its process alone might be about to fail.
        var runningElsewhere = agent is null && (r.State is PendingDelivery.States.Launched
            ? Listed(r.Conversation, r.Agent, Env, now, Processes)
            : Running(r.Conversation, r.Agent, Env, now, Live));
        var facts = new Delivery.Facts { Agent = agent, RunningElsewhere = runningElsewhere };
        if (r.State is PendingDelivery.States.Pushed pushed)
        {
            facts = facts with
            {
                Receiver = agents.FirstOrDefault(x => x.Pid == pushed.Pid && Math.Abs(x.Started - pushed.Started) < 1),
                Event = Live.State(r.Id, pushed.Pid),
                Repeated = Live.Taken(r.Id)?.Event.Again ?? false,
            };
        }
        var holder = facts.Receiver ?? agent;
        var end = r.RunID is { } runID ? Exit(runID) : null;
        if (r.State is PendingDelivery.States.Launched && end is { Code: null })
            launchError ??= "the agent ended without reporting an exit code";
        // Its files are written before its window opens.
        if (r.State is PendingDelivery.States.Launched { At: var began } && now.Since(began) >= Delivery.StartLimit && Store.RunsDirectory is { } runs && r.RunID is { } mine &&
            !File.Exists(AgentRun.RecordPath(runs, mine))) launchError ??= "PullPing ended before its window opened";
        return facts with
        {
            Connected = holder is not null && Live.Connected(holder),
            Busy = holder is not null && Working(holder, Env, Processes),
            // A hook that names its own session does not follow the pull request's link.
            Link = r.RuleID == Automation.HandlerID || file.Automations.FirstOrDefault(x => x.Id == r.RuleID)?.UsesLinkedSession == true ? file.LinkFor(r.Ref) : null,
            LaunchError = launchError,
            // A missing code supplies only the fact that the window ended. The launch error above reports it on the active attempt.
            Exit = end is { } ended ? (ended.Code ?? 0, ended.Seconds) : null,
            LaunchOpen = file.Deliveries.Any(x => x.Key != r.Key && x.Conversation == r.Conversation && x.Failure is Delivery.Failure.NoSign &&
                x.RunID is { } otherRun && Exit(otherRun) is null),
            PluginKnown = Live.Seen(now),
        };
    }

    private (int? Code, double Seconds)? Exit(string runID)
    {
        if (Store.RunsDirectory is not { } folder || !LaunchPlanner.IsValidSessionID(runID)) return null;
        var path = Path.Combine(folder, runID + ".exit");
        try
        {
            if (ReadExit(path) is { } exit) return exit;
            // agent-run writes this receipt after it starts the agent. A claim alone cannot tell us whether it ran.
            var started = Json.TryRead(Files.Read(Path.Combine(folder, runID + ".started")), LiveProcess.FromJson);
            if (started is null || LiveProcess.IsAlive(started.Pid, started.Started, Processes)) return null;
            return ReadExit(path) ?? (null, 0);  // agent-run may have written the exit after the first read.
        }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return null; }
    }

    internal static (int? Code, double Seconds)? ReadExit(string path)
    {
        if (Files.Read(path) is not { } bytes) return null;
        var parts = Encoding.UTF8.GetString(bytes).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? (code, seconds) : null;
    }

    internal PendingDelivery? Current(PendingDelivery r) => Store.Load().Deliveries.FirstOrDefault(x => x.Key == r.Key);

    internal LaunchPlan ResumePlan(PendingDelivery r, string runID, string runsDir, string home, Func<Launcher, bool>? installed = null)
    {
        var file = Store.Load();
        var target = TargetOf(r, file);
        var a = file.Handler with
        {
            Name = r.RuleName, Prompt = "", Agent = r.Agent, AgentCommand = r.AgentCommand ?? "", SessionID = r.Conversation,
            WorkingDirectory = r.Cwd, Launcher = target.Launcher, CustomCommand = target.CustomCommand,
        };
        var plan = LaunchPlanner.Plan(a, r.Pull, r.Event, "", runID, runsDir, home,
            new LaunchPlanner.Options { Installed = installed, Target = target, Focus = r.Focus ?? file.AutoFocus });
        return plan with { PromptText = r.Prompt };
    }
    /// <summary>Swift's `target(_:in:)`.</summary>
    internal LaunchTarget TargetOf(PendingDelivery r, AutomationFile file) => file.Targets.FirstOrDefault(x => x.Id == r.Target) ?? file.DefaultTarget;
    internal string? Place(string conversation)
    {
        var pid = Live.AgentHolding(conversation)?.Pid ?? ClaudeSessions.RunningNow(conversation, Env, Processes).FirstOrDefault()?.Pid;
        if (pid is null && Starting([conversation], Env, Live).TryGetValue(conversation, out var starting)) pid = starting;
        if (pid is not { } found) return null;
        var program = Processes.Read(found) is { } process ? Paths.Parts(process.Path).LastOrDefault() : null;
        return program is null ? $"process {found}" : $"process {found} ({PromptTemplate.Clean(program, 40)})";
    }

    internal bool IsOpen(string conversation, AgentKind agent, DateTimeOffset? now = null) =>
        Live.AgentHolding(conversation) is not null || Running(conversation, agent, Env, now ?? DateTimeOffset.UtcNow, Live);

    internal enum Sights { Working, Open, Unknown, Gone }
    internal Sights Sight(string conversation, AgentKind agent, DateTimeOffset? now = null)
    {
        if (agent == AgentKind.Claude)
        {
            var running = ClaudeSessions.RunningNow(conversation, Env, Processes);
            if (running.Any(x => x.Busy)) return Sights.Working;
            if (running.Count > 0) return running.Any(x => x.Status is null) ? Sights.Unknown : Sights.Open;
        }
        return IsOpen(conversation, agent, now) ? Sights.Unknown : Sights.Gone;
    }

    internal static ValueMap<string, string> States(IReadOnlyList<SessionLink> links, IReadOnlyDictionary<string, string> env, DateTimeOffset now, IProcesses processes)
    {
        var live = new Live(Live.DirectoryOf(env), processes);
        var agents = live.Agents();
        var starting = Starting(links.Select(x => x.SessionID).ToValueSet(), env, live);
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            var id = link.SessionID;
            if (states.ContainsKey(id)) continue;
            if (agents.FirstOrDefault(x => x.Conversation == id) is { } held) states.Add(id, live.Connected(held) ? "connected" : "open, no live connection");
            else if (starting.ContainsKey(id) || Listed(id, link.Agent, env, now, processes))
                states.Add(id, "open, no live connection");
            else states.Add(id, "not running");
        }
        return states.ToValueMap();
    }

    internal static bool Running(string conversation, AgentKind agent, IReadOnlyDictionary<string, string> env, DateTimeOffset now, IProcesses processes) =>
        Running(conversation, agent, env, now, new Live(Live.DirectoryOf(env), processes));

    private static bool Running(string conversation, AgentKind agent, IReadOnlyDictionary<string, string> env, DateTimeOffset now, Live live) =>
        Listed(conversation, agent, env, now, live.Processes) || Starting([conversation], env, live).ContainsKey(conversation);

    internal static bool Listed(string conversation, AgentKind agent, IReadOnlyDictionary<string, string> env, DateTimeOffset now, IProcesses processes)
    {
        if (agent == AgentKind.Claude) return ClaudeSessions.RunningNow(conversation, env, processes).Count > 0;
        if (SessionFinder.TranscriptOf(agent, conversation, env) is not { } path) return false;
        try { return File.GetLastWriteTimeUtc(path) is { Year: > 1601 } at && now.Since(at) < SessionFinder.OpenWithin; }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return false; }
    }

    internal static ValueMap<string, int> Starting(IReadOnlySet<string> conversations, IReadOnlyDictionary<string, string> env, IProcesses processes) =>
        Starting(conversations.ToValueSet(), env, new Live(Live.DirectoryOf(env), processes));

    private static ValueMap<string, int> Starting(ValueSet<string> conversations, IReadOnlyDictionary<string, string> env, Live live)
    {
        if (conversations.Count == 0) return [];
        var processes = live.Processes;
        var naming = new List<(string ID, int Pid)>();
        foreach (var pid in processes.All())
            foreach (var id in processes.Arguments(pid).Where(conversations.Contains))
                naming.Add((id, pid));
        if (naming.Count == 0) return [];

        // A process that registered another conversation, and its wrappers, do not count after /clear.
        var known = new HashSet<int>();
        foreach (var registered in live.Agents().Select(x => x.Pid).Concat(ClaudeSessions.Pids(env)))
        {
            var pid = registered;
            while (pid > 1 && known.Add(pid) && processes.Read(pid) is { } process) pid = process.Parent;
        }
        var starting = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, pid) in naming)
            if (!known.Contains(pid)) starting.TryAdd(id, pid);
        return starting.ToValueMap();
    }

    internal static bool Working(LiveAgent agent, IReadOnlyDictionary<string, string> env, IProcesses processes) =>
        ClaudeSessions.RunningNow(agent.Conversation, env, processes, agent.ConfigDir).Any(x => x.Busy);

    internal abstract record Reached
    {
        internal sealed record Delivered : Reached;
        internal sealed record Resumed : Reached;
        internal sealed record Unreachable(string Why) : Reached;
    }

    /// <param name="launch">Its error, or null.</param>
    /// <param name="readLimit">Seconds.</param>
    internal async Task<Reached> Reach(PendingDelivery r, bool retry, bool confirm, string runsDir, string home, Func<Launcher, bool> installed, Func<LaunchPlan, Task<string?>> launch, double readLimit = 60)
    {
        const string noConnection = "the session is open but has no live connection to PullPing";
        string? launchError = null;
        var last = r;
        DateTimeOffset? pushedAt = null;
        var deadline = DateTimeOffset.UtcNow.Plus(130);
        try
        {
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Current(r) is not { } seen)
                    return last.State is PendingDelivery.States.Launched ? new Reached.Resumed() : new Reached.Delivered();
                last = seen;
                if (seen.State is PendingDelivery.States.Launched && launchError is null && !confirm) return new Reached.Resumed();
                if (seen.State is PendingDelivery.States.Pushed pushed && !retry)
                {
                    var state = Live.State(seen.Id, pushed.Pid);
                    if (state is EventState.Read || (state is EventState.Taken && !confirm)) return new Reached.Delivered();
                    pushedAt ??= DateTimeOffset.UtcNow;
                    var elapsed = DateTimeOffset.UtcNow.Since(pushedAt.Value);
                    if (state is EventState.Taken)
                    {
                        if (elapsed > readLimit) return new Reached.Unreachable("the session was told and did not read the event");
                    }
                    else if (elapsed > 5) return new Reached.Unreachable(noConnection);
                }
                else if (Look(seen, retry, launchError) is { } step)
                {
                    retry = false;
                    last = step.Record;
                    foreach (var action in step.Actions)
                    {
                        switch (action)
                        {
                            case Delivery.Action.Resume resume:
                                try { launchError = await launch(ResumePlan(last, resume.RunID, runsDir, home, installed)); }
                                catch (Exception e) { launchError = e.Message; }
                                break;
                            case Delivery.Action.Failed failed:
                                return new Reached.Unreachable(Delivery.Reason(failed.Failure));
                            case Delivery.Action.ShowNotice { Notice: Delivery.Notice.NotResumed }:
                                return new Reached.Unreachable(Delivery.Reason(last.Failure));
                            case Delivery.Action.Wait { Why: Why.NoConnection } when last.State is PendingDelivery.States.Waiting:
                                return new Reached.Unreachable(noConnection);
                            case Delivery.Action.Wait { Why: Why.TakeOver }:
                                return new Reached.Unreachable("another session is taking over");
                            case Delivery.Action.Done { Outcome: Delivery.Outcome.Resumed or Delivery.Outcome.Unconfirmed }:
                                return new Reached.Resumed();
                            case Delivery.Action.Done:
                                return new Reached.Delivered();
                        }
                    }
                }
                await Task.Delay(500);
            }
            return new Reached.Unreachable(Delivery.Reason(new Delivery.Failure.NoSign()));
        }
        finally
        {
            // The CLI cannot show a notice. Leave it for the app's next look.
            try
            {
                Store.Mutate(file =>
                {
                    var i = file.Deliveries.FindIndex(x => x.Key == r.Key);
                    if (i >= 0 && file.Deliveries[i].Notice is not null)
                        file.Deliveries = file.Deliveries.SetItem(i, file.Deliveries[i] with { Notice = null });
                });
            }
            catch (Exception e) when (Live.IsFileTrouble(e)) { }
        }
    }

    internal bool TakeOver(PendingDelivery r, DateTimeOffset since) => Store.Mutate(file =>
    {
        if (Store.Failure is not null) return false;
        var i = file.Deliveries.FindIndex(x => x.Key == r.Key);
        if (i < 0) return false;
        var seen = file.Deliveries[i];
        if (seen.State is PendingDelivery.States.Pushed pushed && !Live.Locked(() =>
        {
            Live.Withdraw(seen.Id, pushed.Pid);
            if (Live.State(seen.Id, pushed.Pid) is EventState.Read or EventState.Inbox) return false;
            // An unread receipt has to be retired so a late request cannot still fetch the instructions.
            return Live.Retire(seen.Id) || Live.State(seen.Id, pushed.Pid) is EventState.Unknown or EventState.Withdrawn;
        }, false)) return false;
        GiveUpWindow(seen);
        file.Deliveries = file.Deliveries.SetItem(i, seen with { TookOverAt = since, Notice = null });
        return true;
    });

    internal bool Drop(PendingDelivery r) => Store.Mutate(file =>
    {
        if (Store.Failure is not null) return false;
        var seen = file.Deliveries.FirstOrDefault(x => x.Key == r.Key);
        if (seen is null) return true;
        if (seen.State is PendingDelivery.States.Pushed pushed && !Live.Locked(() =>
        {
            Live.Withdraw(seen.Id, pushed.Pid);
            // A failed withdrawal can leave the inbox intact, and a withdrawn repeat can still have an earlier receipt.
            return Live.State(seen.Id, pushed.Pid) is EventState.Unknown or EventState.Withdrawn;
        }, false)) return false;
        GiveUpWindow(seen);
        file.Deliveries = file.Deliveries.RemoveAll(x => x.Key == r.Key);
        return true;
    });
}

internal sealed partial record PendingDelivery
{
    internal string Key => $"{RuleID.Upper()}|{PrID}|{EventID}";
    /// <summary>The item as the record knows it.</summary>
    internal TrackedPR Pull => new(PrID, RuleID, CreatedAt)
    {
        Repo = Repo, Number = Number, HeadOID = Head, IsDiscussion = Ref.Discussion == true, Url = PullPing.Url.Parse(Url) ?? TrackedPR.NoUrl,
    };
    /// <summary>For the clipboard: a line for PowerShell.</summary>
    internal string ResumeCommand
    {
        get
        {
            var a = new Automation("", [], Cwd, "", RuleID, CreatedAt) { Agent = Agent, AgentCommand = AgentCommand ?? "" };
            var (command, arguments) = LaunchPlanner.AgentCommand(a, Conversation, null);
            return $"if (Set-Location -LiteralPath {PowerShellQuote(Cwd)} -PassThru) {{ & {string.Join(' ', command.Concat(arguments).Select(PowerShellQuote))} }}";
        }
    }

    /// <summary>PowerShell ends a text at a curly apostrophe too.</summary>
    internal static string PowerShellQuote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal)
        .Replace("‘", "‘‘", StringComparison.Ordinal).Replace("’", "’’", StringComparison.Ordinal)
        .Replace("‚", "‚‚", StringComparison.Ordinal).Replace("‛", "‛‛", StringComparison.Ordinal) + "'";
}

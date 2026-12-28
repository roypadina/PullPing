namespace PullPing;

/// <summary>
/// `pullping run`, `pullping session resume` and `pullping handler run --dry-run`: one run by hand in this process, with the Run Automation menu's (or Resume Session's)
/// gates and records, whether or not the app runs. Also `live retry` and `session prune`. A start goes through `AutomationStore.Admit`, as in the app, so
/// of the two only one starts the same run.
/// </summary>
internal static class RunCLI
{
    /// <summary>What the verbs work with; tests give their own. The defaults are this computer's.</summary>
    internal sealed record Setup
    {
        internal IReadOnlyDictionary<string, string> Env { get; init; } = Paths.Environment;
        /// <summary>Never moves an unreadable file aside: the app does that.</summary>
        internal AutomationStore Store { get; init; } = new(AutomationStore.DefaultPath, repair: false);
        internal Prefs Prefs { get; init; } = Prefs.File();
        /// <summary>null = `TerminalLauncher`.</summary>
        internal ILauncher? Launcher { get; init; }
        internal DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;
        internal IProcesses Processes { get; init; } = PullPing.Processes.Current;
        internal Live Live => new(Live.DirectoryOf(Env), Processes);

        internal string RunsDir => Store.RunsDirectory!;
        internal ILauncher Terminals => Launcher ?? new TerminalLauncher(RunsDir);
        internal TrackedState State() => StateStore.Peek(Paths.Variable(Env, "PULLPING_STATE"));
        /// <summary>`{account}`; "" when it is gone or cannot be read.</summary>
        internal string Login(Guid account) => Prefs.Accounts.FirstOrDefault(x => x.Id == account)?.Login ?? "";
        internal void Log(ActivityEntry entry) => ActivityLog.Write([entry], ActivityLog.DefaultPath(Env));
    }

    /// <param name="args">With the command: "run …", "session resume …", "handler run …".</param>
    internal static async Task<CliResult> Run(IReadOnlyList<string> args, Setup? setup = null)
    {
        var s = setup ?? new();
        var group = args.Count > 0 ? args[0] : "run";
        try
        {
            if (group == "run" && AutomationCLI.Waiting([.. args.Skip(1)], s.Store, s.State(), s.Now, (q, rule, pr) => s.Log(
                ActivityEntry.OfRun(rule, pr ?? q.Placeholder, pr is null ? "" : s.Login(pr.AccountID), q.Event.Kind, null, s.Now) with { Ok = null, Error = "cancelled before it started, from the command line" })) is { } output)
                return CliResult.Done(output);
            RunRequest Prepare() => group switch
            {
                "session" => AutomationCLI.PrepareHandlerRun([.. args.Skip(2)], s.Store, s.State(), s.Env, s.Now),
                "handler" => AutomationCLI.PrepareHandlerDryRun([.. args.Skip(2)], s.Store, s.State(), s.Env, s.Now),
                _ => AutomationCLI.PrepareRun([.. args.Skip(1)], s.Store, s.State(), s.Env, s.Now),
            };
            // Changed while it was planned: read and plan once more.
            return await Start(Prepare(), s) ?? await Start(Prepare(), s) ?? throw new AutomationCLI.Failure("the rule was changed a moment ago; try again");
        }
        catch (Exception e) when (e is AutomationCLI.Usage or AutomationCLI.Failure or AutomationCLI.HelpRequested or LaunchError || Live.IsFileTrouble(e)) { return AutomationCLI.Outcome(e, group); }
    }

    /// <summary>Plans, admits and starts one prepared run. null: its rule changed since it was prepared, and nothing was written.</summary>
    internal static async Task<CliResult?> Start(RunRequest request, Setup s)
    {
        var (a, pr, store, terminals) = (request.Automation, request.Pr, s.Store, s.Terminals);
        var (login, runID) = (s.Login(pr.AccountID), Guid.NewGuid().Lower());
        var file = store.Load();
        LaunchPlan? plan = null;
        string? error = null;
        try
        {
            plan = LaunchPlanner.Plan(a, pr, request.Event, login, runID, s.RunsDir, Paths.Home(s.Env), new()
            {
                NewSessionID = request.NewSessionID, Folders = request.Folders, Hints = request.Hints, Installed = terminals.IsInstalled, Target = request.Target, Prompt = request.Prompt,
                Scenario = request.Scenario, Task = request.Task, ResumeNote = request.ResumeNote, SessionLife = file.SessionLifeNote, Focus = request.Focus,
                // With the real terminals only: where the agent's program is looked for, so that a missing one is said here.
                Env = terminals is TerminalLauncher && OperatingSystem.IsWindows() ? AgentRun.UserEnvironment() : null,
            });
        }
        catch (Exception e) when (e is LaunchError || Live.IsFileTrouble(e)) { error = e.Message; }
        if (request.DryRun) return plan is null ? new("", $"pullping: {error}", 1) : CliResult.Done(AutomationCLI.DryRunText(plan, request.Json, request));

        // A conversation that exists: into its open session, or resumed; never a second copy.
        var desk = new DeliveryDesk(store, s.Env, s.Live);
        var session = string.IsNullOrEmpty(a.SessionID) ? null : a.SessionID;
        PendingDelivery? delivery = null;
        if (plan is not null && session is not null)
        {
            if (request.Prompt)
                delivery = new()
                {
                    RuleID = a.Id, RuleName = a.Name, PrID = pr.Id, Url = pr.Url.Text, Repo = pr.Repo, Number = pr.Number, EventID = request.EventID, Label = request.Event?.Kind.Label ?? "Hand-off",
                    Actor = request.Event?.Actor ?? login, Head = pr.HeadOID, Conversation = session, Agent = a.Agent, Cwd = plan.Cwd, Prompt = plan.PromptText, CreatedAt = s.Now,
                    Name = file.LinkFor(pr.Ref)?.Name, AgentCommand = a.AgentCommand.Length == 0 ? null : a.AgentCommand, Target = request.Target?.Id, Focus = plan.Focus, Event = request.Event,
                    Hours = a.LimitOf(Limit.HoursWaiting),
                };
            else if (desk.IsOpen(session, a.Agent)) error = $"unreachable: the session is open already{(desk.Place(session) is { } place ? $" ({place})" : "")}";
        }

        // A session somebody linked by hand may be resumed where the handler doesn't apply (`PrepareHandlerRun` decided that): the link is the choice.
        var beyond = request.Handoff && request.Saved.Refusal(pr) is not null;
        var alone = delivery is null && error is null ? session : null;
        var admitted = store.Admit(new()
        {
            Automation = beyond ? request.Saved with { AppliesTo = RawValue.All<AutomationTarget>().ToValueSet() } : request.Saved, Trying = beyond, Pr = pr, Event = request.Event, EventID = request.EventID,
            From = request.From is { } waited ? [waited] : [], Conversation = alone, Delivery = delivery, Detail = a.Launcher.Title + request.Note,
            Name = AutomationCLI.RunName(a, request.Scenario, request.Prompt), RunID = runID, Now = s.Now,
            Check = (now, _) => beyond && !now.Handler.Enabled ? "Handle with Agent is off"
                : ComingUp(alone, now, s.RunsDir, desk.Processes, s.Now) ?? (request.Handoff ? HandedOff(now, pr.Id, s.Now) : null),
        });
        if (admitted.Result == AdmissionResult.Stale) return null;
        if (!admitted.Go) return new("", $"pullping: {(admitted.Result == AdmissionResult.Failed ? store.Failure ?? admitted.Reason : admitted.Reason)}", 1);

        if (error is null && delivery is not null) (error, request) = await Deliver(delivery, request, desk, s);
        else if (error is null)
        {
            (error, var note) = await Open(terminals, plan!);
            request = request with { Note = request.Note + note };
        }
        // Finished like the app's runs, then logged in the activity log (the app reads it back).
        var result = AutomationCLI.FinishRun(request, runID, error, store, s.Now, plan?.Cwd);
        s.Log(ActivityEntry.OfRun(a, pr, login, request.Event?.Kind, error, s.Now, request.Scenario, request.Prompt));
        return result;
    }

    /// <summary>
    /// `Admission.Check` of a resume without a prompt, in the app too: why it can't start, or null. `Admit` sees a start until its window is open. From then until
    /// the session can be found (`DeliveryDesk.IsOpen`) this one does, by the files of the run: its agent is not up yet, or it came up since that was looked at.
    /// </summary>
    internal static string? ComingUp(string? conversation, AutomationFile file, string runsDir, IProcesses processes, DateTimeOffset now)
    {
        bool Comes(string id) => AgentRun.IsValidID(id) && (AgentRun.AgentOf(runsDir, id) is { } agent ? LiveProcess.IsAlive(agent.Pid, agent.Started, processes)
            : File.Exists(AgentRun.RecordPath(runsDir, id)) && !File.Exists(AgentRun.ExitPath(runsDir, id)));
        return conversation is not null && file.Runs.Any(x => x.SessionID == conversation && x is { Ok: true, Background: null, RunID: { } id } && Math.Abs(now.Since(x.At)) < Delivery.StartLimit && Comes(id))
            ? "This session is being resumed already" : null;
    }

    /// <summary>`PrepareHandlerRun` refuses a second `session resume` within a minute; here once more, because two of them may have asked at the same moment.</summary>
    private static string? HandedOff(AutomationFile file, string prID, DateTimeOffset now) =>
        file.Runs.LastOrDefault(x => x.AutomationID == Automation.HandlerID && x.PrID == prID && x.Ok && x.Label.Contains(" (resume ", StringComparison.Ordinal)) is { } last && now.Since(last.At) < 60
            ? $"Handed off {(int)Math.Max(0, now.Since(last.At))} s ago" : null;

    /// <summary>Error null: delivered or resumed.</summary>
    private static async Task<(string? Error, RunRequest Request)> Deliver(PendingDelivery r, RunRequest request, DeliveryDesk desk, Setup s)
    {
        DeliveryDesk.Reached reached;
        try { reached = await Reach(r, desk, s, retry: false, confirm: false); }
        // The event is in the list, and the app goes on with it. "Failed" would make the caller do it too.
        catch (Exception e) when (Live.IsFileTrouble(e)) { return (null, request with { Delivered = true }); }
        switch (reached)
        {
            case DeliveryDesk.Reached.Unreachable x:
                // The caller goes on by itself, so nothing may arrive there later. What can't be taken back is that session's.
                return desk.Drop(r) ? ($"unreachable: {x.Why}", request) : (null, request with { Delivered = true });
            case DeliveryDesk.Reached.Delivered: return (null, request with { Delivered = true });
            default: return (null, request);
        }
    }

    private static Task<DeliveryDesk.Reached> Reach(PendingDelivery r, DeliveryDesk desk, Setup s, bool retry, bool confirm)
    {
        var terminals = s.Terminals;
        return desk.Reach(r, retry, confirm, s.RunsDir, Paths.Home(s.Env), terminals.IsInstalled, async plan => (await Open(terminals, plan)).Error);
    }

    /// <summary>Whatever goes wrong is the run's error: an admitted run gets its end.</summary>
    private static async Task<(string? Error, string Note)> Open(ILauncher terminals, LaunchPlan plan)
    {
        try { return await terminals.Launch(plan); }
        catch (Exception e) { return (e.Message, ""); }
    }

    /// <summary>`pullping live retry --pr &lt;url&gt;`: the Retry button as a command. Prints delivered, resumed or "unreachable: &lt;reason&gt;" (exit code 3).</summary>
    /// <param name="args">With "live retry".</param>
    internal static async Task<CliResult> Retry(IReadOnlyList<string> args, Setup? setup = null)
    {
        var s = setup ?? new();
        var desk = new DeliveryDesk(s.Store, s.Env, s.Live);
        try
        {
            var waiting = LiveCLI.Waiting([.. args.Skip(2)], s.Store);
            switch (await Reach(waiting, desk, s, retry: true, confirm: true))
            {
                case DeliveryDesk.Reached.Delivered: return CliResult.Done("delivered");
                case DeliveryDesk.Reached.Unreachable x:
                    // Asked by the session that takes over: the old one must not get the event behind its back.
                    return waiting.TookOverAt is { } at && !desk.TakeOver(waiting, at) ? CliResult.Done("delivered") : new($"unreachable: {x.Why}", "", 3);
                default: return CliResult.Done("resumed");
            }
        }
        catch (Exception e) when (e is AutomationCLI.Usage or AutomationCLI.Failure or AutomationCLI.HelpRequested || Live.IsFileTrouble(e)) { return AutomationCLI.Outcome(e, "live"); }
    }

    /// <summary>`pullping session prune`: directly, with the app's accounts and their tokens.</summary>
    /// <param name="args">With "session prune".</param>
    internal static Task<CliResult> Prune(IReadOnlyList<string> args, Setup? setup = null)
    {
        var s = setup ?? new();
        var secrets = SecretFiles.Default;
        var github = GitHubAccess.Stored(secrets, WebHttp.Shared, s.Prefs);
        return AutomationCLI.Prune([.. args.Skip(2)], s.Store, s.State(), s.Prefs, github, ActivityLog.DefaultPath(s.Env), s.Now, SessionCleanup.OpenNow);
    }
}

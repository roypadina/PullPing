using System.ComponentModel;
using System.Globalization;
using System.Text;

namespace PullPing;

/// <summary>One background run's program and everything it started: stopping it (Cancel, the time limit, quitting PullPing) ends all of them, at once.</summary>
internal sealed class BackgroundJob(string runID)
{
    private readonly Lock gate = new();
    private ProcessTree? tree;
    private BackgroundStatus? reason;

    internal string RunID { get; } = runID;
    /// <summary>Why it was stopped (cancelled, timed out, interrupted); null while it runs on its own.</summary>
    internal BackgroundStatus? Stopped { get { lock (gate) return reason; } }

    /// <summary>The first reason wins; a program not started yet is stopped as soon as it starts.</summary>
    internal void Stop(BackgroundStatus why)
    {
        ProcessTree? running;
        lock (gate)
        {
            reason ??= why;
            running = tree;
        }
        running?.Stop();
    }

    internal void Started(ProcessTree started)
    {
        bool stop;
        lock (gate)
        {
            tree = started;
            stop = reason is not null;
        }
        if (stop) started.Stop();
    }
}

/// <summary>
/// Runs one background run: fetches the context with the account's token (the agent has no network), writes the run folder, runs the agent without a terminal
/// (`BackgroundPlanner.Plan`: read-only tools, no shell), then checks its answer and writes the draft. It never talks to GitHub after the fetch: posting is the
/// draft window's, on a click.
/// </summary>
internal static class BackgroundRunner
{
    /// <param name="Http">As the account (`AccountTransport`); tests record what a run sends.</param>
    internal sealed record Input(string RunID, BackgroundAction Action, TrackedPR Pr, string Login, string Token, AutomationFile File, Automation? Rule, RepoIndex Index, string RunsDir, IHttp Http)
    {
        /// <summary>Says where the home folder is (tests: a test folder). The agent does not get it but `AgentRun.UserEnvironment`, where nothing of ours is in.</summary>
        internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
        internal IClock Clock { get; init; } = SystemClock.Shared;
        /// <summary>Not the token.</summary>
        public override string ToString() => $"background run {RunID}";
    }

    internal sealed record Outcome(BackgroundStatus Status, string? Error = null, BackgroundDraft? Draft = null, string? SessionID = null, string? Head = null);

    internal static async Task<Outcome> Run(Input input, BackgroundJob job)
    {
        string? head = null, session = null;
        Outcome Failed(string message)
        {
            EventLog.Error("background", $"run {input.RunID} failed: {message}");
            return new(BackgroundStatus.Failed, message, SessionID: session, Head: head);
        }
        // The id names a folder: a hand-edited record with `..\` must not create one outside `runs\`.
        if (BackgroundDraft.PathOf(input.RunID, input.RunsDir) is not { } draftPath) return Failed("Not a plain run id (an edited record)");
        var dir = Path.GetDirectoryName(draftPath)!;
        try
        {
            Files.MakeFolder(input.RunsDir);
            TerminalLauncher.RemoveOldRuns(input.RunsDir, DateTimeOffset.UtcNow);  // drafts live 7 days, like every run's files
            if (Directory.Exists(dir)) return Failed("Couldn't create the run folder: it exists already");
            Files.MakeFolder(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Failed($"Couldn't create the run folder: {e.Message}"); }

        // 1. The input, fetched by PullPing.
        var client = new GitHubClient(input.Http, input.Token);
        var pr = input.Pr;
        var triage = input.Action == BackgroundAction.Triage;  // an issue or a discussion: its text and comments only, no diff
        BackgroundContext context;
        var (diff, diffCut) = ("", (BackgroundDraft.Cut?)null);
        try
        {
            if (triage) context = pr.IsDiscussion ? await client.DiscussionContext(pr.Id) : await client.IssueContext(pr.Id);
            else
            {
                context = await client.PullContext(pr.Id);
                (diff, diffCut) = await client.Diff(pr.Repo, pr.Number);
            }
        }
        catch (Exception e) { return Failed($"Couldn't fetch the {(triage ? pr.Noun : "pull request")}: {Why(e)}"); }
        head = context.Head;
        if (job.Stopped is { } early) return new(early, Capitalized(early.Word), Head: head);
        if (pr.IsDiscussion && !context.Open) return Failed("The discussion is closed or locked");

        // 2. The run folder.
        pr = pr with { HeadOID = context.Head };
        BackgroundPlan plan;
        try
        {
            plan = BackgroundPlanner.Plan(input.Action, pr, input.File, input.Rule, dir, input.RunID, Guid.NewGuid().Lower(), Paths.Home(input.Environment), input.Index);
            (string Name, string Text)[] files = [("discussion.md", context.Discussion), ("prompt.md", plan.Prompt), ("schema.json", BackgroundPlanner.Schema)];
            foreach (var (name, text) in triage ? files : [("diff.patch", diff), .. files]) Files.Write(Path.Combine(dir, name), Encoding.UTF8.GetBytes(text));
        }
        catch (Exception e) when (e is BackgroundError or LaunchError or IOException or UnauthorizedAccessException) { return Failed($"Couldn't plan the run: {e.Message}"); }

        // 3. The agent, without a terminal and without a shell.
        session = plan.SessionID;
        var agent = input.Rule ?? input.File.Handler;
        var minutes = agent.LimitOf(Limit.BackgroundMinutes);
        string output = Path.Combine(dir, "out.json"), errors = Path.Combine(dir, "stderr.txt");
        int? exit;
        try
        {
            using var tree = ProcessTree.Start([.. plan.Command, .. plan.Arguments], plan.Cwd, AgentRun.UserEnvironment(), Path.Combine(dir, "prompt.md"), output, errors);
            job.Started(tree);
            exit = await tree.Wait(TimeSpan.FromMinutes(minutes));
            if (exit is null) job.Stop(BackgroundStatus.TimedOut);
        }
        catch (Exception e) when (e is LaunchError or Win32Exception or IOException or UnauthorizedAccessException) { return Failed($"The agent didn't start: {e.Message}"); }
        if (job.Stopped is { } stop)
            return new(stop, stop == BackgroundStatus.TimedOut ? $"Timed out after {Limit.BackgroundMinutes.Words(minutes)}" : Capitalized(stop.Word), SessionID: session, Head: head);

        try
        {
            if (exit != 0)
            {
                var said = new StringInfo(Text.Trim(Encoding.UTF8.GetString(Files.Read(errors) ?? [])));
                var tail = said.LengthInTextElements > 300 ? said.SubstringByTextElements(said.LengthInTextElements - 300) : said.String;
                return Failed(string.Create(CultureInfo.InvariantCulture, $"The agent exited with status {exit}") + (tail.Length == 0 ? "" : ": " + PromptTemplate.Clean(tail, 300)));
            }
            // 4. Its answer: untrusted input, checked before anything shows it.
            var answer = BackgroundPlanner.Read(input.Action, agent.Agent, Files.Read(output) ?? [], null, plan.SessionID, diff);
            session = answer.SessionID;
            var draft = new BackgroundDraft(input.RunID, input.Action, pr.Id, pr.Repo, pr.Number, pr.Url, PromptTemplate.Clean(pr.Title, 200), pr.AccountID, input.Login, context.Head,
                agent.Agent, answer.SessionID, plan.Cwd, plan.NotCloned, input.Clock.Now, answer.Summary, answer.Verdict, answer.Body, diffCut, context.DiscussionCut);
            try { Files.Write(draftPath, BackgroundDraft.Encode(draft)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Failed($"Couldn't save the draft: {e.Message}"); }
            return new(BackgroundStatus.Done, Draft: draft, SessionID: session, Head: head);
        }
        catch (Exception e) when (e is BackgroundError or IOException or UnauthorizedAccessException) { return Failed(e.Message); }
    }

    /// <summary>What went wrong with GitHub, in the words of Settings, Accounts.</summary>
    internal static string Why(Exception e) => (e as AccountStatusException)?.Status.Word ?? e.Message;

    /// <summary>Swift's `capitalized`: "Review Draft", "Timed Out".</summary>
    internal static string Capitalized(string words) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(words);
}

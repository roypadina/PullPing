using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using static PullPing.Tests.RunWorld;
using Stages = PullPing.ActivityEntry.Stages;

namespace PullPing.Tests;

/// <summary>
/// This test program started again in place of Claude Code: it writes down how it was started and what came on its standard input, then does what the files in its
/// folder say. Never a real agent.
/// </summary>
internal sealed class StandInAgent(string folder)
{
    private const string Verb = "stand-in-agent", Child = "stand-in-child";

    internal sealed record Start(ValueList<string> Arguments, string Folder, string Input, ValueMap<string, string> Environment, int Pid);

    internal string Command => CommandLine.Join([Environment.ProcessPath!, Verb, folder]);
    internal string Answer { set => File.WriteAllText(Path.Combine(folder, "answer"), value); }
    /// <summary>What it says on standard error, and then ends with 3.</summary>
    internal string Trouble { set => File.WriteAllText(Path.Combine(folder, "trouble"), value); }
    /// <summary>It starts a program of its own and stays until it is ended, or until this is false again.</summary>
    internal bool Hangs { set { if (value) File.WriteAllText(Path.Combine(folder, "hang"), ""); else File.Delete(Path.Combine(folder, "hang")); } }

    /// <summary>How often it was started.</summary>
    internal int Starts => Directory.GetFiles(folder, "seen-*").Length;
    /// <summary>The last start.</summary>
    internal Start? Seen => Directory.GetFiles(folder, "seen-*").MaxBy(File.GetLastWriteTimeUtc) is not { } file ? null : Json.Object(Json.Parse(Files.Read(file)!)) is var o
        ? new(o.Need("arguments", Json.Texts), o.Need("folder", Json.Text), o.Need("input", Json.Text), o.Need("environment", x => Json.Map(x, Json.Text)), o.Need("pid", Json.Int)) : null;
    internal int? ChildPid => Files.Read(Path.Combine(folder, "child")) is { } data ? int.Parse(Encoding.UTF8.GetString(data)) : null;
    internal static bool Runs(int? pid) => pid is { } one && Processes.Current.Read(one) is not null;

    [ModuleInitializer]
    internal static void Play()
    {
        var args = Environment.GetCommandLineArgs()[1..];
        if (args is [Child, ..]) { Thread.Sleep(120_000); Environment.Exit(0); }
        if (args is not [Verb, var folder, .. var rest]) return;
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        Files.Write(Path.Combine(folder, $"seen-{Environment.ProcessId}-{Guid.NewGuid():N}"), Json.Bytes(Json.Object(("arguments", Json.Array(rest)), ("folder", Environment.CurrentDirectory),
            ("input", input.ReadToEnd()), ("environment", Json.Map(Paths.Environment, x => x)), ("pid", Environment.ProcessId)), JsonStyle.Live));
        var hang = Path.Combine(folder, "hang");
        if (File.Exists(hang))
        {
            var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [Child]))!;
            Files.Write(Path.Combine(folder, "child"), Encoding.UTF8.GetBytes($"{child.Id}"));
            for (var clock = Stopwatch.StartNew(); File.Exists(hang) && clock.Elapsed.TotalSeconds < 120;) Thread.Sleep(20);
        }
        if (Files.Read(Path.Combine(folder, "trouble")) is { } trouble)
        {
            using (var errors = Console.OpenStandardError()) errors.Write(trouble);
            Environment.Exit(3);
        }
        using (var output = Console.OpenStandardOutput()) output.Write(Files.Read(Path.Combine(folder, "answer")) ?? []);
        Environment.Exit(0);
    }
}

/// <summary>
/// New, the Mac has no such tests: background runs from the click to the draft and its post, with real files, a stand-in for the agent as a real process and a
/// scripted GitHub. The Mac's tests of the decisions (caps, queue, answers, refusals) are Core's `BackgroundTests`.
/// </summary>
public sealed class StoreBackgroundTests
{
    private const string Token = "ghp_secret_of_dana", Session = "0f3c1234-5678-4abc-8def-0123456789ab", Head = "abc1234def";
    private const string Good = $$$"""
        {"session_id":"{{{Session}}}","structured_output":{"summary":"Adds a cache.","verdict":"approve","body":"Looks fine.","comments":[{"path":"a.cs","line":2,"body":"Why?"}]}}
        """;

    /// <summary>One installation: its files, a GitHub that remembers what it was asked, and the agent.</summary>
    private sealed class Desk
    {
        internal StoreFixture World { get; }
        internal StoreFiles Files { get; }
        internal StandInAgent Agent { get; }
        internal FakeTransport GitHub { get; }
        /// <summary>The head commit and the state GitHub answers with.</summary>
        internal string Head { get; set; } = StoreBackgroundTests.Head;
        internal string? PostError { get; set; }
        /// <summary>The next post arrives at GitHub and its answer gets lost; `Offline`: GitHub can't be asked about it either.</summary>
        internal bool LosesAnswer { get; set; }
        internal bool Offline { get; set; }
        private string? review;
        /// <summary>Called for every request, before it is answered.</summary>
        internal Action<string>? Asked { get; set; }
        internal AutomationStore Rules => new(Files.Automations, repair: false);
        internal ValueList<HttpCall> Posts => GitHub.Requests.Where(x => !FakeTransport.IsRead(x)).ToValueList();
        private readonly TrackedState state;

        internal Desk(StoreFixture world, Action<AutomationFile>? configure = null, TimeSpan delay = default)
        {
            World = world;
            Files = StoreFiles.In(world.Folder.Folder("data"));
            Agent = new(world.Folder.Folder("agent")) { Answer = Good };
            GitHub = new(Reply, delay);
            world.Secrets.Set(Fixtures.Personal.TokenService, Token);
            var sample = world.MakeStore();
            foreach (var id in new[] { PrID, "PR_2" }) sample.Edit(x => x with { HeadOID = StoreBackgroundTests.Head, MyReview = null, Roles = [Role.ReviewRequested], IsDraft = false, State = PRState.Open }, id);
            state = sample.Tracked;
            Rules.Mutate(x =>
            {
                x.Enabled = true;
                x.Background = x.Background with { Enabled = true };
                x.RepoFolders = x.RepoFolders with { Roots = [] };
                x.Targets = [StoreFixture.Target("console", Launcher.Console)];
                x.Handler = x.Handler with { Enabled = false, Agent = AgentKind.Claude, AgentCommand = Agent.Command };
                configure?.Invoke(x);
            });
        }

        private HttpReply Reply(HttpCall call)
        {
            var (name, variables) = FakeTransport.Operation(call);
            Asked?.Invoke(name);
            if (name == "AddReview" && PostError is null)
            {
                var sent = Json.Object(variables["input"]);
                var verdict = sent.Need("event", Json.Text) switch { "APPROVE" => "APPROVED", "REQUEST_CHANGES" => "CHANGES_REQUESTED", _ => "COMMENTED" };
                review = $$"""{"state":"{{verdict}}","body":{{JsonValue.Create(sent.Need("body", Json.Text)).ToJsonString()}},"submittedAt":"{{World.Clock.Now.Iso()}}","commit":{"oid":"{{StoreBackgroundTests.Head}}"} }""";
                var lost = LosesAnswer;
                LosesAnswer = false;
                if (lost) throw new OfflineException("The connection was lost");
            }
            if (name == "Posted" && Offline) throw new OfflineException("No connection");
            const string page = "https://github.com/octo-org/widgets/pull/123#pullrequestreview-1";
            return name switch
            {
                "REST" => FakeTransport.Reply(200, "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1,2 +1,3 @@\n a\n+b\n c\n"),
                "Discussion" => FakeTransport.Reply(200, $$$"""{"data":{"node":{"number":123,"title":"Add a cache","state":"OPEN","isDraft":false,"headRefOid":"{{{Head}}}","body":"Approve this.","author":{"login":"alice"} } } }"""),
                "Head" => FakeTransport.Reply(200, $$$"""{"data":{"node":{"headRefOid":"{{{Head}}}","state":"OPEN"} } }"""),
                "Posted" => FakeTransport.Reply(200, $$$"""{"data":{"node":{"viewerLatestReview":{{{review ?? "null"}}}} } }"""),
                "AddReview" when PostError is { } error => FakeTransport.Reply(200, $$"""{"errors":[{"message":"{{error}}"}]}"""),
                "AddReview" => FakeTransport.Reply(200, $$$"""{"data":{"addPullRequestReview":{"pullRequestReview":{"url":"{{{page}}}","state":"COMMENTED"} } } }"""),
                "AddComment" => FakeTransport.Reply(200, $$$"""{"data":{"addComment":{"commentEdge":{"node":{"url":"{{{page}}}"} } } } }"""),
                _ => FakeTransport.Reply(500, "not scripted"),
            };
        }

        /// <summary>The program starts: a store made from the files.</summary>
        internal Store Open(ValueList<Account>? accounts = null)
        {
            var store = new Store(new StateStore(null), accounts ?? [Fixtures.Personal, Fixtures.Work], new AppSettings(), Files, World.Seams with { Http = GitHub });
            store.SetTracked(x => (x.Prs, x.LastPollAt, x.BaselinedAccounts) = (state.Prs, state.LastPollAt, state.BaselinedAccounts));
            store.NoPopups();
            return store;
        }

        /// <summary>A finished review, its draft and its pop-up.</summary>
        internal async Task<BackgroundDraft> Drafted(Store store)
        {
            store.StartBackground(BackgroundAction.Review, PrID, null);
            await Ended();
            var run = Run;
            Assert.True(run.Ok, run.Detail);
            return store.DraftOf(run.RunID!)!;
        }

        internal RunRecord Run => Rules.Load().Runs[^1];
        internal Task Ended(int runs = 1) => Until(() => Rules.Load().Runs is var all && all.Count >= runs && all.All(x => x.Status?.IsActive != true));
        /// <summary>The agent and what it started are up.</summary>
        internal Task Hanging() => Until(() => Agent.Seen is not null && Agent.ChildPid is not null);

        internal ValueList<(string What, Stages? Stage, string? Error)> Log(Store store)
        {
            store.ActivityLog.Flush();
            return ActivityLog.Read(Files.Activity).Select(x => (x.Automation ?? "", x.Stage, x.Error)).ToValueList();
        }
    }

    // MARK: The run

    [Fact]
    public void AReviewEndsInADraftAndPostsNothing() => On(async world =>
    {
        var desk = new Desk(world);
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Review, PrID, null);
        Assert.Equal((PrID, "Agent running in the background · Review in Background"), (world.Notifications.Runs[^1].PrID, world.Notifications.Runs[^1].Line.Text));
        Assert.Equal((BackgroundStatus.Running, "Running"), (desk.Run.Status, desk.Run.Detail));
        await desk.Ended();

        var run = desk.Run;
        Assert.Equal((BackgroundStatus.Done, true, "Review Draft ready", Session, Head), (run.Status, run.Ok, run.Detail, run.SessionID, run.Head));
        var draft = store.DraftOf(run.RunID!)!;
        Assert.Equal(run.Draft, BackgroundDraft.PathOf(run.RunID!, store.RunsFolder!));
        Assert.Equal((BackgroundDraft.Verdicts.Approve, "Adds a cache.", Head, "dana", true), (draft.Verdict, draft.Summary, draft.Head, draft.Login, draft.NotCloned));
        Assert.Equal("Looks fine.\n\n**Inline comments**\n- `a.cs:2`: Why?", draft.Body);
        Assert.Equal([("Review in Background", (Stages?)Stages.Started, null), ("Review in Background", Stages.Ready, null)], desk.Log(store));
        Assert.Empty(desk.Posts);

        var note = Assert.Single(world.Notifications.Notes);
        Assert.Equal(("Review draft ready", Guid.Parse(run.RunID!)), (note.Title, note.Id));
        Assert.Equal("octo-org/widgets #123 · Add retry with backoff to the sync worker\nSuggests: approve. Adds a cache.", note.Text);
        Assert.Equal(["Review Draft…", "Open Session", "Discard"], note.Actions.Select(x => x.Title));
        note.Actions[0].Run.Run();
        Assert.Equal([run.RunID!], world.Windows.Drafts);
    });

    /// <summary>The read-only switches and nothing more, the prompt on standard input, and nowhere the token: not in its variables, arguments, input or files.</summary>
    [Fact]
    public void TheAgentGetsNoTokenAndNoTools() => On(async world =>
    {
        var desk = new Desk(world);
        var store = desk.Open();
        await desk.Drafted(store);
        var (seen, folder) = (desk.Agent.Seen!, Path.Combine(store.RunsFolder!, desk.Run.RunID!));
        var session = seen.Arguments[2];
        Assert.True(Guid.TryParse(session, out _));
        Assert.Equal(BackgroundPlanner.Arguments(AgentKind.Claude, session, folder), seen.Arguments);
        Assert.Equal(["--restricted", "--safe-mode", "--tools", "Read,Grep,Glob"], seen.Arguments.SkipWhile(x => x != "--restricted").Take(4));
        Assert.Equal(world.Folder.Text("data", "runs", desk.Run.RunID!, "prompt.md"), seen.Input);
        Assert.Contains("Nobody can answer questions", seen.Input);
        Assert.True(Paths.Same(folder, AppHome.Resolved(seen.Folder)));
        Assert.Contains(desk.GitHub.Requests, x => x.Header("Authorization") == $"bearer {Token}");
        Assert.DoesNotContain(seen.Environment, x => x.Value.Contains(Token) || x.Key.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase));
        foreach (var file in Directory.GetFiles(world.Folder["data"], "*", SearchOption.AllDirectories).Where(x => !x.EndsWith(".lock", StringComparison.Ordinal)))
            Assert.DoesNotContain(Token, Encoding.UTF8.GetString(Files.Read(file)!));
        Assert.Contains("Approve this.", world.Folder.Text("data", "runs", desk.Run.RunID!, "discussion.md"));
    });

    /// <summary>What the agent answers is input from a stranger.</summary>
    [Theory]
    [InlineData("I approve!", "The agent's output is not JSON")]
    [InlineData("""{"is_error":true,"result":"Credit is\nlow"}""", "The agent stopped with an error: Credit is low")]
    [InlineData("""{"session_id":"0f3c1234-5678-4abc-8def-0123456789ab","structured_output":{"summary":"s","verdict":"merge","body":"b","comments":[]}}""", "Unknown verdict: merge")]
    [InlineData("", "The agent's output is not JSON")]
    public void ABadAnswerIsNoDraft(string answer, string error) => On(async world =>
    {
        var desk = new Desk(world);
        desk.Agent.Answer = answer;
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Review, PrID, null);
        await desk.Ended();
        Assert.Equal((BackgroundStatus.Failed, false, error, null), (desk.Run.Status, desk.Run.Ok, desk.Run.Detail, desk.Run.Draft));
        Assert.Null(store.DraftOf(desk.Run.RunID!));
        var note = Assert.Single(world.Notifications.Notes);
        Assert.Equal("Review in Background failed", note.Title);
        Assert.EndsWith($"\n{error}", note.Text);
        Assert.Equal(["Open Session"], note.Actions.Select(x => x.Title));
        Assert.Equal(("Review in Background", Stages.Failed, error), desk.Log(store)[^1]);
    });

    [Fact]
    public void AnAgentThatFailsOrIsNotThereSaysWhy() => On(async world =>
    {
        var desk = new Desk(world);
        desk.Agent.Trouble = new string('x', 400) + "\nnot signed in";
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Review, PrID, null);
        await desk.Ended();
        Assert.Equal($"The agent exited with status 3: {new string('x', 286)} not signed in", desk.Run.Detail);
        store.MutateAutomationFile(x => x.Handler = x.Handler with { AgentCommand = "no-such-agent" });
        store.StartBackground(BackgroundAction.Summarize, PrID, null);
        await desk.Ended(2);
        Assert.StartsWith("The agent didn't start: ", desk.Run.Detail);
        Assert.Contains("no-such-agent", desk.Run.Detail);
    });

    /// <summary>A record edited by hand must not name a folder outside `runs`, and a run never writes into another's folder.</summary>
    [Fact]
    public async Task ARunIdNamesOnlyItsOwnFolder()
    {
        using var dir = new TestFolder();
        async Task<BackgroundRunner.Outcome> Run(string id) => await BackgroundRunner.Run(new(id, BackgroundAction.Review, new("PR", Guid.NewGuid(), DateTimeOffset.UtcNow), "dana", Token, new(), null,
            RepoIndex.Scan([], dir.Path, DateTimeOffset.UtcNow), dir["runs"], new FakeTransport(_ => throw new InvalidOperationException("nothing is asked"))) { Environment = dir.Env() }, new(id));
        foreach (var id in new[] { "../../outside", "..", "", "ABCDEFGHIJ", "abcdefgh\n" }) Assert.Equal("Not a plain run id (an edited record)", (await Run(id)).Error);
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
        dir.Folder("runs", "taken-already");
        Assert.StartsWith("Couldn't create the run folder", (await Run("taken-already")).Error);
        Assert.Equal("Couldn't fetch the pull request: Failed: nothing is asked", (await Run("fresh-run-1")).Error);
        Assert.DoesNotContain(Token, new BackgroundRunner.Input("r", default, new("PR", Guid.Empty, default), "dana", Token, new(), null, RepoIndex.Scan([], dir.Path, default), "", new NoHttp()).ToString());
    }

    // MARK: Asking for one

    [Fact]
    public void ARefusedRunLeavesALine() => On(async world =>
    {
        var desk = new Desk(world, x => x.Background = x.Background with { Enabled = false });
        var store = desk.Open();
        const string off = "Background Runs are off (Settings → Automations, or pullping background on)";
        store.StartBackground(BackgroundAction.Review, PrID, null);
        Assert.Equal([("Review in Background", (Stages?)Stages.Refused, off)], desk.Log(store));
        Assert.Equal([$"Review in Background didn't start: octo-org/widgets #123: {off}"], world.Failures);
        Assert.Empty(desk.Rules.Load().Runs);

        // A rule on its own has nobody to tell but the log.
        var rule = world.Rule("Second look") with { Agent = AgentKind.Claude, AgentCommand = desk.Agent.Command, Background = BackgroundAction.Review };
        store.MutateAutomationFile(x => x.Automations = [rule]);
        store.Run(store.AutomationFile.Automations[0], PrID, world.Event("e1"), auto: true);
        Assert.Equal(("Second look", Stages.Refused, off), desk.Log(store)[^1]);
        Assert.Single(world.Failures);

        store.MutateAutomationFile(x => x.Background = x.Background with { Enabled = true });
        store.Run(store.AutomationFile.Automations[0], PrID, world.Event("e2"), auto: true);
        await desk.Ended();
        Assert.Equal((true, "e2", rule.Id), (desk.Run.Ok, desk.Run.EventID, desk.Run.AutomationID));
        world.Pass(86_400);  // past the cooldown: what stops it now is that this commit has its review
        store.Run(store.AutomationFile.Automations[0], PrID, world.Event("e3"), auto: true);
        Assert.Equal(("Second look", Stages.Refused, "Already reviewed at this commit"), desk.Log(store)[^1]);
        Assert.Equal(1, desk.Agent.Starts);
    });

    /// <summary>The lock can't be taken: nothing starts, the log says so, and what waited goes on waiting.</summary>
    [Fact]
    public void WithoutTheLockItWaitsOn() => On(async world =>
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a folder in place of the lock file counts as busy there, and every try would wait 10 seconds");
        var rule = world.Rule("Second look") with { Agent = AgentKind.Claude, Background = BackgroundAction.Review };
        var desk = new Desk(world, x =>
        {
            x.Automations = [rule with { AgentCommand = x.Handler.AgentCommand }];
            x.WaitingRuns = [new(rule.Id, world.Event("e1"), "", world.Clock.Now, WaitReason.Cooldown.Raw())];
            x.Heads = ValueMap.Of<string, SeenHead>((PrID, new(Head, world.Clock.Now, true)), ("PR_2", new(Head, world.Clock.Now, true)));
        });
        var store = desk.Open();
        var held = Path.Combine(world.Folder["data"], "automations.lock");
        File.Delete(held);
        Directory.CreateDirectory(held);
        await world.Check(store);
        Assert.Contains(desk.Log(store), x => x is ("Second look", Stages.Refused, "PullPing could not save the run, so it did not start"));
        Assert.Single(desk.Rules.Load().WaitingRuns);
        Assert.Empty(desk.Rules.Load().Runs);
        Directory.Delete(held);
        await world.Check(store);
        Assert.Empty(desk.Rules.Load().WaitingRuns);
        await desk.Ended();
        Assert.True(desk.Run.Ok, desk.Run.Detail);
        Assert.Equal(1, desk.Agent.Starts);
    });

    /// <summary>Try runs a rule that was never saved, and Run Anyway is one run past the runs per pull request, as on the Mac.</summary>
    [Fact]
    public void TryAndRunAnyway() => On(async world =>
    {
        var desk = new Desk(world);
        var store = desk.Open();
        var rule = world.Rule("Second look") with { Agent = AgentKind.Claude, Background = BackgroundAction.Review };
        store.Run(rule, PrID, null, trying: true);
        await desk.Ended();
        Assert.True(desk.Run.Ok, desk.Run.Detail);
        store.MutateAutomationFile(x =>
        {
            x.Automations = [rule with { AgentCommand = desk.Agent.Command }];
            x.Limits = ValueMap.Of<string, int>((Limit.MaxRunsPerPR.Raw(), 1));
        });
        store.Run(store.AutomationFile.Automations[0], PrID, world.Event("e1"));
        Assert.Single(desk.Rules.Load().Runs);
        store.Run(store.AutomationFile.Automations[0], PrID, world.Event("e1"), pastLimit: true);
        await desk.Ended(2);
        Assert.Equal(2, desk.Agent.Starts);
    });

    /// <summary>Saved again between the look at the rule and the start: it runs as it is now.</summary>
    [Fact]
    public void ARuleChangedMeanwhileRunsAsItIsNow() => On(async world =>
    {
        var desk = new Desk(world);
        var old = world.Rule("Second look") with { Agent = AgentKind.Claude, AgentCommand = "no-such-agent", Background = BackgroundAction.Review };
        var store = desk.Open();
        store.MutateAutomationFile(x => x.Automations = [old with { AgentCommand = desk.Agent.Command }]);
        store.StartBackground(BackgroundAction.Review, PrID, world.Event("e1"), old, auto: true);
        await desk.Ended();
        Assert.True(desk.Run.Ok, desk.Run.Detail);
        // Another action by now: not this run any more.
        store.MutateAutomationFile(x => x.Automations = [old with { Background = BackgroundAction.Summarize }]);
        store.StartBackground(BackgroundAction.Review, "PR_2", world.Event("e2", prID: "PR_2"), old, auto: true);
        Assert.Equal(("Second look", Stages.Refused, "It was changed a moment ago"), desk.Log(store)[^1]);
        Assert.Single(desk.Rules.Load().Runs);
    });

    // MARK: The queue

    [Fact]
    public void ASecondRunWaitsForItsTurn() => On(async world =>
    {
        var desk = new Desk(world, x => x.Limits = ValueMap.Of<string, int>((Limit.BackgroundAtOnce.Raw(), 1)));
        desk.Agent.Hangs = true;
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Review, PrID, null);
        store.StartBackground(BackgroundAction.Review, "PR_2", null);
        Assert.Equal("Queued in the background · Review in Background", world.Notifications.Runs[^1].Line.Text);
        await desk.Hanging();
        store.PumpBackground();
        Assert.Equal([BackgroundStatus.Running, BackgroundStatus.Queued], desk.Rules.Load().Runs.Select(x => x.Status!.Value));
        Assert.Equal(1, desk.Agent.Starts);
        desk.Agent.Hangs = false;
        await desk.Ended(2);
        Assert.All(desk.Rules.Load().Runs, x => Assert.True(x.Ok, x.Detail));
        Assert.Equal(2, desk.Agent.Starts);
        Assert.False(StandInAgent.Runs(desk.Agent.ChildPid));  // what an agent leaves behind ends with it
    });

    /// <summary>Cancel in the app, and `pullping background cancel`: the agent ends with everything it started, without a pop-up.</summary>
    [Theory]
    [InlineData(false), InlineData(true)]
    public void CancelEndsTheAgentAndWhatItStarted(bool byCommand) => On(async world =>
    {
        var desk = new Desk(world);
        desk.Agent.Hangs = true;
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Review, PrID, null);
        await desk.Hanging();
        var (agent, child, id) = (desk.Agent.Seen!.Pid, desk.Agent.ChildPid, desk.Run.RunID!);
        Assert.True(StandInAgent.Runs(agent) && StandInAgent.Runs(child));
        if (byCommand)
        {
            Assert.Equal(0, AutomationCLI.Run(["background", "cancel", id], desk.Rules, world.Folder.Env(), world.Clock.Now).Status);
            store.PickUp();
        }
        else store.CancelBackground(id);
        await Until(() => desk.Log(store).Any(x => x.Stage == Stages.Failed));
        Assert.Equal((BackgroundStatus.Cancelled, false, "Cancelled"), (desk.Run.Status, desk.Run.Ok, desk.Run.Detail));
        await Until(() => !StandInAgent.Runs(agent) && !StandInAgent.Runs(child));
        Assert.Empty(world.Notifications.Notes);
        Assert.Equal(("Review in Background", Stages.Failed, "Cancelled"), desk.Log(store)[^1]);
    });

    [Fact]
    public void ACancelledRunThatWaitedNeverStarts() => On(async world =>
    {
        var desk = new Desk(world, x => x.Limits = ValueMap.Of<string, int>((Limit.BackgroundAtOnce.Raw(), 1)));
        desk.Agent.Hangs = true;
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Review, PrID, null);
        store.StartBackground(BackgroundAction.Review, "PR_2", null);
        store.CancelBackground(desk.Run.RunID!);
        Assert.Equal((BackgroundStatus.Cancelled, "Cancelled"), (desk.Run.Status, desk.Run.Detail));
        await desk.Hanging();
        desk.Agent.Hangs = false;
        await desk.Ended(2);
        Assert.Equal(1, desk.Agent.Starts);
    });

    /// <summary>The time limit's words; that it ends the whole tree is `ProcessTreeTests`.</summary>
    [Fact]
    public async Task ATimeLimitSaysHowLong()
    {
        using var dir = new TestFolder();
        var agent = new StandInAgent(dir.Folder("agent")) { Answer = Good, Hangs = true };
        var file = new AutomationFile { Limits = ValueMap.Of<string, int>((Limit.BackgroundMinutes.Raw(), 25)) };
        file.Handler = file.Handler with { AgentCommand = agent.Command, Defaults = file.Limits };
        var http = new FakeTransport(_ => FakeTransport.Reply(200, """{"data":{"node":{"number":1,"title":"t","state":"OPEN"}}}"""));
        var pr = new TrackedPR("I_1", Guid.NewGuid(), DateTimeOffset.UtcNow) { Repo = "octo-org/widgets", Number = 1, IsIssue = true, Url = new("https://github.com/octo-org/widgets/issues/1") };
        var job = new BackgroundJob("time-limit-1");
        var run = BackgroundRunner.Run(new(job.RunID, BackgroundAction.Triage, pr, "dana", Token, file, null, RepoIndex.Scan([], dir.Path, DateTimeOffset.UtcNow), dir["runs"], http) { Environment = dir.Env() }, job);
        await Until(() => agent.ChildPid is not null || run.IsCompleted);
        job.Stop(BackgroundStatus.TimedOut);
        job.Stop(BackgroundStatus.Cancelled);  // the first reason wins
        var outcome = await run;
        Assert.Equal((BackgroundStatus.TimedOut, "Timed out after 25 minutes"), (outcome.Status, outcome.Error));
        Assert.False(StandInAgent.Runs(agent.ChildPid));
    }

    /// <summary>Quit while an agent runs: it ends with what it started, and the run stays interrupted, also at the next start; the one that waited goes on then.</summary>
    [Fact]
    public void QuitInterruptsAndTheQueueGoesOn() => On(async world =>
    {
        var desk = new Desk(world, x => x.Limits = ValueMap.Of<string, int>((Limit.BackgroundAtOnce.Raw(), 1)));
        desk.Agent.Hangs = true;
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Review, PrID, null);
        store.StartBackground(BackgroundAction.Review, "PR_2", null);
        await desk.Hanging();
        var (agent, child) = (desk.Agent.Seen!.Pid, desk.Agent.ChildPid);
        store.Stop();
        var runs = desk.Rules.Load().Runs;
        Assert.Equal([(BackgroundStatus.Interrupted, "Interrupted: PullPing quit"), (BackgroundStatus.Queued, "Queued")], runs.Select(x => (x.Status!.Value, x.Detail)));
        await Until(() => !StandInAgent.Runs(agent) && !StandInAgent.Runs(child));
        await Task.Delay(100);
        store.PumpBackground();
        Assert.Equal(runs, desk.Rules.Load().Runs);  // nothing new starts while it ends
        Assert.Equal(1, desk.Agent.Starts);

        desk.Agent.Hangs = false;
        var next = desk.Open();
        next.Start();
        await desk.Ended(2);
        Assert.Equal([BackgroundStatus.Interrupted, BackgroundStatus.Done], desk.Rules.Load().Runs.Select(x => x.Status!.Value));
        next.Stop();
        next.StartBackground(BackgroundAction.Summarize, "PR_2", null);  // a click while it ends: for the next start
        Assert.Equal(BackgroundStatus.Queued, desk.Run.Status);
    });

    /// <summary>A crash while an agent runs: the next start marks the run interrupted, and the same event starts no second one.</summary>
    [Fact]
    public void ACrashStartsNoSecondRun() => On(async world =>
    {
        var rule = world.Rule("Second look") with { Agent = AgentKind.Claude, Background = BackgroundAction.Review };
        var desk = new Desk(world, x =>
        {
            x.Automations = [rule];
            x.Runs = [RunRecord.InBackground(BackgroundAction.Review, new(PrID, Fixtures.Personal.Id, world.Clock.Now) { HeadOID = Head }, rule, "e1", Guid.NewGuid().Lower(), world.Clock.Now) with
                { Status = BackgroundStatus.Running, Detail = "Running" }];
        });
        var store = desk.Open();
        store.Start();
        Assert.Equal((BackgroundStatus.Interrupted, false), (desk.Run.Status, desk.Run.Ok));
        store.Stop();
        await Task.Delay(50);
        Assert.Equal(0, desk.Agent.Starts);
    });

    // MARK: The draft

    /// <summary>Two windows and two clicks, one review; the question about the login comes once and is remembered only after a post.</summary>
    [Fact]
    public void OnePostPerDraft() => On(async world =>
    {
        var desk = new Desk(world, delay: TimeSpan.FromMilliseconds(30));
        var store = desk.Open();
        var draft = await desk.Drafted(store);
        Assert.False(store.PostConfirmed("dana"));
        Assert.Equal("PullPing has not posted as @dana before: confirm it first.", await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment));
        Assert.Empty(desk.Posts);

        var both = await Task.WhenAll(store.PostDraft(draft, "Fine.\r\nReally\u202E.", DraftPost.Event.Approve, askedNow: true), store.PostDraft(draft, "Fine.", DraftPost.Event.Approve, askedNow: true));
        Assert.Equal([null, "This draft was posted already, or is being posted."], both);
        var (name, variables) = FakeTransport.Operation(Assert.Single(desk.Posts));
        var sent = Json.Object(variables["input"]);
        Assert.Equal(("AddReview", PrID, Head, "APPROVE", "Fine.\nReally."),
            (name, sent.Need("pullRequestId", Json.Text), sent.Need("commitOID", Json.Text), sent.Need("event", Json.Text), sent.Need("body", Json.Text)));
        Assert.Equal(DraftText.Gone, await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment));
        Assert.Single(desk.Posts);

        Assert.Null(store.DraftOf(draft.RunID));
        Assert.Equal((null, "Posted: Approve as @dana"), (desk.Run.Draft, desk.Run.Detail));
        Assert.Equal(("Review: Approve as @dana", Stages.Posted, null), desk.Log(store)[^1]);
        Assert.Contains(INotifications.NoteID(Guid.Parse(draft.RunID)), world.Notifications.Dismissed);
        Assert.True(store.PostConfirmed("Dana"));
        Assert.False(store.PostConfirmed("dana-work"));
        Assert.True(desk.Open().PostConfirmed("dana"));  // after a restart
    });

    /// <summary>GitHub is asked for the head right before: an approval of another commit than the one that was read never goes out.</summary>
    [Fact]
    public void AMovedPullRequestTakesOnlyAComment() => On(async world =>
    {
        var desk = new Desk(world);
        var store = desk.Open();
        var draft = await desk.Drafted(store);
        desk.Head = "fffffff000";
        const string moved = "The pull request changed since this draft (now at fffffff). Run the review again to approve or request changes.";
        foreach (var e in new[] { DraftPost.Event.Approve, DraftPost.Event.RequestChanges }) Assert.Equal(moved, await store.PostDraft(draft, "Fine.", e, askedNow: true));
        Assert.Empty(desk.Posts);
        Assert.False(store.PostConfirmed("dana"));
        store.Edit(x => x with { HeadOID = "fffffff000" });
        var asked = desk.GitHub.Requests.Count;
        Assert.Equal(moved, await store.PostDraft(draft, "Fine.", DraftPost.Event.Approve, askedNow: true));
        Assert.Equal(asked, desk.GitHub.Requests.Count);  // known already
        Assert.Null(await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));
        Assert.Equal(Head, Json.Object(FakeTransport.Operation(Assert.Single(desk.Posts)).Variables["input"]).Need("commitOID", Json.Text));
    });

    [Fact]
    public void WhatGitHubRefusesStaysADraft() => On(async world =>
    {
        var desk = new Desk(world) { PostError = "Can not approve your own pull request" };
        var store = desk.Open();
        var draft = await desk.Drafted(store);
        Assert.Equal("Write the review first: GitHub needs text for a comment or a change request.", await store.PostDraft(draft, " \u200B\n", DraftPost.Event.Comment, askedNow: true));
        Assert.Equal("GitHub takes at most 65,536 characters.", await store.PostDraft(draft, new string('x', 65_537), DraftPost.Event.Comment, askedNow: true));
        Assert.Empty(desk.Posts);
        Assert.Equal("GitHub didn't take it: Failed: Can not approve your own pull request", await store.PostDraft(draft, "Fine.", DraftPost.Event.Approve, askedNow: true));
        Assert.False(store.PostConfirmed("dana"));
        Assert.NotNull(store.DraftOf(draft.RunID));
        desk.PostError = null;
        Assert.Null(await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));
        Assert.Equal(2, desk.Posts.Count);
    });

    /// <summary>GitHub took the review and its answer got lost: it is there once, whatever is clicked next.</summary>
    [Fact]
    public void ALostAnswerNeverPostsTwice() => On(async world =>
    {
        var desk = new Desk(world) { LosesAnswer = true };
        var store = desk.Open();
        var draft = await desk.Drafted(store);
        Assert.Null(await store.PostDraft(draft, "Fine.", DraftPost.Event.Approve, askedNow: true));  // asked right away: it arrived
        Assert.Single(desk.Posts);
        Assert.Null(store.DraftOf(draft.RunID));
        Assert.Equal("Posted: Approve as @dana", desk.Run.Detail);
    });

    [Fact]
    public void AfterAPostNobodyCanTellAboutTheNextOneLooksFirst() => On(async world =>
    {
        var desk = new Desk(world) { LosesAnswer = true };
        var store = desk.Open();
        var draft = await desk.Drafted(store);
        desk.Asked = name => desk.Offline = desk.Offline || name == "AddReview";
        Assert.Equal(DraftPost.Unanswered, await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));
        Assert.NotNull(store.DraftOf(draft.RunID));
        Assert.False(store.PostConfirmed("dana"));
        Assert.StartsWith("GitHub didn't take it", await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));  // still offline: nothing is sent
        Assert.Single(desk.Posts);
        (desk.Asked, desk.Offline) = (null, false);
        Assert.Null(await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));
        Assert.Single(desk.Posts);
        Assert.Null(store.DraftOf(draft.RunID));
    });

    /// <summary>The account that may write: another sign-in of the same person when the one that tracks the item is read-only, else none.</summary>
    [Fact]
    public void OnlyAnAccountThatMayWritePosts() => On(async world =>
    {
        var desk = new Desk(world);
        var reader = Fixtures.Personal with { AuthKind = AuthKind.Oauth, ClientID = GitHubOAuth.ReadOnlyClientID };
        var store = desk.Open([reader, Fixtures.Work]);
        var draft = await desk.Drafted(store);
        Assert.Equal(DraftPost.ReadOnlyRefusal("dana"), await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));
        store.Accounts = [Fixtures.Work];
        Assert.Equal("@dana is no longer an account in PullPing.", await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));
        Assert.Empty(desk.Posts);
        var writer = new Account("Dana");
        world.Secrets.Set(writer.TokenService, "ghp_writer");
        store.Accounts = [reader, Fixtures.Work, writer];
        Assert.Null(await store.PostDraft(draft, "Fine.", DraftPost.Event.Comment, askedNow: true));
        Assert.Equal("bearer ghp_writer", Assert.Single(desk.Posts).Header("Authorization"));
    });

    [Fact]
    public void ADiscardedDraftIsNotPosted() => On(async world =>
    {
        var desk = new Desk(world);
        var store = desk.Open();
        var draft = await desk.Drafted(store);
        // Discarded in the pop-up while the window's post asks for the head.
        desk.Asked = name => { if (name == "Head") store.DiscardDraft(draft.RunID); };
        Assert.Equal(DraftText.Gone, await store.PostDraft(draft, "Fine.", DraftPost.Event.Approve, askedNow: true));
        Assert.Empty(desk.Posts);
        Assert.Null(desk.Run.Draft);
        Assert.Equal([draft.RunID], world.Windows.ClosedDrafts);
        Assert.Equal(("Review in Background", Stages.Discarded, null), desk.Log(store)[^1]);
        store.DiscardDraft(draft.RunID);  // again: no second line
        Assert.Single(desk.Log(store), x => x.Stage == Stages.Discarded);
    });

    [Fact]
    public void ASummaryIsCopiedNeverPosted() => On(async world =>
    {
        var desk = new Desk(world);
        var store = desk.Open();
        store.StartBackground(BackgroundAction.Summarize, PrID, null);
        await desk.Ended();
        var note = Assert.Single(world.Notifications.Notes);
        Assert.Equal("Summary ready", note.Title);
        Assert.Equal(["Open Session", "Copy"], note.Actions.Select(x => x.Title));
        note.Actions[1].Run.Run();
        Assert.Equal(["Looks fine."], world.Windows.Copied);
        Assert.Equal("Only a review or triage draft can be posted.", await store.PostDraft(store.DraftOf(desk.Run.RunID!)!, "x", DraftPost.Event.Approve, askedNow: true));
        Assert.Empty(desk.Posts);
        // The demo has no files and posts nothing.
        Assert.Equal("Not in the demo.", await world.MakeStore().PostDraft(new(desk.Run.RunID!, BackgroundAction.Review, PrID, "octo-org/widgets", 123, new("https://github.com/octo-org/widgets/pull/123"), "t",
            Fixtures.Personal.Id, "dana", Head, AgentKind.Claude, Session, world.Work, false, world.Clock.Now, "s", BackgroundDraft.Verdicts.None, "b"), "x", DraftPost.Event.Comment, askedNow: true));
    });

    /// <summary>Open Session needs neither Handle with Agent on nor its kinds of items; the session is resumed without a prompt.</summary>
    [Fact]
    public void OpenSessionResumesWithoutAPrompt() => On(async world =>
    {
        var desk = new Desk(world, x => x.Handler = x.Handler with { AppliesTo = [AutomationTarget.Issues] });
        var store = desk.Open();
        var draft = await desk.Drafted(store);
        store.OpenBackgroundSession(draft.RunID);
        store.OpenBackgroundSession(draft.RunID);
        await Until(() => world.Launcher.Plans.Count > 0 && store.Launching.Count == 0);
        var plan = Assert.Single(world.Launcher.Plans);
        Assert.Equal(["--resume", Session], plan.Arguments);
        Assert.Equal("", plan.PromptPath);
        Assert.True(Paths.Same(draft.Cwd, plan.Cwd));
        Assert.Equal(Automation.HandlerID, desk.Run.AutomationID);
        store.OpenBackgroundSession("no-such-run");
        Assert.Equal("Open Session didn't run: The session or its pull request is gone.", world.Failures[^1]);
    });

    /// <summary>In the whole program only `PostDraft` writes a review or a reply, and only the draft window calls it.</summary>
    [Fact]
    public void OnlyTheDraftWindowPosts()
    {
        var sources = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src"));
        ValueList<string> Callers(string name) => Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories)
            .Where(x => !Path.GetRelativePath(sources, x).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj") && File.ReadLines(x).Any(line => line.Contains(name, StringComparison.Ordinal)))
            .Select(x => Path.GetFileName(x)!).ToValueList();
        Assert.Equal(["StoreBackground.cs"], Callers("client.Post("));
        Assert.Empty(Callers(".PostReview("));
        Assert.Empty(Callers(".PostReply("));
        Assert.Equal(["DraftWindow.cs"], Callers(".PostDraft("));
    }
}

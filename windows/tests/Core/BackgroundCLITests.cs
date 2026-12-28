using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class BackgroundCLITests : IDisposable
{
    private readonly TestFolder dir = new();
    private readonly AutomationStore store;
    public BackgroundCLITests() => store = new(dir["automations.json"]);
    public void Dispose() => dir.Dispose();

    private Dictionary<string, string> Env(params (string, string)[] extra) =>
        dir.Env([("PWD", dir.Path), ("PULLPING_ACTIVITY", dir["activity.jsonl"]), .. extra]);

    private static TrackedState Tracked
    {
        get
        {
            var state = new TrackedState();
            foreach (var (id, number, mine) in new[] { ("PR_7", 7, false), ("PR_8", 8, true) })
            {
                var pr = new TrackedPR(id, Guid.NewGuid(), T0)
                {
                    Repo = "octo-org/widgets", Number = number, Url = new($"https://github.com/octo-org/widgets/pull/{number}"),
                    Title = "Add cache", HeadOID = "abc1234", Roles = mine ? [Role.Author] : [],
                };
                state.Prs = state.Prs.SetItem(id, pr);
            }
            var issue = new TrackedPR("I_9", Guid.NewGuid(), T0)
            {
                Repo = "octo-org/widgets", Number = 9, Url = new("https://github.com/octo-org/widgets/issues/9"),
                Title = "Crash", IsIssue = true, Watched = true,
            };
            state.Prs = state.Prs.SetItem(issue.Id, issue);
            return state;
        }
    }

    private CliResult Run(params string[] line) => AutomationCLI.Run(line, store, Env(), T0, state: () => Tracked);
    private ValueList<RunRecord> Runs => store.Load().Runs;

    [Fact]
    public void TestSwitchAndCap()
    {
        Assert.Equal("Background runs: off · 0 of 20 in the last 24 hours · 0 running, 0 waiting", Run("background", "status").Output);
        Assert.Equal("Background runs: on · 0 of 20 in the last 24 hours · 0 running, 0 waiting", Run("background", "on").Output);
        Assert.Equal("Background runs: on · 0 of 5 in the last 24 hours · 0 running, 0 waiting", Run("background", "set", "--daily-cap", "5").Output);
        Assert.Equal(2, Run("background", "set", "--daily-cap", "0").Status);
        Assert.Equal(2, Run("background", "set").Status);
        Assert.Contains("\"dailyCap\" : 5", Run("background", "status", "--json").Output);
        Assert.Equal("", store.Load().Background.TurnedOnBy);
        Assert.Equal(0, Run("background", "off").Status);
        Assert.False(store.Load().Background.Enabled);
        Assert.Null(store.Load().Background.TurnedOnBy);
        AutomationCLI.Run(["background", "on"], store, Env(("CLAUDE_CODE_SESSION_ID", "1a2b3c4d-session")), T0);
        Assert.Equal("1a2b3c4d-session", store.Load().Background.TurnedOnBy);
        store.Mutate(f => f.Background = f.Background with { TurnedOnBy = null });
        Run("background", "on");
        Assert.Null(store.Load().Background.TurnedOnBy);
        var line = ActivityEntry.OfSetting("Background Runs", "Turned on", "1a2b", T0);
        Assert.Equal(["Turned on", "OK", "From the command line (by 1a2b)"], new[] { line.What, line.Outcome, line.Summary });
    }

    [Fact]
    public void TestRunQueuesAndRefuses()
    {
        var off = Run("background", "run", "review", "--pr", "octo-org/widgets#7");
        Assert.Equal(1, off.Status);
        Assert.Equal("pullping: Background Runs are off (Settings → Automations, or pullping background on)", off.Error);
        Run("background", "on");
        var queued = Run("background", "run", "review", "--pr", "https://github.com/octo-org/widgets/pull/7");
        Assert.True(queued.Status == 0, queued.Error);
        var record = Assert.IsType<RunRecord>(Runs.LastOrDefault());
        Assert.Equal(BackgroundStatus.Queued, record.Status);
        Assert.Equal(BackgroundAction.Review, record.Background);
        Assert.Equal(Automation.BackgroundID, record.AutomationID);
        Assert.Equal("abc1234", record.Head);
        var id = Assert.IsType<string>(record.RunID);
        Assert.Equal($"Queued Review in Background · octo-org/widgets #7 (run {id[..8]}). PullPing starts it within 30 seconds; pullping background list shows it, pullping drafts shows the result.", queued.Output);
        Assert.Equal("pullping: Review in Background is already running on this pull request", Run("background", "run", "review", "--pr", "octo-org/widgets#7").Error);
        Assert.Equal("pullping: Review in Background is for others' pull requests", Run("background", "run", "review", "--pr", "octo-org/widgets#8").Error);
        Assert.Equal(0, Run("background", "run", "summarize", "--pr", "octo-org/widgets#8").Status);
        Assert.Equal("pullping: PullPing is not tracking octo-org/widgets #99 yet", Run("background", "run", "review", "--pr", "octo-org/widgets#99").Error);
        Assert.Equal(2, Run("background", "run", "explain", "--pr", "octo-org/widgets#7").Status);
        Assert.Equal(2, Run("background", "run", "review").Status);
        Assert.Contains($"queued       {id[..8]}  Review in Background · octo-org/widgets #7", Run("background", "list").Output);
        Assert.Equal("Cancelled Review in Background · octo-org/widgets #7.", Run("background", "cancel", id[..6]).Output);
        Assert.Equal(BackgroundStatus.Cancelled, Runs.FirstOrDefault(r => r.RunID == id)?.Status);
        Assert.Equal("pullping: Review in Background · octo-org/widgets #7 is cancelled already", Run("background", "cancel", id[..6]).Error);
        Assert.Equal(1, Run("background", "cancel", "zzzz").Status);
        Assert.Equal(2, Run("background", "cancel", "ab").Status);
        Assert.Equal(0, Run("handler", "set", "--agent", "codex").Status);
        var count = Runs.Count;
        string[] line = ["background", "run", "summarize", "--pr", "octo-org/widgets#7"];
        foreach (var args in new[] { line, [.. line, "--dry-run"] })
            Assert.Equal("pullping: Background runs need Claude Code for now", Run(args).Error);
        Assert.Equal(count, Runs.Count);
    }

    [Fact]
    public void TestTriage()
    {
        Run("background", "on");
        Assert.Equal("pullping: Triage in Background is for issues and discussions", Run("background", "run", "triage", "--pr", "octo-org/widgets#7").Error);
        Assert.Equal("pullping: Review in Background is for pull requests", Run("background", "run", "review", "--pr", "octo-org/widgets#9").Error);
        var dry = Run("background", "run", "triage", "--pr", "octo-org/widgets#9", "--dry-run");
        Assert.True(dry.Status == 0, dry.Error);
        Assert.Contains("  You run unattended on issue octo-org/widgets #9", dry.Output);
        Assert.DoesNotContain("diff.patch", dry.Output);
        var queued = Run("background", "run", "triage", "--pr", "octo-org/widgets#9");
        Assert.True(queued.Status == 0, queued.Error);
        Assert.Equal(BackgroundAction.Triage, Runs.LastOrDefault()?.Background);
        Assert.Equal("", Runs.LastOrDefault()?.Head);
        Assert.Equal("pullping: run takes review, summarize or triage\nRun `pullping background --help` for usage.",
            Run("background", "run", "bogus", "--pr", "octo-org/widgets#9").Error);
        var added = Run("rule", "add", "--name", "Triage new issues", "--on", "issueOpened", "--background", "triage");
        Assert.True(added.Status == 0, added.Error);
        Assert.Equal(BackgroundAction.Triage, store.Load().Automations.LastOrDefault()?.Background);
        Assert.Contains("→ claude triages in the background (a draft), ask", added.Output);
        Assert.StartsWith("pullping: --background must be review, summarize, triage or off",
            Run("rule", "add", "--name", "x", "--on", "comment", "--background", "post").Error);
        Assert.Contains("pullping background run review|summarize|triage --pr", Run("background", "--help").Output);
    }

    [Fact]
    public void TestDryRunWritesNothing()
    {
        Run("background", "on");
        var result = Run("background", "run", "review", "--pr", "octo-org/widgets#7", "--dry-run");
        Assert.True(result.Status == 0, result.Error);
        Assert.Contains("(not cloned here: the diff and discussion only)", result.Output);
        var command = Assert.Single(result.Output.Split('\n'), line => line.StartsWith("command ", StringComparison.Ordinal));
        var args = CommandLine.Split(command["command".Length..].Trim());
        Assert.Equal("claude", Path.GetFileNameWithoutExtension(args[0]));
        Assert.Equal(["-p", "--session-id"], args.Skip(1).Take(2));
        Assert.Contains("--restricted --safe-mode --tools Read,Grep,Glob --disallowedTools mcp__* --strict-mcp-config",
            string.Join(" ", args));
        Assert.Contains("  You run unattended on octo-org/widgets #7", result.Output);
        Assert.Contains(Scenario.Review.BuiltIn, result.Output);
        Assert.Empty(Runs);
        Assert.False(Directory.Exists(dir["runs"]));
        var json = Json.Object(Json.Parse(Run("background", "run", "summarize", "--pr", "octo-org/widgets#7", "--dry-run", "--json").Output));
        Assert.True(Json.Flag(json["notCloned"]));
        Assert.Contains(BackgroundPlanner.SummarizeTask, Json.Text(json["prompt"]));
    }

    [Fact]
    public void TestRuleBackgroundOption()
    {
        var added = Run("rule", "add", "--name", "Draft reviews", "--on", "reviewRequested", "--scope", "others", "--background", "review");
        Assert.True(added.Status == 0, added.Error);
        var rule = Assert.IsType<Automation>(store.Load().Automations.LastOrDefault());
        var id = rule.Id.Upper()[..8];
        Assert.Equal(BackgroundAction.Review, rule.Background);
        Assert.Contains("→ claude reviews in the background (a draft), ask", added.Output);
        Assert.Contains("background      review", Run("rule", "show", id).Output);
        Assert.Contains("background review", Run("rule", "list").Output);
        Assert.Equal(0, Run("rule", "edit", id, "--background", "off").Status);
        Assert.Null(store.Load().Automations.LastOrDefault()?.Background);
        Assert.Equal(2, Run("rule", "add", "--name", "x", "--on", "comment", "--background", "post").Status);
        var codex = Run("rule", "add", "--name", "x", "--on", "comment", "--agent", "codex", "--background", "review");
        Assert.Equal(2, codex.Status);
        Assert.StartsWith("pullping: Background runs need Claude Code for now: --background needs --agent claude", codex.Error);
        Assert.Equal(2, Run("rule", "edit", id, "--background", "review", "--agent", "codex").Status);
        Assert.Equal(AgentKind.Claude, store.Load().Automations.LastOrDefault()?.Agent);
        Assert.Equal("pullping: --background is for rules only: a hook always opens a session\nRun `pullping hook --help` for usage.",
            Run("hook", "add", "--pr", "octo-org/widgets#7", "--on", "comment", "--prompt", "p", "--background", "review").Error);
    }

    [Fact]
    public void TestDraftsListShowDiscard()
    {
        const string runID = "0f3c1234-5678-4abc-8def-0123456789ab";
        var draft = new BackgroundDraft(runID, BackgroundAction.Review, "PR_7", "octo-org/widgets", 7,
            new("https://github.com/octo-org/widgets/pull/7"), "Add cache", Guid.NewGuid(), Me, "abc1234", AgentKind.Claude,
            runID, dir.Path, true, T0, "Retry loop has no cap.", BackgroundDraft.Verdicts.RequestChanges, "## Findings\nNo cap.");
        var file = Assert.IsType<string>(BackgroundDraft.PathOf(runID, Assert.IsType<string>(store.RunsDirectory)));
        Files.Write(file, BackgroundDraft.Encode(draft));
        var record = RunRecord.InBackground(BackgroundAction.Review, Tracked.Prs["PR_7"], null, "manual:x", runID, T0)
            with { Status = BackgroundStatus.Done, Draft = file };
        store.Mutate(f => f.Runs = f.Runs.Add(record));
        Assert.Equal($"{AutomationCLI.Stamp(T0)}  0f3c1234  octo-org/widgets #7  review draft  suggests request changes  Retry loop has no cap.",
            Run("drafts", "list").Output);
        var shown = Run("drafts", "show", "0f3c").Output;
        Assert.Contains("verdict         request changes", shown);
        Assert.EndsWith("body:\n  ## Findings\n  No cap.", shown);
        Assert.Equal(draft, BackgroundDraft.FromJson(Json.Parse(Run("drafts", "show", "0f3c", "--json").Output)));
        Assert.Equal("Discarded the review draft of Review in Background · octo-org/widgets #7.", Run("drafts", "discard", "0f3c").Output);
        Assert.False(File.Exists(file));
        Assert.Null(Runs.LastOrDefault()?.Draft);
        Assert.Equal("Discarded: Review in Background", ActivityLog.Read(dir["activity.jsonl"]).LastOrDefault()?.What);
        Assert.Equal("No drafts.", Run("drafts", "list").Output);
        Assert.Equal(1, Run("drafts", "show", "0f3c").Status);
    }

    [Fact]
    public void TestHelpAndStatus()
    {
        Assert.Contains("pullping session set", Run("--help").Output);
        Assert.Contains("no command posts", Run("background", "--help").Output);
        Assert.Contains("No command posts.", Run("drafts").Output);
        var status = Json.Object(Json.Parse(Run("setup", "status", "--json").Output));
        Assert.False(Json.Flag(status["background"]?["enabled"]));
    }
}

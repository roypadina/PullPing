// TestCLIInvocation covers Windows CLI dispatch. Win32 has a separate CLI executable and no Finder invocation flags.
// TestSessionSetRefusesGhostexCoordinatorSelfLink exercises legacy session metadata without a Ghostex installation.
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class AutomationCLITests : IDisposable
{
    private readonly TestFolder dir = new();
    private AutomationStore store;
    private const string Sid = "1a2b3c4d-0000-4000-8000-000000000001";
    private const string CustomCommand = "wt.exe {script}";
    private const string DefaultTitle = "Default terminal";

    public AutomationCLITests()
    {
        dir.Folder("work");
        store = new(dir["automations.json"]);
    }

    public void Dispose() => dir.Dispose();
    private string Work => dir["work"];
    private string ParentHop => Path.Combine(Work, "..", "work");
    private Dictionary<string, string> Env(params (string, string)[] extra) => dir.Env([("PWD", dir.Path), ("PATH", dir.Path), .. extra]);
    private CliResult Run(params string[] line) => Run(line, []);
    private CliResult Run(string[] line, params (string, string)[] extra) => AutomationCLI.Run(line, store, Env(extra), T0);
    private CliResult Add(string[]? extra = null, string pr = "octo-org/widgets#12") =>
        Run(["hook", "add", "--pr", pr, "--on", "reviewApproved,comment", "--prompt", "Go {pr_url}", .. extra ?? []]);
    private ValueList<Automation> Hooks => store.Load().Automations;
    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    private static JsonObject Object(string text) => Json.Object(Json.Parse(text));
    private static ValueList<T> List<T>(string text, Func<JsonNode?, T> read) => Json.List(Json.Parse(text), read);
    private static Automation DecodeRule(string text) => Automation.FromJson(Json.Parse(text));
    private static SessionLink DecodeLink(string text) => SessionLink.FromJson(Json.Parse(text));
    private static void Status(int expected, CliResult actual) =>
        Assert.True(expected == actual.Status, $"Expected exit {expected}, got {actual.Status}\n{actual.Output}\n{actual.Error}");

    [Fact]
    public void TestAddWithDefaults()
    {
        var result = Add();
        Status(0, result);
        var hook = Assert.IsType<Automation>(Hooks.FirstOrDefault());
        Assert.Equal($"Added hook {Short(hook)}: reviewApproved, comment on octo-org/widgets #12 → claude (new session) in {DefaultTitle}, ask.", result.Output);
        Assert.Equal(new PRRef("octo-org/widgets", 12), hook.Pr);
        Assert.Equal((ValueSet<EventKind>)[EventKind.ReviewApproved, EventKind.Comment], hook.Kinds);
        Assert.Equal("octo-org/widgets #12 hook", hook.Name);
        Assert.Equal("Go {pr_url}", hook.Prompt);
        Assert.Equal("{repo_dir}", hook.WorkingDirectory);
        Assert.Equal(AgentKind.Claude, hook.Agent);
        Assert.Equal(Launcher.Console, hook.Launcher);
        Assert.Equal(RunMode.Ask, hook.Mode);
        Assert.Equal(1, hook.MaxRunsPerPR);
        Assert.Equal(T0.AddDays(14), hook.ExpiresAt);
        Assert.Null(hook.SessionID);
        Assert.Equal(T0, hook.CreatedAt);
    }

    [Fact]
    public void TestAddWithOptions()
    {
        dir.Write("From a file {repo}", "prompt.md");
        var result = Run("hook", "add", "--pr", "https://github.com/octo-org/widgets/issues/7", "--on", "comment", "--prompt-file", "prompt.md",
            "--session", "0f3c1234-aaaa", "--agent", "codex", "--command", "cx", "--cwd", "work", "--launcher", "custom",
            "--custom-command", CustomCommand, "--auto", "--repeat", "3", "--expires", "2", "--actors", "alice, bob", "--name", "Watch issue");
        Status(0, result);
        Assert.EndsWith(": comment on octo-org/widgets #7 → cx (resume 0f3c…) in Custom command, auto.", result.Output);
        var hook = Assert.IsType<Automation>(Hooks.FirstOrDefault());
        Assert.Equal(new PRRef("octo-org/widgets", 7), hook.Pr);
        Assert.Equal("From a file {repo}", hook.Prompt);
        Assert.Equal("0f3c1234-aaaa", hook.SessionID);
        Assert.Equal(AgentKind.Codex, hook.Agent);
        Assert.Equal("cx", hook.AgentCommand);
        Assert.Equal(Work, hook.WorkingDirectory);
        Assert.Equal(CustomCommand, hook.CustomCommand);
        Assert.Equal(RunMode.Auto, hook.Mode);
        Assert.Equal(3, hook.MaxRunsPerPR);
        Assert.Equal(T0.AddDays(2), hook.ExpiresAt);
        Assert.Equal((ValueList<string>)["alice", "bob"], hook.Actors);
        Assert.Equal("Watch issue", hook.Name);
        Status(0, Add(pr: "https://github.com/octo-org/widgets/pull/12/files"));
        Assert.Equal(new PRRef("octo-org/widgets", 12), Hooks.LastOrDefault()?.Pr);
    }

    [Fact]
    public void TestValidationErrors()
    {
        string[] command = ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt", "p"];
        string[][] bad =
        [
            ["hook", "add", "--on", "comment", "--prompt", "p"],
            ["hook", "add", "--pr", "octo-org/widgets#0", "--on", "comment", "--prompt", "p"],
            ["hook", "add", "--pr", "octo org/widgets#1", "--on", "comment", "--prompt", "p"],
            ["hook", "add", "--pr", "https://github.com/octo-org/widgets/commits/1", "--on", "comment", "--prompt", "p"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--prompt", "p"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment,approved", "--prompt", "p"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "reviewReminder", "--prompt", "p"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "reminder", "--prompt", "p"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt", "  \n"],
            [.. command, "--prompt-file", "x"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt-file", "missing.md"],
            [.. command, "--session", "abc; echo stray"],
            [.. command, "--agent", "gemini"],
            [.. command, "--launcher", "wt"],
            [.. command, "--launcher", "custom"],
            [.. command, "--cwd", "missing"],
            [.. command, "--repeat", "0"],
            [.. command, "--repeat", "1001"],
            [.. command, "--expires", "zero"],
            [.. command, "--bogus", "1"],
            [.. command, "stray"],
            [.. command, "--name"],
        ];
        foreach (var args in bad)
        {
            var result = Run(args);
            Status(2, result);
            Assert.StartsWith("pullping: ", result.Error);
            Assert.Empty(result.Output);
        }
        Assert.Empty(Hooks);
        Assert.Contains("--session is empty", Run([.. command, "--session", ""]).Error);
        Status(2, Run("hook", "launch"));
        Status(2, Run("bogus"));
    }

    [Fact]
    public void TestListTextAndJSON()
    {
        Assert.Equal("No hooks.", Run("hook", "list").Output);
        Add(["--session", "0f3c1234"]);
        Add(pr: "octo-org/gadgets#3");
        store.Mutate(f => f.Automations = f.Automations.Add(new("A rule", [EventKind.Comment], dir.Path)));
        var lines = Lines(Run("hook", "list").Output);
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("  octo-org/widgets #12  comment,reviewApproved  claude  resume 0f3c…  ask  expires 2027-01-29  on  cli", lines[0]);
        Assert.Single(Lines(Run("hook", "list", "--pr", "https://github.com/Octo-Org/widgets/pull/12").Output));
        Assert.Equal(Hooks.Take(2), List(Run("hook", "list", "--json").Output, Automation.FromJson));
    }

    [Fact]
    public void TestRemove()
    {
        Add();
        Add();
        Add(pr: "octo-org/gadgets#3");
        var id = Short(Hooks[0]);
        Status(2, Run("hook", "rm", "abc"));
        Status(1, Run("hook", "rm", "ffffffff"));
        Assert.Equal($"Removed hook {id} on octo-org/widgets #12.", Run("hook", "rm", id).Output);
        Assert.Equal(2, Hooks.Count);
        Status(2, Run("hook", "rm", "--pr", "octo-org/widgets#12"));
        Assert.Equal("Removed 1 hook on octo-org/widgets #12.", Run("hook", "rm", "--pr", "octo-org/widgets#12", "--all").Output);
        Assert.Equal(["octo-org/gadgets"], Hooks.Select(h => h.Pr?.Repo));
    }

    [Fact]
    public void TestAmbiguousPrefix()
    {
        store.Mutate(file =>
        {
            foreach (var id in new[] { "ABCD0000-0000-0000-0000-000000000001", "ABCD0000-0000-0000-0000-000000000002" })
            {
                var hook = new Automation("h", [EventKind.Comment], dir.Path, id: Guid.Parse(id)) { Pr = new("octo-org/widgets", 1) };
                file.Automations = file.Automations.Add(hook);
            }
        });
        var result = Run("hook", "rm", "abcd");
        Status(1, result);
        Assert.Contains("matches 2 hooks", result.Error);
        Assert.Equal(2, Hooks.Count);
        Status(0, Run("hook", "rm", "abcd0000-0000-0000-0000-000000000002"));
    }

    [Fact]
    public void TestKindsAndHelp()
    {
        var kinds = Lines(Run("hook", "kinds").Output);
        Assert.Equal(RawValue.All<EventKind>().Count - 2, kinds.Length);
        Assert.Contains(kinds, line => line.StartsWith("reviewApproved", StringComparison.Ordinal) && line.EndsWith("Review approved", StringComparison.Ordinal));
        Assert.DoesNotContain(kinds, line => line.StartsWith("reviewReminder", StringComparison.Ordinal));
        Assert.DoesNotContain(kinds, line => line.StartsWith("reminder", StringComparison.Ordinal));
        Assert.Contains(kinds, line => line.StartsWith("pullOpened", StringComparison.Ordinal));
        Assert.Contains("issueOpened" + new string(' ', 13) + "New issue", kinds);
        (string[] Args, string Group)[] helps =
        [
            (["hook", "--help"], "hook"), (["hook"], "hook"), (["hook", "help"], "hook"), (["hook", "add", "--pr", "x", "--help"], "hook"),
            (["rule"], "rule"), (["rule", "edit", "--help"], "rule"), (["runs", "--help"], "runs"), (["automations"], "automations"),
            (["automations", "on", "--help"], "automations"), (["--help"], "<command>"), (["help"], "<command>"), ([], "<command>"),
            (["session"], "session"), (["session", "set", "--help"], "session"), (["handler"], "handler"), (["handler", "set", "--help"], "handler"),
        ];
        foreach (var (args, group) in helps)
        {
            var result = Run(args);
            Status(0, result);
            Assert.StartsWith($"Usage: pullping {group}", result.Output);
        }
        Assert.Equal(Run("hook", "kinds").Output, Run("kinds").Output);
        foreach (var group in new[] { "rule", "hook" })
        {
            var help = Run(group, "--help").Output;
            Assert.Contains("PullPing automation \"{automation}\"", help);
            Assert.Contains("--expires <days>", help);
            Assert.Contains("--scope any|mine|others", help);
        }
        Assert.EndsWith("Run `pullping rule --help` for usage.", Run("rule", "bogus").Error);
        Assert.Equal(Run("automations", "--help").Output, Run("automations", "folders").Output);
    }

    [Fact]
    public void TestLaunchers()
    {
        CliResult Cli(params string[] args) => AutomationCLI.Run(args, store, Env(), T0, installed: l => l != Launcher.WindowsTerminal);
        Assert.Equal(
            [$"console          {DefaultTitle}", "windowsTerminal  Windows Terminal (not installed)", "custom           Custom command"],
            Lines(Cli("launchers").Output));
        var json = Json.Array(Json.Parse(Cli("launchers", "--json").Output));
        Assert.Equal(LauncherText.Here.Select(l => l.Raw()), json.Select(row => Json.Text(row?["id"])));
        Assert.Equal([true, false, true], json.Select(row => Json.Flag(row?["installed"])));
        string[] command = ["rule", "add", "--name", "R", "--on", "comment"];
        var missing = Cli([.. command, "--launcher", "windowsTerminal"]);
        Status(2, missing);
        Assert.StartsWith("pullping: --launcher windowsTerminal: Windows Terminal is not installed", missing.Error);
        Assert.Contains("--launcher must be console, windowsTerminal or custom", Cli([.. command, "--launcher", "wt"]).Error);
        Status(2, Cli("handler", "set", "--launcher", "windowsTerminal"));
        Assert.Empty(Hooks);
        Status(0, Cli([.. command, "--launcher", "console"]));
        Assert.Equal(Launcher.Console, Last.Launcher);
        Status(0, Run([.. command, "--launcher", "windowsTerminal"]));
        Status(0, Cli("rule", "edit", Short(Last), "--name", "Renamed"));
    }

    [Fact]
    public void TestRepoFolders()
    {
        Assert.StartsWith("~/Code\nfallback: ~\nrepos scanned: 0 (", Run("automations", "folders", "list").Output);
        Assert.Equal($"Added {Work} to the repository folders.", Run("automations", "folders", "add", "work").Output);
        Assert.Equal("~/work is already a repository folder.", Run("automations", "folders", "add", "~/work").Output);
        Status(0, Run("automations", "folders", "add", "~"));
        string[][] bad = [["add", "missing"], ["add", "~/{repo_name}"], ["add", ParentHop], ["add"], ["add", "a", "b"], ["bogus"]];
        foreach (var args in bad) Status(2, Run(["automations", "folders", .. args]));
        var json = Object(Run("automations", "folders", "list", "--json").Output);
        Assert.Equal((ValueList<string>)["~/Code", Work, "~"], Json.Texts(json["folders"]));
        Assert.Equal("~", Json.Text(json["fallback"]));
        Assert.Equal("Removed ~/work from the repository folders.", Run("automations", "folders", "rm", "~/work").Output);
        Status(1, Run("automations", "folders", "rm", "~/work"));
        Assert.Equal((ValueList<string>)["~/Code", "~"], store.Load().RepoFolders.Roots);
        Assert.Equal("~", Run("automations", "fallback").Output);
        Assert.Equal("Fallback folder: ~/work.", Run("automations", "fallback", "~/work").Output);
        Status(2, Run("automations", "fallback", "missing"));
        Assert.Equal("~/work", store.Load().RepoFolders.Fallback);
    }

    private Automation Last => Hooks.Last();
    private static string Short(Automation a) => a.Id.Lower()[..8];
    private CliResult AddRule(params string[] extra) => AddRule(extra, []);
    private CliResult AddRule(string[] extra, params (string, string)[] env) =>
        Run(["rule", "add", "--name", "Fix failing CI", "--on", "ciFailed", "--cwd", "~/Code/{repo_name}", ..extra], env);

    [Fact]
    public void TestRuleAddDefaults()
    {
        var result = AddRule();
        Status(0, result);
        Assert.Empty(result.Error);
        var rule = Assert.IsType<Automation>(Hooks.FirstOrDefault());
        Assert.Equal($"Added rule {Short(rule)}: Fix failing CI — ciFailed on any → claude in {DefaultTitle}, ask, 10 runs (the default) per pull request.", result.Output);
        var expected = new Automation("Fix failing CI", [EventKind.CiFailed], "~/Code/{repo_name}", id: rule.Id, createdAt: T0) { Source = "cli" };
        Assert.Equal(expected, rule);
    }

    [Fact]
    public void TestIssueOpenedRuleAndPrompt()
    {
        var added = Run("rule", "add", "--name", "Triage new issues", "--on", "issueOpened", "--repos", "octo-org/*");
        Status(0, added);
        Assert.Equal((ValueSet<EventKind>)[EventKind.IssueOpened], Hooks.FirstOrDefault()?.Kinds);
        Assert.Contains($"Triage new issues — issueOpened on any (octo-org/*) → claude in {DefaultTitle}, ask, 10 runs (the default) per issue.", added.Output);
        Assert.Contains("""pullping rule add --name "Triage new issues" --on issueOpened --repos 'octo-org/*'""", Run("rule", "--help").Output);
        var shown = Run("prompts", "show", "issueTriage");
        Status(0, shown);
        Assert.StartsWith("issueTriage — New issue", shown.Output);
        Assert.Contains(Scenario.IssueTriage.BuiltIn, shown.Output);
    }

    [Fact]
    public void TestRuleAddEveryOption()
    {
        dir.Write("From a file {repo}", "prompt.md");
        var result = AddRule("--prompt-file", "prompt.md", "--cwd", "work", "--on", "ciFailed,comment", "--scope", "mine",
            "--repos", "octo-org/*, octo-org/widgets", "--actors", "alice", "--auto", "--agent", "codex", "--command", "cx",
            "--launcher", "custom", "--custom-command", CustomCommand, "--repeat", "50", "--disable", "--by", "agent\n1", "--json");
        Status(0, result);
        Assert.Empty(result.Error);
        var rule = Assert.IsType<Automation>(Hooks.FirstOrDefault());
        Assert.Equal(rule, DecodeRule(result.Output));
        Assert.Equal((ValueSet<EventKind>)[EventKind.CiFailed, EventKind.Comment], rule.Kinds);
        Assert.Equal("From a file {repo}", rule.Prompt);
        Assert.Equal(Work, rule.WorkingDirectory);
        Assert.Equal(AutomationScope.Mine, rule.Scope);
        Assert.Equal((ValueList<string>)["octo-org/*", "octo-org/widgets"], rule.Repos);
        Assert.Equal((ValueList<string>)["alice"], rule.Actors);
        Assert.Equal(["auto", "codex", "cx", "custom", CustomCommand], new[] { rule.Mode.Raw(), rule.Agent.Raw(), rule.AgentCommand, rule.Launcher.Raw(), rule.CustomCommand });
        Assert.Equal(50, rule.MaxRunsPerPR);
        Assert.False(rule.Enabled);
        Assert.Equal(["cli", "agent 1"], new[] { rule.Source, rule.By });
        Assert.Null(rule.Pr);
        Assert.Null(rule.ExpiresAt);
    }

    [Fact]
    public void TestRuleValidation()
    {
        string[] command = ["rule", "add", "--name", "R", "--on", "comment", "--cwd", dir.Path];
        string[][] bad =
        [
            ["rule", "add", "--on", "comment", "--cwd", dir.Path], ["rule", "add", "--name", "R", "--cwd", dir.Path],
            [.. command, "--name", " \n"], [.. command, "--on", ""], [.. command, "--on", "reviewReminder"], [.. command, "--on", "reminder"],
            [.. command, "--scope", "everyone"], [.. command, "--repos", "octo-org"], [.. command, "--repos", "octo-org/*/x"],
            [.. command, "--repos", "octo org/widgets"], [.. command, "--pr", "octo-org/widgets#1"], [.. command, "--session", "abc"],
            [.. command, "--expires", "3"], [.. command, "--cwd", "~/missing"], [.. command, "--cwd", ParentHop], [.. command, "--ask", "--auto"],
            [.. command, "--enable", "--disable"], [.. command, "--prompt", ""], [.. command, "--launcher", "custom"],
            [.. command, "--repeat", "1001"], [.. command, "--all"],
        ];
        foreach (var args in bad)
        {
            var result = Run(args);
            Status(2, result);
            Assert.StartsWith("pullping: ", result.Error);
        }
        Assert.Empty(Hooks);
        Assert.Contains("rules don't expire", Run([.. command, "--expires", "3"]).Error);
        Status(0, Run([.. command, "--cwd", "~/{repo_name}/../x"]));
        Assert.Equal("~/{repo_name}/../x", Last.WorkingDirectory);
        Status(0, Run([.. command, "--cwd", "~/work"]));
        Assert.Equal("~/work", Last.WorkingDirectory);
        Status(0, Run("rule", "add", "--name", "R", "--on", "comment"));
        Assert.Equal("{repo_dir}", Last.WorkingDirectory);
    }

    [Fact]
    public void TestHookRejectsRuleOptions()
    {
        string[] command = ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt", "p"];
        Status(2, Run([.. command, "--scope", "mine"]));
        Status(2, Run([.. command, "--repos", "octo-org/*"]));
        Status(0, Add());
        Status(2, Run("hook", "edit", Short(Last), "--scope", "mine"));
        Assert.Equal(AutomationScope.Any, Last.Scope);
    }

    [Fact]
    public void TestEditRule()
    {
        AddRule("--repos", "octo-org/*", "--actors", "alice", "--command", "cx", "--launcher", "custom", "--custom-command", CustomCommand);
        var id = Short(Last);
        var before = Last;
        Status(2, Run("rule", "edit", id));
        Status(2, Run("rule", "edit", id, "--custom-command", ""));
        Status(2, Run("rule", "edit", id, "--repos", "nope"));
        Assert.Equal(before, Last);
        Status(1, Run("rule", "edit", "ffffffff", "--name", "X"));
        var result = Run("rule", "edit", id.ToUpperInvariant(), "--name", "Renamed", "--repos", "", "--actors", "", "--command", "",
            "--launcher", "windowsTerminal", "--custom-command", "", "--scope", "others", "--on", "comment", "--prompt", "New {pr_url}",
            "--repeat", "1", "--agent", "codex", "--cwd", dir.Path, "--by", "agent-2");
        Status(0, result);
        Assert.Equal($"Updated rule {id}: Renamed — comment on others → codex in Windows Terminal, ask, 1 run per pull request.", result.Output);
        Assert.Equal(before with
        {
            Name = "Renamed", Repos = [], Actors = [], AgentCommand = "", Launcher = Launcher.WindowsTerminal, Target = "windowsterminal",
            CustomCommand = "", Scope = AutomationScope.Others, Kinds = [EventKind.Comment], Prompt = "New {pr_url}",
            MaxRunsPerPR = 1, Agent = AgentKind.Codex, WorkingDirectory = dir.Path, By = "agent-2",
        }, Last);
    }

    [Fact]
    public void TestEditHook()
    {
        Add(["--session", "0f3c1234"]);
        var id = Short(Last);
        var result = Run("hook", "edit", id, "--session", "", "--expires", "2", "--pr", "octo-org/gadgets#3", "--repeat", "2", "--json");
        Status(0, result);
        Assert.Null(Last.SessionID);
        Assert.Equal(T0.AddDays(2), Last.ExpiresAt);
        Assert.Equal(new PRRef("octo-org/gadgets", 3), Last.Pr);
        Assert.Equal(2, Last.MaxRunsPerPR);
        Assert.Equal(Last, DecodeRule(result.Output));
        Status(2, Run("hook", "edit", id, "--session", "a b"));
        Status(2, Run("hook", "edit", id, "--pr", "nope"));
    }

    [Fact]
    public void TestEnableDisable()
    {
        AddRule();
        var id = Short(Last);
        Assert.EndsWith("10 runs (the default) per pull request, off.", Run("rule", "disable", id).Output);
        Assert.False(Last.Enabled);
        Assert.True(DecodeRule(Run("rule", "enable", id, "--json").Output).Enabled);
        Assert.True(Last.Enabled);
        Status(2, Run("rule", "enable"));
        Add();
        Status(0, Run("hook", "disable", Short(Last)));
        Assert.False(Last.Enabled);
        Status(1, Run("rule", "disable", Short(Last)));
    }

    [Fact]
    public void TestShow()
    {
        AddRule("--repos", "octo-org/*", "--prompt", "Line one\nLine two");
        var rule = Last;
        var lines = Run("rule", "show", Short(rule)).Output.Split('\n');
        Assert.Equal($"id              {rule.Id.Lower()}", lines[0]);
        Assert.Contains("name            Fix failing CI", lines);
        Assert.Contains("repos           octo-org/*", lines);
        Assert.Contains("cwd             ~/Code/{repo_name}", lines);
        Assert.Contains("source          cli", lines);
        Assert.Contains("pr", lines);
        Assert.Equal(["prompt:", "  Line one", "  Line two"], lines.TakeLast(3));
        Assert.Equal(rule, DecodeRule(Run("rule", "show", Short(rule), "--json").Output));
        Status(2, Run("rule", "show"));
        Status(1, Run("hook", "show", Short(rule)));
    }

    [Fact]
    public void TestShowJSONRoundTripsThroughFlags()
    {
        var full = AutomationStoreTests.EveryField() with { CustomCommand = CustomCommand };
        var rule = full with { Pr = null, SessionID = null, ExpiresAt = null };
        store.Mutate(f =>
        {
            f.Automations = [rule];
            f.Targets = f.Targets.Add(AutomationStoreTests.CustomTarget with { CustomCommand = CustomCommand });
        });
        var json = Run("rule", "show", Short(rule), "--json").Output;
        var shown = DecodeRule(json);
        Assert.Equal(rule, shown);
        var flags = new Dictionary<string, Func<Automation, string[]>>(StringComparer.Ordinal)
        {
            ["name"] = a => ["--name", a.Name], ["kinds"] = a => ["--on", string.Join(",", a.Kinds.Select(k => k.Raw()))],
            ["prompt"] = a => ["--prompt", a.Prompt], ["workingDirectory"] = a => ["--cwd", a.WorkingDirectory],
            ["scope"] = a => ["--scope", a.Scope.Raw()], ["appliesTo"] = a => ["--applies-to", string.Join(",", a.AppliesTo.Select(t => t.Raw()))],
            ["repos"] = a => ["--repos", string.Join(",", a.Repos)], ["actors"] = a => ["--actors", string.Join(",", a.Actors)],
            ["mode"] = a => [a.Mode == RunMode.Auto ? "--auto" : "--ask"], ["myReview"] = a => ["--my-review", a.MyReview?.Raw() ?? "any"],
            ["agent"] = a => ["--agent", a.Agent.Raw()], ["agentCommand"] = a => ["--command", a.AgentCommand],
            ["target"] = a => ["--target", a.Target ?? "default"], ["maxRunsPerPR"] = a => ["--repeat", $"{a.MaxRunsPerPR ?? 0}"],
            ["enabled"] = a => [a.Enabled ? "--enable" : "--disable"], ["by"] = a => ["--by", a.By],
        };
        string[] hookFlags = ["pr", "sessionID", "expiresAt"];
        string[] setByPullPing = ["id", "createdAt", "source", "autoNoticeAt", "launcher", "customCommand"];
        static ValueSet<string> Keys(JsonObject obj) => obj.Select(pair => pair.Key).ToValueSet();
        Assert.Equal(flags.Keys.Concat(setByPullPing).ToValueSet(), Keys(Object(json)));
        Assert.Equal(flags.Keys.Concat(hookFlags).Concat(setByPullPing).ToValueSet(), Keys(Object(Json.Write(full.ToJson(), JsonStyle.Pretties))));
        var result = Run(["rule", "add", .. flags.Keys.Order(StringComparer.Ordinal).SelectMany(key => flags[key](shown))]);
        Status(0, result);
        var copy = Last;
        Assert.NotEqual(rule.Id, copy.Id);
        Assert.Equal(rule, copy with { Id = rule.Id, CreatedAt = rule.CreatedAt, Source = rule.Source, By = rule.By, AutoNoticeAt = rule.AutoNoticeAt });
    }

    [Fact]
    public void TestRepoExclusionOption()
    {
        Status(0, AddRule("--repos", "!acme/*,!Globex-Corp/*"));
        Assert.Equal((ValueList<string>)["!acme/*", "!Globex-Corp/*"], Last.Repos);
        Status(2, AddRule("--repos", "!!x/y"));
        Status(2, AddRule("--repos", "!x"));
    }

    [Fact]
    public void TestMyReviewOption()
    {
        Status(0, AddRule("--my-review", "none"));
        Assert.Equal(MyReviewCondition.NotReviewed, Last.MyReview);
        Assert.Contains("my review       none", Run("rule", "show", Short(Last)).Output);
        Assert.Contains("\"myReview\" : \"none\"", Run("rule", "show", Short(Last), "--json").Output);
        Status(0, Run("rule", "edit", Short(Last), "--my-review", "changes-requested"));
        Assert.Equal(MyReviewCondition.ChangesRequested, Last.MyReview);
        Status(0, Run("rule", "edit", Short(Last), "--my-review", "not-approved"));
        Assert.Equal(MyReviewCondition.NotApproved, Last.MyReview);
        Assert.Contains("my review       not-approved", Run("rule", "show", Short(Last)).Output);
        Status(0, Run("rule", "edit", Short(Last), "--my-review", "any"));
        Assert.Null(Last.MyReview);
        Status(2, Run("rule", "edit", Short(Last), "--my-review", "maybe"));
        Status(2, Add(["--my-review", "approved"]));
    }

    [Fact]
    public void TestRuleListRemoveAndKindScoping()
    {
        Assert.Equal("No rules.", Run("rule", "list").Output);
        AddRule("--scope", "mine", "--repos", "octo-org/*", "--on", "ciFailed,comment");
        AddRule("--disable");
        Add();
        var rules = Hooks.Where(a => !a.IsHook).ToValueList();
        var hook = Last;
        Assert.Equal(
            [$"{Short(rules[0])}  Fix failing CI  comment,ciFailed  mine  octo-org/*  ask  claude  new session  {DefaultTitle}  10/pr (default)  on  cli",
             $"{Short(rules[1])}  Fix failing CI  ciFailed  any  all  ask  claude  new session  {DefaultTitle}  10/pr (default)  off  cli"],
            Lines(Run("rule", "list").Output));
        Assert.Equal(rules, List(Run("rule", "list", "--json").Output, Automation.FromJson));
        Status(2, Run("rule", "list", "--pr", "octo-org/widgets#12"));
        var wrong = Run("rule", "rm", Short(hook));
        Status(1, wrong);
        Assert.Contains("no rule matches", wrong.Error);
        Assert.Contains("no hook matches", Run("hook", "rm", Short(rules[0])).Error);
        Assert.Equal($"Removed rule {Short(rules[0])} (Fix failing CI).", Run("rule", "rm", Short(rules[0])).Output);
        Assert.Equal([rules[1].Id, hook.Id], Hooks.Select(a => a.Id));
        Status(2, Run("rule", "rm", "--pr", "octo-org/widgets#12", "--all"));
    }

    [Fact]
    public void TestAutomationsSwitch()
    {
        Assert.Equal("on · 0 rules · 0 hooks · 0 runs · handler off", Run("automations", "status").Output);
        AddRule("--auto", "--actors", "alice");
        AddRule();
        Add();
        store.Mutate(f => f.Runs = [new(Guid.NewGuid(), "PR_1", "e", T0, true, DefaultTitle)]);
        var off = Run("automations", "off");
        Assert.Equal($"off · 2 rules (1 automatic) · 1 hook · 1 run, last {AutomationCLI.Stamp(T0)} OK · handler off", off.Output);
        Assert.False(store.Load().Enabled);
        var json = Object(Run("automations", "on", "--json").Output);
        Assert.True(Json.Flag(json["enabled"]));
        Assert.Equal([2, 1, 1, 0], new[] { "rules", "hooks", "runs", "sessions" }.Select(key => Json.Int(json[key])));
        Assert.False(Json.Flag(json["handler"]));
        Assert.True(store.Load().Enabled);
        Status(2, Run("automations", "maybe"));
    }

    [Fact]
    public void TestRuns()
    {
        Assert.Equal("No runs yet.", Run("runs").Output);
        var id = Guid.NewGuid();
        const string failed = "The launcher exited with status 1: boom";
        store.Mutate(f => f.Runs = Enumerable.Range(0, 12).Select(i => new RunRecord(id, "PR_1", $"{i}", T0.AddMinutes(i), i != 11,
            i == 11 ? failed : DefaultTitle, $"Fix CI · octo-org/widgets #{i}")).ToValueList());
        var lines = Lines(Run("runs").Output);
        Assert.Equal(10, lines.Length);
        Assert.Equal($"{AutomationCLI.Stamp(T0.AddMinutes(11))}  FAIL  Fix CI · octo-org/widgets #11  {failed}", lines[0]);
        Assert.Equal($"{AutomationCLI.Stamp(T0.AddMinutes(10))}  OK    Fix CI · octo-org/widgets #10  {DefaultTitle}", lines[1]);
        Assert.Equal(2, Lines(Run("runs", "--limit", "2").Output).Length);
        Assert.Equal(12, Lines(Run("runs", "--all").Output).Length);
        var records = List(Run("runs", "--limit", "3", "--json").Output, RunRecord.FromJson);
        Assert.Equal(["11", "10", "9"], records.Select(r => r.EventID));
        string[][] bad = [["runs", "--limit", "0"], ["runs", "--limit", "2", "--all"], ["runs", "x"]];
        foreach (var args in bad) Status(2, Run(args));
    }

    [Fact]
    public void TestKindsJSON()
    {
        var kinds = Json.Array(Json.Parse(Run("kinds", "--json").Output));
        Assert.Equal(RawValue.All<EventKind>().Count - 2, kinds.Count);
        Assert.True(JsonMerge.Same(Json.Object(("kind", "comment"), ("label", "Comment added")), kinds.FirstOrDefault()));
    }

    [Fact]
    public void TestAutoWithoutActorsWarns()
    {
        var result = AddRule("--auto");
        Status(0, result);
        Assert.Equal("note: runs for events by anyone who can comment on the repository; add --actors to limit it", result.Error);
        Assert.Empty(Run("rule", "edit", Short(Last), "--actors", "alice").Error);
        Assert.NotEmpty(Add(["--auto"]).Error);
    }

    [Fact]
    public void TestProvenance()
    {
        AddRule([], ("CLAUDE_CODE_SESSION_ID", "sess-1"));
        Assert.Equal(["cli", "sess-1"], new[] { Last.Source, Last.By });
        Run(["rule", "edit", Short(Last), "--name", "X", "--by", "codex-7"], ("CLAUDE_CODE_SESSION_ID", "sess-1"));
        Assert.Equal("codex-7", Last.By);
        Run("rule", "edit", Short(Last), "--name", "Y");
        Assert.Empty(Last.By);
    }

    [Fact]
    public void TestAutoNoticeDueOnlyWhenTurnedAutomatic()
    {
        void Stamp() => ChangeFirst(a => a with { AutoNoticeAt = T0 });
        AddRule("--auto");
        Assert.Null(Last.AutoNoticeAt);
        Stamp();
        var id = Short(Last);
        Run("rule", "edit", id, "--prompt", "Another {pr_url}");
        Run("rule", "edit", id, "--auto");
        Assert.Equal(T0, Last.AutoNoticeAt);
        Run("rule", "edit", id, "--ask");
        Assert.Equal(T0, Last.AutoNoticeAt);
        Run("rule", "edit", id, "--auto");
        Assert.Null(Last.AutoNoticeAt);
        Stamp();
        Run("rule", "disable", id);
        Run("rule", "enable", id);
        Assert.Null(Last.AutoNoticeAt);
        Run("rule", "edit", id, "--name", "Renamed");
        Assert.Null(Last.AutoNoticeAt);
        var ui = new Automation("From Settings", [EventKind.Comment], dir.Path) { Mode = RunMode.Auto, Source = "ui" };
        store.Mutate(f => f.Automations = f.Automations.Add(ui));
        Run("rule", "edit", Short(Last), "--name", "Renamed");
        Assert.Equal(T0, Last.AutoNoticeAt);
    }

    private void ChangeFirst(Func<Automation, Automation> change) =>
        store.Mutate(f => f.Automations = f.Automations.SetItem(0, change(f.Automations[0])));

    private static readonly TrackedState Tracked = new()
    {
        Prs = new[] { 12, 3 }.ToValueMap(n => $"PR_{n}", n => new TrackedPR($"PR_{n}", Guid.NewGuid(), T0)
        {
            Repo = "octo-org/widgets", Number = n, Url = new($"https://github.com/octo-org/widgets/pull/{n}"),
        }),
    };

    private RunRequest Prepare(params string[] args) => AutomationCLI.PrepareRun(args, store, Tracked with { }, Env(), T0);

    private static CliResult Refusal(Func<RunRequest> prepare, string group)
    {
        var error = Record.Exception(() => { prepare(); });
        return error is null ? CliResult.Done("") : AutomationCLI.Outcome(error, group);
    }

    private CliResult Refusal(params string[] args) => Refusal(() => Prepare(args), "run");

    [Fact]
    public void TestRunResolvesRulesAndHooks()
    {
        Add();
        var hook = Last;
        AddRule();
        var rule = Last;
        var request = Prepare(Short(hook));
        Assert.Equal([hook.Id.Upper(), "PR_12", $"manual:{Iso(T0)}"], new[] { request.Automation.Id.Upper(), request.Pr.Id, request.EventID });
        Assert.False(request.DryRun || request.Json);
        Status(2, Refusal(Short(rule)));
        var ruleRun = Prepare(Short(rule).ToUpperInvariant(), "--pr", "https://github.com/Octo-Org/widgets/pull/3", "--dry-run", "--json");
        Assert.Equal("PR_3", ruleRun.Pr.Id);
        Assert.True(ruleRun.DryRun && ruleRun.Json);
        Assert.Equal("PR_3", Prepare(Short(hook), "--pr", "octo-org/widgets#3").Pr.Id);
        Assert.Equal("pullping: PullPing is not tracking octo-org/widgets #99 yet", Refusal(Short(rule), "--pr", "octo-org/widgets#99").Error);
        Assert.Equal("pullping: no automation matches ffffffff", Refusal("ffffffff").Error);
        Status(2, Refusal(Short(rule), Short(hook)));
        Status(2, Refusal(Short(rule), "--pr", "x"));
        var failure = Assert.ThrowsAny<Exception>(() => Prepare());
        Assert.Equal(AutomationCLI.RunHelp, AutomationCLI.Outcome(failure, "run").Output);
    }

    [Fact]
    public void TestRunGatesUseTheMenuWords()
    {
        Add(["--repeat", "3"]);
        var hook = Last;
        var id = Short(hook);
        Run("automations", "off");
        Assert.Equal("pullping: Automations are off (pullping automations on)", Refusal(id).Error);
        Run("automations", "on");
        Run("hook", "disable", id);
        Assert.Equal($"pullping: octo-org/widgets #12 hook is off (pullping hook enable {id})", Refusal(id).Error);
        Run("hook", "enable", id);
        ChangeFirst(a => a with { ExpiresAt = T0 });
        Assert.Equal("pullping: octo-org/widgets #12 hook has expired", Refusal(id).Error);
        ChangeFirst(a => a with { ExpiresAt = null });
        void RecordRun(string eventID, bool ok, DateTimeOffset? at = null) =>
            store.Mutate(f => f.Runs = f.Runs.Add(new(hook.Id, "PR_12", eventID, at ?? T0, ok, "")));
        for (var i = 0; i < 3; i++) RecordRun($"f{i}", false, T0.AddMinutes(-1));
        Assert.NotNull(Prepare(id));
        RecordRun($"manual:{Iso(T0)}", false);
        Status(1, Refusal(id));
        Assert.Equal("pullping: Already ran for this event", Refusal(id).Error);
        store.Mutate(f => f.Runs = []);
        for (var i = 0; i < 3; i++) RecordRun($"e{i}", true, T0.AddDays(-1));
        Status(1, Refusal(id));
        Assert.Equal("pullping: Already ran 3 times on this pull request (Runs per pull request: this hook)", Refusal(id).Error);
    }

    private void Admit(RunRequest request, string id, DateTimeOffset at)
    {
        var admitted = store.Admit(new Admission
        {
            Automation = request.Saved, Pr = request.Pr, EventID = request.EventID, RunID = id, Now = at,
            Name = AutomationCLI.RunName(request.Automation, request.Handoff ? request.Scenario : null, request.Prompt),
            Conversation = request.Automation.SessionID,
        });
        Assert.True(admitted.Go, admitted.Reason);
    }

    [Fact]
    public void TestFinishRunRecordsLikeTheMenu()
    {
        AddRule();
        var request = Prepare(Short(Last), "--pr", "octo-org/widgets#12");
        request = request with { Pr = request.Pr with { HeadOID = "a1" } };
        Admit(request, "R1", T0);
        var started = AutomationCLI.FinishRun(request, "R1", null, store, T0);
        Assert.Equal($"Started Fix failing CI on octo-org/widgets #12 in {DefaultTitle}.", started.Output);
        Status(0, started);
        var saved = Assert.Single(store.Load().Runs);
        Assert.Equal(new RunRecord(Last.Id, "PR_12", request.EventID, T0, true, DefaultTitle, "Fix failing CI · octo-org/widgets #12", "a1")
            { RunID = "R1" }, saved);
        var next = T0.AddSeconds(1);
        var json = request with { Json = true, EventID = $"manual:{Iso(next)}" };
        Assert.NotNull(json.NewSessionID);
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--quiet");
        var linked = Links;
        Admit(json, "R2", next);
        var failed = AutomationCLI.FinishRun(json, "R2", "The launcher exited with status 1: boom", store, next, dir.Path);
        Assert.Equal(linked, Links);
        Status(1, failed);
        Assert.Equal("pullping: The launcher exited with status 1: boom", failed.Error);
        var obj = Object(failed.Output);
        Assert.False(Json.Flag(obj["ok"]));
        Assert.Equal("R2", Json.Text(obj["runID"]));
        Assert.Equal(Last.Id.Upper(), Json.Text(obj["automation"]));
        Assert.Equal("octo-org/widgets#12", Json.Text(obj["pr"]));
        Assert.Equal(false, store.Load().Runs.LastOrDefault()?.Ok);
    }

    [Fact]
    public void TestDryRunPrintsThePlan()
    {
        AddRule("--cwd", dir.Path, "--prompt", "Fix {pr_url}");
        var request = Prepare(Short(Last), "--pr", "octo-org/widgets#12", "--dry-run");
        var runs = dir["runs"];
        var plan = LaunchPlanner.Plan(request.Automation, request.Pr, null, "alice", "R1", runs, dir.Path);
        Assert.Equal(dir.Path, plan.Cwd);
        Assert.Equal((ValueList<string>)["claude"], plan.Command);
        Assert.Empty(plan.Arguments);
        Assert.Equal(dir["runs", "R1.prompt.md"], plan.PromptPath);
        Assert.Equal((ValueList<string>)["claude", "Fix https://github.com/octo-org/widgets/pull/12"], plan.Line(plan.PromptText));

        var terminal = new TerminalLauncher(runs);
        var line = terminal.Line(plan, Env());
        Assert.Equal((ValueList<string>)[AgentRun.Program, "agent-run", "R1"], line);
        Assert.True(Path.IsPathFullyQualified(line[0]));
        Assert.EndsWith("pullping.exe", line[0]);
        var terminalText = CommandLine.Join(line);
        Assert.DoesNotContain(request.Pr.Url.Text, terminalText);
        Assert.DoesNotContain(plan.Cwd, terminalText);
        Assert.DoesNotContain(request.Automation.Name, terminalText);

        // A leading hyphen in expanded text must still be part of one prompt argument.
        var literal = request.Automation with { Prompt = "{title}" };
        var titled = request.Pr with { Title = "--flag \"quoted\" & plain text" };
        var quoted = LaunchPlanner.Plan(literal, titled, null, "alice", "R1", runs, dir.Path);
        var quotedLine = quoted.Line(quoted.PromptText);
        Assert.Equal((ValueList<string>)["claude", "\n--flag \"quoted\" & plain text"], quotedLine);
        Assert.Equal(quotedLine, CommandLine.Split(CommandLine.Join(quotedLine)));
        Assert.Equal(line, terminal.Line(quoted, Env()));

        Assert.Equal(
            [$"cwd          {dir.Path}", "title        PullPing: octo-org/widgets #12", "focus        show (Open & Show)",
             $"launch line  {plan.LaunchLine}", "prompt:", "  Fix https://github.com/octo-org/widgets/pull/12"],
            Lines(AutomationCLI.DryRunText(plan, false)));
        var obj = Object(AutomationCLI.DryRunText(plan, true));
        Assert.Equal(["cwd", "focus", "launchLine", "prompt", "title"], obj.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        var located = request.Automation with { WorkingDirectory = "{repo_dir}" };
        var at = LaunchPlanner.Plan(located, request.Pr, null, "alice", "R1", runs, dir.Path,
            new() { Folders = request.Folders, Index = new(T0) });
        Assert.Equal($"repo         {dir.Path} (fallback)", Lines(AutomationCLI.DryRunText(at, false))[1]);
        var repo = Object(AutomationCLI.DryRunText(at, true));
        Assert.Equal([dir.Path, "fallback"], new[] { Json.Text(repo["repo"]), Json.Text(repo["repoSource"]) });
        Assert.False(Directory.Exists(runs));
        Assert.Empty(store.Load().Runs);
    }

    [Fact]
    public void TestCLIInvocation()
    {
        var help = Run("--help");
        Status(0, help);
        Assert.StartsWith("Usage: pullping <command>", help.Output);
        Assert.StartsWith("Usage: pullping rule", Run("rule").Output);
        Status(2, Run("session", "set"));
        Status(2, Run("typo"));
        Assert.Equal(help, Run("help"));
        Assert.Equal(help, Run());
        Assert.Equal(help.Output, Run("-h").Output);
        var typo = Run("sesion");
        Status(2, typo);
        Assert.Equal("pullping: unknown command 'sesion'\nRun `pullping --help` for usage.", typo.Error);
    }

    private ValueList<SessionLink> Links => store.Load().Sessions;

    private void Transcript(string cwd, string? id = null) =>
        dir.Write("{\"type\":\"summary\"}\n" + Json.Write(Json.Object(("type", "user"), ("cwd", cwd)), JsonStyle.Line),
            ".claude", "projects", "-launch-dir", $"{id ?? Sid}.jsonl");

    [Fact]
    public void TestHelpNamesSessionSet()
    {
        foreach (var args in new[] { new[] { "--help" }, ["session", "--help"] })
            Assert.Contains("pullping session set --pr", Run(args).Output);
    }

    [Fact]
    public void TestUnreadableFileIsLeftAlone()
    {
        var path = dir.Write("not json", "automations.json");
        store = new(path, repair: false);
        string[][] lines =
        [
            ["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--quiet"], ["rule", "list"],
            ["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt", "Go"],
        ];
        var expected = $"pullping: {path} is unreadable; nothing was changed (fix the file or move it aside)";
        foreach (var args in lines)
        {
            var result = Run(args);
            Status(1, result);
            Assert.Empty(result.Output);
            Assert.Equal(expected, result.Error);
        }
        Assert.Equal(expected, Refusal("1a2b").Error);
        Assert.Equal("not json", File.ReadAllText(path));
        Assert.False(dir.Has("automations.broken.json"));
    }

    [Fact]
    public void TestFailedSaveIsAnError()
    {
        var readOnly = dir.Folder("ro");
        var file = dir["ro", "automations.json"];
        dir.Write("", "ro", "automations.lock");
        store = new(file, repair: false);
        CliResult result;
        if (OperatingSystem.IsWindows())
        {
            // A readable, read-only destination refuses replacement.
            dir.Write(AutomationStore.Encode(new()), "ro", "automations.json");
            var attributes = File.GetAttributes(file);
            File.SetAttributes(file, attributes | FileAttributes.ReadOnly);
            try { result = Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--quiet"); }
            finally { File.SetAttributes(file, attributes); }
        }
        else
        {
            File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { result = Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--quiet"); }
            finally { File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }
        Status(1, result);
        Assert.Empty(result.Output);
        Assert.StartsWith($"pullping: could not save {file}", result.Error);
        Assert.DoesNotContain("\n", result.Error);
    }

    [Fact]
    public void TestSessionSet()
    {
        string[] set = ["session", "set", "--pr", "https://github.com/octo-org/widgets/pull/12", "--session", Sid];
        var result = Run(set, ("CLAUDE_CODE_SESSION_ID", "sess-9"));
        Status(0, result);
        Assert.Equal($"Linked octo-org/widgets #12 → claude 1a2b3c4d… in {dir.Path}.", result.Output);
        Assert.Equal((ValueList<SessionLink>)[new(new("octo-org/widgets", 12), AgentKind.Claude, Sid, dir.Path, T0, "cli", "sess-9")], Links);
        Status(0, Run(set, ("CLAUDE_CODE_SESSION_ID", "sess-9")));
        Assert.Single(Links);
        var quiet = Run("session", "set", "--pr", "Octo-Org/Widgets#12", "--session", "thread.2", "--agent", "codex", "--cwd", "work", "--by", "agent\n2", "--quiet");
        Assert.Equal(["", ""], new[] { quiet.Output, quiet.Error });
        Status(0, quiet);
        Assert.Single(Links);
        Assert.Equal(["thread.2", "codex", Work, "agent 2"], new[] { Links[0].SessionID, Links[0].Agent.Raw(), Links[0].Cwd, Links[0].By });
        var json = Run("session", "set", "--pr", "octo-org/widgets#7", "--session", Sid, "--json");
        Assert.Equal(Links.LastOrDefault(), DecodeLink(json.Output));
    }

    [Fact]
    public void TestSessionSetRefusesGhostexCoordinatorSelfLink()
    {
        // This checks the environment marker from a coordinator. It does not open a terminal.
        (string, string)[] coordinator = [("CLAUDE_CODE_SESSION_ID", Sid), ("GHOSTEX_COORDINATOR_ROLE", "coordinator")];
        var refused = Run(["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--quiet"], coordinator);
        Status(1, refused);
        Assert.Empty(refused.Output);
        Assert.StartsWith("pullping: not linked: this is a Ghostex coordinator session", refused.Error);
        Assert.Empty(Links);
        Status(0, Run(["session", "set", "--pr", "octo-org/widgets#12", "--session", "thread-1", "--quiet"], coordinator));
        Status(0, Run(["session", "set", "--pr", "octo-org/widgets#13", "--session", Sid, "--quiet"],
            ("CLAUDE_CODE_SESSION_ID", Sid), ("GHOSTEX_COORDINATOR_ROLE", "thread")));
        Assert.Equal(["thread-1", Sid], Links.Select(link => link.SessionID));
        Status(0, Run(["hook", "add", "--pr", "octo-org/widgets#12", "--on", "comment", "--prompt", "Go", "--session", Sid], coordinator));
        Assert.Equal(Sid, Hooks.LastOrDefault()?.SessionID);
        Assert.Equal(["thread-1", Sid], Links.Select(link => link.SessionID));
    }

    [Fact]
    public void TestSessionSetUsageErrors()
    {
        string[][] bad =
        [
            ["session", "set", "--session", Sid],
            ["session", "set", "--pr", "nope", "--session", Sid],
            ["session", "set", "--pr", "octo-org/widgets#12"],
            ["session", "set", "--pr", "octo-org/widgets#12", "--session", ""],
            ["session", "set", "--pr", "octo-org/widgets#12", "--session", "a b"],
            ["session", "set", "--pr", "octo-org/widgets#12", "--session", "linked"],
            ["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--agent", "gpt"],
            ["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "missing"],
            ["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--quiet", "extra"],
            ["session", "bogus"],
        ];
        foreach (var args in bad)
        {
            var result = Run(args);
            Status(2, result);
            Assert.Empty(result.Output);
            Assert.StartsWith("pullping: ", result.Error);
            Assert.DoesNotContain("\n", result.Error);
        }
        Assert.Empty(Links);
        Assert.Contains("$CLAUDE_CODE_SESSION_ID is set only inside Claude Code", Run("session", "set", "--pr", "octo-org/widgets#12", "--session", "").Error);
    }

    [Fact]
    public void TestSessionSetUsesTheClaudeLaunchDirectory()
    {
        Transcript(Work);
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--quiet");
        Assert.Equal(Work, Links.LastOrDefault()?.Cwd);
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", dir.Path, "--quiet");
        Assert.Equal(dir.Path, Links.LastOrDefault()?.Cwd);
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--agent", "codex", "--quiet");
        Assert.Equal(dir.Path, Links.LastOrDefault()?.Cwd);
    }

    [Fact]
    public void TestSessionShowListRemove()
    {
        Assert.Equal("No linked sessions.", Run("session", "list").Output);
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--by", "alice", "--quiet");
        var earlier = T0.AddMinutes(-1);
        store.Mutate(f => f.Sessions = f.Sessions.SetItem(0, f.Sessions[0] with { SetAt = earlier }));
        Run("session", "set", "--pr", "octo-org/gadgets#3", "--session", "thread.2", "--agent", "codex", "--cwd", "work", "--quiet");
        Assert.Equal(
            [$"octo-org/gadgets #3  codex  thread.2…  {Path.Combine("~", "work")}  {AutomationCLI.Stamp(T0)}  cli  not running",
             $"octo-org/widgets #12  claude  1a2b3c4d…  ~  {AutomationCLI.Stamp(earlier)}  cli  not running"],
            Lines(Run("session", "list").Output));
        Assert.Equal(Links.Reverse(), List(Run("session", "list", "--json").Output, SessionLink.FromJson));
        Assert.Equal(
            ["repo            octo-org/widgets", "number          12", "agent           claude", $"session         {Sid}", $"cwd             {dir.Path}",
             $"set             {Iso(earlier)}", "source          cli", "by              alice", "focus           default", "state           not running"],
            Lines(Run("session", "show", "--pr", "https://github.com/octo-org/widgets/pull/12").Output));
        Assert.Equal(Links[0], DecodeLink(Run("session", "show", "--pr", "octo-org/widgets#12", "--json").Output));
        var missing = Run("session", "show", "--pr", "octo-org/widgets#99");
        Status(1, missing);
        Assert.Equal("pullping: No session linked to octo-org/widgets #99", missing.Error);
        Assert.Equal("Unlinked Octo-Org/widgets #12.", Run("session", "rm", "--pr", "Octo-Org/widgets#12").Output);
        Assert.Equal([3], Links.Select(link => link.Pr.Number));
        Status(1, Run("session", "rm", "--pr", "octo-org/widgets#12"));
        Status(2, Run("session", "rm"));
    }

    [Fact]
    public void TestHandler()
    {
        Assert.Equal(Automation.DefaultHandler(), DecodeRule(Run("handler", "show", "--json").Output));
        Assert.StartsWith("id              00000000-0000-4000-8000-00000000ac71\nname            Handle with Agent\nenabled         off",
            Run("handler", "show").Output);
        Assert.Equal($"Handle with Agent: on · claude in {DefaultTitle} · {{repo_dir}}", Run("handler", "on").Output);
        Assert.True(store.Load().Handler.Enabled);
        var set = Run("handler", "set", "--agent", "codex", "--command", "cx", "--launcher", "custom", "--custom-command", CustomCommand,
            "--cwd", "~/work", "--prompt", "Handle {pr_url}", "--by", "agent-2");
        Status(0, set);
        Assert.Equal("Handle with Agent: on · cx in Custom command · ~/work", set.Output);
        var expected = Automation.DefaultHandler() with
        {
            Enabled = true, Agent = AgentKind.Codex, AgentCommand = "cx", Launcher = Launcher.Custom, CustomCommand = CustomCommand,
            WorkingDirectory = "~/work", Prompt = "Handle {pr_url}", Source = "cli", By = "agent-2",
        };
        Assert.Equal(expected, store.Load().Handler);
        Status(2, Run("handler", "set", "--custom-command", ""));
        Status(0, Run("handler", "set", "--launcher", "console", "--custom-command", "", "--command", ""));
        Assert.Equal(["", ""], new[] { store.Load().Handler.AgentCommand, store.Load().Handler.CustomCommand });
        string[][] bad =
        [
            ["set"], ["set", "--cwd", "~/missing"], ["set", "--prompt", ""], ["set", "--name", "X"], ["set", "--on", ""],
            ["set", "--auto"], ["set", "--session", "linked"], ["set", "--minutes-between-runs", "2"], ["set", "--pr", "o/r#1"],
            ["off", "--prompt", "x"], ["bogus"],
        ];
        foreach (var args in bad) Status(2, Run(["handler", .. args]));
        Status(0, Run("handler", "set", "--cwd", "~/Code/{repo_name}"));
        var off = DecodeRule(Run("handler", "off", "--json").Output);
        Assert.False(off.Enabled);
        Assert.Equal(off, store.Load().Handler);
        Assert.Empty(store.Load().Automations);
        Assert.EndsWith(" · handler off", Run("automations", "status").Output);
    }

    [Fact]
    public void TestHandlerOn()
    {
        Assert.Contains("\nkinds           comment,mentioned,reviewApproved,reviewChangesRequested,reviewCommented,reviewRequested,assigned,ciFailed,readyForReview,reopened,reviewDismissed,issueOpened,discussionOpened,pullOpened\n",
            Run("handler", "show").Output);
        Status(0, Run("handler", "set", "--on", "ciFailed,comment", "--by", "agent-2"));
        ValueSet<EventKind> kinds = [EventKind.CiFailed, EventKind.Comment];
        Assert.Equal(kinds, store.Load().Handler.Kinds);
        Assert.Equal(["cli", "agent-2"], new[] { store.Load().Handler.Source, store.Load().Handler.By });
        Assert.Equal(kinds, DecodeRule(Run("handler", "show", "--json").Output).Kinds);
        Status(0, Run("handler", "set", "--on", "all"));
        Assert.Empty(store.Load().Handler.Kinds);
        Assert.Contains("\nkinds           all\n", Run("handler", "show").Output);
        Status(2, Run("handler", "set", "--on", "bogus"));
        Assert.Empty(store.Load().Handler.Kinds);
        Status(2, Run("rule", "add", "--name", "R", "--on", "all"));
        Assert.Contains("--on <kind,…|all>", Run("handler", "--help").Output);
    }

    [Fact]
    public void TestLinkedSessionOnRulesAndHooks()
    {
        var added = AddRule("--session", "linked", "--auto");
        Status(0, added);
        Assert.True(Last.UsesLinkedSession);
        Assert.Contains($"→ claude (linked session) in {DefaultTitle}", added.Output);
        Assert.StartsWith("note: resumes the pull request's linked session for events by anyone", added.Error);
        Assert.Contains($"  claude  linked session  {DefaultTitle}  ", Run("rule", "list").Output);
        Status(2, Run("rule", "edit", Short(Last), "--session", Sid));
        Status(0, Run("rule", "edit", Short(Last), "--session", ""));
        Assert.Null(Last.SessionID);
        Status(0, Add(["--session", "linked"]));
        Assert.True(Last.UsesLinkedSession);
        Assert.Contains("(linked session)", Add(["--session", "linked"]).Output);
        Assert.Empty(Links);
    }

    [Fact]
    public void TestHookWithSessionLinksIt()
    {
        Transcript(Work);
        Status(0, Add(["--session", Sid, "--by", "alice"]));
        Assert.Equal(Work, Last.WorkingDirectory);
        Assert.Equal((ValueList<SessionLink>)[new(new("octo-org/widgets", 12), AgentKind.Claude, Sid, Work, T0, "cli", "alice")], Links);
        Status(0, Add(["--session", Sid, "--cwd", dir.Path]));
        Assert.Equal(dir.Path, Last.WorkingDirectory);
        Assert.Equal([dir.Path], Links.Select(link => link.Cwd));
        Status(0, Run("hook", "edit", Short(Last), "--session", "thread.9", "--agent", "codex"));
        Assert.Equal(["thread.9", "codex", dir.Path], new[] { Links[0].SessionID, Links[0].Agent.Raw(), Links[0].Cwd });
        Status(0, Add(["--session", "other-session"]));
        Assert.Equal(dir.Path, Last.WorkingDirectory);
    }

    [Fact]
    public void TestRunResolvesTheLinkedSession()
    {
        AddRule("--session", "linked", "--cwd", dir.Path);
        var rule = Last;
        Assert.Equal("pullping: No linked session on this pull request", Refusal(Short(rule), "--pr", "octo-org/widgets#12").Error);
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--quiet");
        var request = Prepare(Short(rule), "--pr", "octo-org/widgets#12");
        Assert.Equal([Sid, Work], new[] { request.Automation.SessionID, request.Automation.WorkingDirectory });
        Assert.Null(request.NewSessionID);
        AddRule();
        var fresh = Prepare(Short(Last), "--pr", "octo-org/widgets#3");
        var id = Assert.IsType<string>(fresh.NewSessionID);
        Admit(fresh, "R1", T0);
        AutomationCLI.FinishRun(fresh, "R1", null, store, T0, dir.Path);
        var link = store.Load().LinkFor(new PRRef("octo-org/widgets", 3));
        Assert.Equal(id, link?.SessionID);
        Assert.Equal(dir.Path, link?.Cwd);
    }

    /// <summary>A transcript under the scratch home, changed `age` seconds before T0.</summary>
    private string Transcript(string id, string[] lines, double age)
    {
        var file = dir.Write(string.Join("\n", lines), ".claude", "projects", "-p", $"{id}.jsonl");
        File.SetLastWriteTimeUtc(file, T0.Plus(-age).UtcDateTime);
        return file;
    }

    private CliResult Find(string[] extra, params (string, string)[] more) =>
        AutomationCLI.Run(["session", "find", "--pr", "octo-org/widgets#12", ..extra], store, Env(more), T0, state: () => Tracked with { });

    private static string CwdRow(string cwd) => Json.Write(Json.Object(("cwd", cwd)), JsonStyle.Line);

    [Fact]
    public void TestSessionFind()
    {
        var none = Find([]);
        Assert.Equal("No earlier session found for octo-org/widgets #12 (scanned 0 transcripts).", none.Output);
        Status(1, none);
        var path = Transcript(Sid,
            [Json.Write(Json.Object(("type", "user"), ("cwd", Work), ("gitBranch", "HEAD")), JsonStyle.Line),
             """{"type":"pr-link","prUrl":"https://github.com/octo-org/widgets/pull/12"}""",
             """{"type":"ai-title","aiTitle":"Widget cache"}"""], age: 7200);
        var text = Find([]);
        Status(0, text);
        var lines = Lines(text.Output);
        Assert.Equal("Found claude 1a2b3c4d… (pr-link, 2 h ago) \"Widget cache\" launched in ~/work, last in ~/work", lines[0].Replace('\\', '/'));
        Assert.Equal($"  {path}", lines[1]);
        Assert.StartsWith("Scanned 1 transcripts in ", lines[2]);
        Assert.Empty(Links);
        var json = Object(Find(["--json"]).Output);
        Assert.Equal(1, Json.Int(json["scanned"]));
        Assert.False(Json.Flag(json["linked"]));
        Assert.Equal(Sid, Json.Text(Json.Array(json["candidates"]).FirstOrDefault()?["sessionID"]));
        Assert.StartsWith("No earlier session", Find(["--exclude", Sid]).Output);
        Assert.StartsWith("No earlier session", Find([], ("CLAUDE_CODE_SESSION_ID", Sid)).Output);
        var linked = Find(["--link"], ("CLAUDE_CODE_SESSION_ID", "caller"));
        Assert.EndsWith("Linked.\nContinue it: pullping session resume --pr https://github.com/octo-org/widgets/pull/12", linked.Output);
        Assert.Equal((ValueList<SessionLink>)[new(new("octo-org/widgets", 12), AgentKind.Claude, Sid, Work, T0, "found", "caller")], Links);
        string[][] bad = [["--days", "0"], ["--days", "x"], ["--bogus"]];
        foreach (var args in bad) Status(2, Find(args));
    }

    [Fact]
    public void TestSessionFindNeverLinksAMention()
    {
        var cwd = Json.Write(dir.Path, JsonStyle.Line);
        Transcript("only-listed", [$$"""{"type":"assistant","cwd":{{cwd}},"message":{"content":[{"type":"text","text":"I saw octo-org/widgets#12"}]} }"""], age: 60);
        var result = Find(["--link"]);
        Status(0, result);
        Assert.Contains("(mention, 1 min ago, may be open)", result.Output);
        Assert.EndsWith("Not linked: it only mentions the pull request. If it is the one: pullping session set --pr https://github.com/octo-org/widgets/pull/12 --session only-listed --agent claude", result.Output);
        Assert.Empty(Links);
    }

    [Fact]
    public void TestSessionFindLinksOnlyAnExistingFolder()
    {
        const string prLink = """{"type":"pr-link","prUrl":"https://github.com/octo-org/widgets/pull/12"}""";
        Transcript("no-folder", [prLink], age: 600);
        var none = Find(["--link"]);
        Status(0, none);
        Assert.EndsWith("Not linked: its folders are gone.", none.Output);
        Assert.False(Json.Flag(Object(Find(["--link", "--json"]).Output)["linked"]));
        Assert.Empty(Links);
        var gone = CwdRow(dir["gone", "folder"]);
        Transcript("no-folder", [gone, prLink, CwdRow(ParentHop)], age: 600);
        Assert.EndsWith("Not linked: its folders are gone.", Find(["--link"]).Output);
        Assert.Empty(Links);
        Transcript("no-folder", [gone, prLink, CwdRow(Work)], age: 600);
        Assert.Contains("\nLinked.\n", Find(["--link"]).Output);
        Assert.Equal([Work], Links.Select(link => link.Cwd));
    }

    private RunRequest Resume(string[] args, params (string, string)[] extra) =>
        AutomationCLI.PrepareHandlerRun(["--pr", "https://github.com/octo-org/widgets/pull/12", ..args], store, Tracked with { }, Env(extra), T0);

    private string ResumeError(string[]? args = null, params (string, string)[] extra) => Refusal(() => Resume(args ?? [], extra), "session").Error;

    [Fact]
    public void TestSessionResumeGatesInOrder()
    {
        Run("automations", "off");
        Assert.Equal("pullping: Automations are off (pullping automations on)", ResumeError());
        Run("automations", "on");
        Assert.Equal("pullping: Handle with Agent is off (pullping handler on)", ResumeError());
        Run("handler", "on");
        Assert.Equal("pullping: No session linked to octo-org/widgets #12 (pullping session find --pr <url> --link)", ResumeError());
        Run("session", "set", "--pr", "octo-org/widgets#99", "--session", Sid, "--quiet");
        Assert.Equal("pullping: PullPing is not tracking octo-org/widgets #99 yet", ResumeError(["--pr", "octo-org/widgets#99"]));
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--quiet");
        Transcript("someone-else", ["{}"], age: 3600);
        Assert.Equal($"pullping: The session's transcript is gone: {Sid}", ResumeError());
        Transcript(Sid, [CwdRow(dir.Path)], age: 40);
        Assert.NotNull(Resume([]));
        Assert.NotNull(Resume(["--force"]));
        store.Mutate(f => f.Runs = []);
        Assert.Equal("pullping: Session 1a2b3c4d… is this session; continue here", ResumeError(["--force"], ("CLAUDE_CODE_SESSION_ID", Sid)));
        Transcript(Sid, [CwdRow(dir.Path)], age: 600);
        Assert.Equal("pullping: Session 1a2b3c4d… is this session; continue here", ResumeError([], ("CLAUDE_CODE_SESSION_ID", Sid)));
        void RecordRun(string label, double ago) =>
            store.Mutate(f => f.Runs = f.Runs.Add(new(Automation.HandlerID, "PR_12", "manual:x", T0.Plus(-ago), true, DefaultTitle, label)));
        RecordRun("Handle with Agent (new session) · octo-org/widgets #12", 20);
        Assert.NotNull(Resume([]));
        RecordRun("Handle with Agent (resume 1a2b…) · octo-org/widgets #12", 20);
        Assert.Equal("pullping: Handed off 20 s ago", ResumeError());
        store.Mutate(f => f.Runs = f.Runs.SetItem(f.Runs.Count - 1, f.Runs[^1] with { At = T0.Plus(-61) }));
        var request = Resume(["--prompt", "Continue {pr_url}", "--json"]);
        Assert.Equal([Automation.HandlerID.Upper(), Sid, Work, "Continue {pr_url}"],
            new[] { request.Automation.Id.Upper(), request.Automation.SessionID, request.Automation.WorkingDirectory, request.Automation.Prompt });
        Assert.True(request.Handoff && request.Json);
        Assert.Null(request.NewSessionID);
        Assert.Equal((ValueList<string>)[Work], request.Hints);
        Assert.Equal("pullping: unknown option --bogus (see pullping session --help)", ResumeError(["--bogus"]));
    }

    [Fact]
    public void TestSessionResumeRecordsAHandOff()
    {
        Run("handler", "on");
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--quiet");
        Assert.Equal(" · by claude: claude2", Resume(["--by", "claude:\nclaude2"], ("CLAUDE_CODE_SESSION_ID", "caller-1")).Note);
        Assert.Empty(Resume([]).Note);
        var request = Resume([], ("CLAUDE_CODE_SESSION_ID", "caller-1"));
        Admit(request, "R1", T0);
        var started = AutomationCLI.FinishRun(request, "R1", null, store, T0, Work);
        Assert.Equal($"Resumed claude 1a2b3c4d… on octo-org/widgets #12 in {DefaultTitle} ({AutomationCLI.Tilde(Work, Paths.Home(Paths.Environment))}).", started.Output);
        Assert.Equal("Handle with Agent (resume 1a2b… · Anything else) · octo-org/widgets #12", store.Load().Runs.LastOrDefault()?.Label);
        Assert.Equal($"{DefaultTitle} · by caller-1", store.Load().Runs.LastOrDefault()?.Detail);
        var next = T0.AddSeconds(1);
        request = request with { Json = true, Note = $" (folder gone, resumed in {dir.Path})", EventID = $"manual:{Iso(next)}" };
        Admit(request, "R2", next);
        var json = Object(AutomationCLI.FinishRun(request, "R2", null, store, next).Output);
        Assert.Equal(Sid, Json.Text(json["session"]));
        Assert.Equal($"{DefaultTitle} (folder gone, resumed in {dir.Path})", Json.Text(json["detail"]));
    }

    [Fact]
    public void TestRepoOverrides()
    {
        Assert.Equal("No repository overrides.", Run("automations", "repos", "list").Output);
        Assert.Equal($"octo-org/widgets → {Work}.", Run("automations", "repos", "set", "Octo-Org/Widgets", "work").Output);
        Status(2, Run("automations", "repos", "set", "a/b", "~/gone"));
        string[][] bad = [["set", "nope", "work"], ["set", "a/b/c", "work"], ["set", "a/b", "{repo_dir}"], ["set", "a/b"], ["bogus"]];
        foreach (var args in bad) Status(2, Run(["automations", "repos", ..args]));
        Assert.Equal(ValueMap.Of(("octo-org/widgets", Work)), store.Load().RepoFolders.Overrides);
        Assert.Equal($"octo-org/widgets  {Work}", Run("automations", "repos", "list").Output);
        Directory.Move(Work, dir["moved-work"]);
        Assert.Equal($"octo-org/widgets  {Work}  (missing)", Run("automations", "repos", "list").Output);
        Assert.Equal(ValueMap.Of(("octo-org/widgets", Work)), Json.Map(Json.Parse(Run("automations", "repos", "list", "--json").Output), Json.Text));
        Assert.Equal("Removed the override for octo-org/widgets.", Run("automations", "repos", "rm", "OCTO-ORG/widgets").Output);
        Status(1, Run("automations", "repos", "rm", "octo-org/widgets"));
        Assert.Equal(Run("automations", "--help").Output, Run("automations", "repos").Output);
    }

    [Fact]
    public void TestFolderListShowsTheIndex()
    {
        dir.Write("[remote \"origin\"]\n\turl = git@github-work:octo-org/widgets.git\n", "Code", "widgets", ".git", "config");
        dir.Write("ref: refs/heads/main\n", "Code", "widgets", ".git", "HEAD");
        Assert.Contains("\nrepos scanned: 1 (", Run("automations", "folders", "list").Output);
        var json = Object(Run("automations", "folders", "list", "--json").Output);
        var row = Json.Array(json["index"]).FirstOrDefault();
        Assert.Equal(dir["Code", "widgets"], Json.Text(row?["path"]));
        Assert.Equal("main", Json.Text(row?["branch"]));
        Assert.Equal((ValueList<string>)["octo-org/widgets"], Json.Texts(row?["keys"]));
    }

    [Fact]
    public void TestFindSessionsSetting()
    {
        Assert.False(store.Load().FindSessions);
        var set = Run("handler", "set", "--find-sessions", "on");
        Assert.Equal($"Handle with Agent: off · claude in {DefaultTitle} · {{repo_dir}} · find sessions on", set.Output);
        Assert.True(store.Load().FindSessions);
        Assert.Equal(Automation.DefaultHandler(), store.Load().Handler);
        Assert.EndsWith(" · handler off · find sessions on", Run("automations", "status").Output);
        Assert.True(Json.Flag(Object(Run("automations", "status", "--json").Output)["findSessions"]));
        Assert.Contains("\nfind sessions   on\n", Run("handler", "show").Output);
        Status(2, Run("handler", "set", "--find-sessions", "yes"));
        Run("handler", "set", "--find-sessions", "off");
        Assert.False(store.Load().FindSessions);
        Assert.DoesNotContain("find sessions", Run("automations", "status").Output);
    }

    [Fact]
    public void TestDefaultPromptsSuggestDiscovery()
    {
        foreach (var prompt in new[] { Automation.DefaultPrompt, Automation.DefaultHandlerPrompt })
        {
            Assert.Contains("`pullping session find --pr {pr_url} --link`", prompt);
            Assert.Contains("`pullping session resume --pr {pr_url}` and stop", prompt);
        }
        Assert.Contains("Work in {worktree_dir} (branch {branch}).", Automation.DefaultHandlerPrompt);
        Assert.Contains("""A new session that `pullping session show --pr {pr_url}` doesn't list: link it so PullPing resumes it next time, `pullping session set --pr {pr_url} --session <this session's id; Claude Code: "$CLAUDE_CODE_SESSION_ID"> --agent <claude or codex> --quiet`.""",
            Automation.DefaultHandlerPrompt);
        Assert.Contains("{session_life_note} When something needs me (a question, a decision, a failed step), ask and wait instead.", Automation.DefaultHandlerPrompt);
        Assert.Contains("pullping session set --pr <url> --session", Run("--help").Output);
    }

    private ValueList<LaunchTarget> Targets => store.Load().Targets;

    [Fact]
    public void TestTargets()
    {
        Assert.Equal($"console       {DefaultTitle}  {DefaultTitle}  default", Run("targets", "list").Output);
        var add = Run("targets", "add", "wt", "--launcher", "windowsTerminal", "--reuse", "off", "--by", "agent-1");
        Status(0, add);
        Assert.Equal("Added target wt: Windows Terminal · Windows Terminal.", add.Output);
        Assert.Equal($"Added target custom: My terminal · Custom command · {CustomCommand} (default).",
            Run("targets", "add", "custom", "--launcher", "custom", "--custom-command", CustomCommand, "--name", "My\nterminal", "--first").Output);
        Assert.Equal(["custom", "console", "wt"], Targets.Select(t => t.Id));
        Assert.Equal(["cli", "agent-1", ""], new[] { Targets[2].Source, Targets[2].By, Targets[0].By });
        Assert.Equal("Updated target wt: Windows Terminal (focus) · Windows Terminal.",
            Run("targets", "edit", "wt", "--reuse", "on", "--name", "Windows Terminal (focus)").Output);
        Assert.Equal("Windows Terminal (focus) is the default: notification buttons, pullping session resume and rules without --target open there.",
            Run("targets", "default", "wt").Output);
        Assert.Equal(["wt", "custom", "console"], Targets.Select(t => t.Id));
        Assert.Equal(Launcher.WindowsTerminal, store.Load().Handler.Launcher);
        AddRule("--target", "custom");
        Assert.Equal("custom", Last.Target);
        Assert.Equal(Launcher.Custom, Last.Launcher);
        Assert.Equal("Removed target custom; 1 rule uses the default (Windows Terminal (focus)) now.", Run("targets", "rm", "custom").Output);
        Assert.Null(Last.Target);
        Assert.Equal(Launcher.WindowsTerminal, Last.Launcher);
        Assert.Equal("Removed target console.", Run("targets", "rm", "console").Output);
        var only = Run("targets", "rm", "wt");
        Status(1, only);
        Assert.Equal("pullping: wt is the only target; add another first", only.Error);
        Status(1, Run("targets", "rm", "nope"));
        Status(1, Run("targets", "default", "nope"));
        Status(1, Run("targets", "edit", "nope", "--name", "x"));
    }

    [Fact]
    public void TestTargetLimitsAndUsageErrors()
    {
        foreach (var id in new[] { "a", "b", "c", "d" }) Status(0, Run("targets", "add", id, "--launcher", "console"));
        var full = Run("targets", "add", "e", "--launcher", "console");
        Status(2, full);
        Assert.StartsWith("pullping: at most 5 targets", full.Error);
        Run("targets", "rm", "d");
        string[][] bad =
        [
            ["targets", "add", "Bad Id", "--launcher", "console"], ["targets", "add", "default", "--launcher", "console"],
            ["targets", "add", new string('x', 33), "--launcher", "console"], ["targets", "add", "x"],
            ["targets", "add", "a", "--launcher", "console"], ["targets", "add", "x", "--launcher", "custom"],
            ["targets", "add", "x", "--launcher", "console", "--custom-command", "y"],
            ["targets", "add", "x", "--launcher", "warp"], ["targets", "add", "x", "--launcher", "console", "--reuse", "maybe"],
            ["targets", "add", "x", "y", "--launcher", "console"], ["targets", "edit", "a"], ["targets", "edit", "a", "--first"],
            ["targets", "rm"], ["targets", "bogus"],
        ];
        foreach (var args in bad) Status(2, Run(args));
        Status(2, AutomationCLI.Run(["targets", "add", "x", "--launcher", "windowsTerminal"], store, Env(), T0, installed: l => l != Launcher.WindowsTerminal));
        Assert.Equal(["console", "a", "b", "c"], Targets.Select(t => t.Id));
        Assert.StartsWith("Usage: pullping targets list", Run("targets", "--help").Output);
    }

    [Fact]
    public void TestTargetJSONRoundTripsThroughFlags()
    {
        Run("targets", "add", "mine", "--launcher", "custom", "--custom-command", CustomCommand, "--name", "My terminal", "--reuse", "off", "--by", "a1");
        var json = Run("targets", "list", "--json").Output;
        var listed = List(json, LaunchTarget.FromJson);
        Assert.Equal(Targets, listed);
        var t = Assert.IsType<LaunchTarget>(listed.LastOrDefault());
        var keys = Json.Object(Json.Array(Json.Parse(json)).LastOrDefault()).Select(pair => pair.Key).ToValueSet();
        Assert.Equal((ValueSet<string>)["id", "name", "launcher", "customCommand", "source", "by"], keys);
        Run("targets", "rm", "mine");
        var again = Run("targets", "add", t.Id, "--launcher", t.Launcher.Raw(), "--custom-command", t.CustomCommand, "--name", t.Name, "--by", t.By, "--json");
        Assert.Equal(t, LaunchTarget.FromJson(Json.Parse(again.Output)));
        Assert.Equal(t, Targets.LastOrDefault());
    }

    [Fact]
    public void TestLauncherAliasSelectsOrCreatesATarget()
    {
        AddRule("--launcher", "console");
        Assert.Equal("console", Last.Target);
        Assert.Single(Targets);
        AddRule("--launcher", "custom", "--custom-command", CustomCommand);
        Assert.Equal("custom", Last.Target);
        AddRule("--launcher", "custom", "--custom-command", CustomCommand);
        Assert.Equal("custom", Last.Target);
        AddRule("--launcher", "custom", "--custom-command", "other.exe {script}");
        Assert.Equal("custom-2", Last.Target);
        Assert.Equal([DefaultTitle, "Custom command", "Custom command 2"], Targets.Select(t => t.Name));
        Assert.Equal("cli", Targets.LastOrDefault()?.Source);
        var id = Short(Last);
        Status(0, Run("rule", "edit", id, "--target", "default"));
        Assert.Null(Last.Target);
        Assert.Equal(Launcher.Console, Last.Launcher);
        Status(2, Run("rule", "edit", id, "--target", "nope"));
        Status(2, Run("rule", "edit", id, "--target", "custom", "--launcher", "console"));
        Assert.Contains("target          default", Run("rule", "show", id).Output);
        Status(0, Run("handler", "set", "--launcher", "windowsTerminal"));
        Assert.Equal(["windowsterminal", "console", "custom", "custom-2"], Targets.Select(t => t.Id));
        Status(0, Run("handler", "set", "--launcher", "custom", "--custom-command", CustomCommand));
        Assert.Equal("custom", Targets.FirstOrDefault()?.Id);
        Assert.Equal(CustomCommand, store.Load().Handler.CustomCommand);
        Run("targets", "add", "e", "--launcher", "console");
        var before = store.Load();
        Status(2, Run("rule", "edit", id, "--launcher", "custom", "--custom-command", "third.exe {script}"));
        Assert.Equal(before, store.Load());
    }

    [Fact]
    public void TestPrompts()
    {
        var lines = Lines(Run("prompts", "list").Output);
        var scenarios = RawValue.All<Scenario>().Count;
        Assert.Equal(scenarios + 3, lines.Length);
        Assert.StartsWith("resume            Resume note               built-in  This is the session", lines[scenarios]);
        Assert.StartsWith("takeOver          Take-over note            built-in  The session that handled", lines[^1]);
        Assert.StartsWith("review            Review requested          built-in  I was asked to review", lines[0]);
        dir.Write("Review it with my checklist.\nThen wait.", "review.md");
        Assert.Equal("Set the Review requested prompt.", Run("prompts", "set", "review", "--file", "review.md").Output);
        Assert.Equal("Set the CI failed prompt.", Run("prompts", "set", "ciFailed", "--text", "Fix {pr_url}").Output);
        Assert.Equal(ValueMap.Of(("review", "Review it with my checklist.\nThen wait."), ("ciFailed", "Fix {pr_url}")), store.Load().ScenarioPrompts);
        Assert.Contains("review            Review requested          custom    Review it with my checklist.", Run("prompts", "list").Output);
        Assert.Equal($"ciFailed — CI failed (custom)\nFix {{pr_url}}\n\nBuilt-in:\n{Scenario.CiFailed.BuiltIn}", Run("prompts", "show", "ciFailed").Output);
        var shown = Object(Run("prompts", "show", "ciFailed", "--json").Output);
        Assert.Equal("Fix {pr_url}", Json.Text(shown["text"]));
        Assert.True(Json.Flag(shown["custom"]));
        var listed = Json.Array(Json.Parse(Run("prompts", "list", "--json").Output));
        var saved = store.Load().ScenarioPrompts;
        var custom = listed.Where(row => Json.AsFlag(row?["custom"]) == true).ToArray();
        foreach (var row in custom) Run("prompts", "reset", Json.Text(row?["scenario"]));
        Assert.Empty(store.Load().ScenarioPrompts);
        foreach (var row in custom) Run("prompts", "set", Json.Text(row?["scenario"]), "--text", Json.Text(row?["text"]));
        Assert.Equal(saved, store.Load().ScenarioPrompts);
        Assert.Equal("Reset the Review requested prompt to the built-in.", Run("prompts", "reset", "review").Output);
        Assert.Equal("The Review requested prompt is already the built-in.", Run("prompts", "reset", "review").Output);
        string[][] bad =
        [
            ["prompts", "show", "nope"], ["prompts", "set", "review"], ["prompts", "set", "review", "--text", " \n"],
            ["prompts", "set", "review", "--text", new string('x', 4001)], ["prompts", "set", "review", "--text", "a", "--file", "b"],
            ["prompts", "show"], ["prompts", "reset", "nope"], ["prompts", "bogus"],
        ];
        foreach (var args in bad) Status(2, Run(args));
        Status(0, Run("prompts", "set", "review", "--text", new string('x', 4000)));
        Assert.Contains("readyToMerge      Ready to merge", Run("prompts", "--help").Output);
        Assert.Equal("Set the Resume note prompt.", Run("prompts", "set", "resume", "--text", "Pick up where you left off.").Output);
        Assert.Equal("Pick up where you left off.", store.Load().ResumeNote);
        Assert.Equal("Pick up where you left off.", store.Load().ScenarioPrompts["resume"]);
        Assert.Equal("Reset the Resume note prompt to the built-in.", Run("prompts", "reset", "resume").Output);
        Assert.Equal(ScenarioText.ResumeNote, store.Load().ResumeNote);
        foreach (var (key, label) in new[] { ("sessionLife", "Session life note"), ("takeOver", "Take-over note") })
        {
            Assert.Equal($"Set the {label} prompt.", Run("prompts", "set", key, "--text", "Mine.").Output);
            Assert.Equal($"{key} — {label} (custom)|Mine.", string.Join("|", Lines(Run("prompts", "show", key).Output).Take(2)));
        }
        Assert.Equal(["Mine.", "Mine."], new[] { store.Load().SessionLifeNote, store.Load().TakeOverNote });
        Assert.Equal("Reset the Session life note prompt to the built-in.", Run("prompts", "reset", "sessionLife").Output);
        Assert.Equal(ScenarioText.SessionLife, store.Load().SessionLifeNote);
        Assert.Contains("takeOver          Take-over note", Run("prompts", "--help").Output);
    }

    [Fact]
    public void TestSetupAndVersion()
    {
        var guide = Run("setup", "guide");
        Status(0, guide);
        Assert.Equal(AutomationCLI.SetupCommand("guide", [], store, Env(), _ => true, ""), guide.Output);
        var prompt = Run("setup", "prompt");
        Status(0, prompt);
        Assert.Equal(AutomationCLI.SetupCommand("prompt", [], store, Env(), _ => true, ""), prompt.Output);
        Assert.Contains("pullping setup guide", prompt.Output);
        Run("targets", "add", "mine", "--launcher", "custom", "--custom-command", CustomCommand, "--first");
        Run("prompts", "set", "review", "--text", "Mine");
        AddRule("--auto");
        var status = Object(AutomationCLI.Run(["setup", "status", "--json"], store, Env(), T0, installed: l => l != Launcher.WindowsTerminal, version: "9.9.9").Output);
        Assert.Equal("9.9.9", Json.Text(status["version"]));
        Assert.True(Json.Flag(status["automations"]));
        Assert.Equal(["mine", "console"], Json.Array(status["targets"]).Select(t => Json.Text(t?["id"])));
        Assert.Equal((ValueList<string>)["console", "custom"], Json.Texts(status["launchers"]));
        Assert.Equal((ValueList<string>)["review"], Json.Texts(status["customPrompts"]));
        Assert.Equal("default", Json.Text(status["handler"]?["prompt"]));
        Assert.Equal(["Fix failing CI"], Json.Array(status["automaticRules"]).Select(rule => Json.Text(rule?["name"])));
        Assert.Equal(1, Json.Int(status["rules"]));
        Run("handler", "set", "--prompt", "Mine {pr_url}");
        Assert.Contains("prompt custom, no {task}", Run("setup", "status").Output);
        var version = AutomationCLI.Run(["--version"], store, Env(), T0, version: "9.9.9");
        Status(0, version);
        Assert.Equal("9.9.9", version.Output);
        Status(2, Run("setup", "bogus"));
    }

    [Fact]
    public void TestHandlerDryRun()
    {
        RunRequest Dry(params string[] args) =>
            AutomationCLI.PrepareHandlerDryRun(["--pr", "octo-org/widgets#12", ..args], store, Tracked with { }, Env(), T0);
        string Error(params string[] args) => Refusal(() => Dry(args), "handler").Error;
        Assert.StartsWith("pullping: handler run needs --dry-run", Error());
        Assert.Equal("pullping: Handle with Agent is off (pullping handler on)", Error("--dry-run"));
        Run("handler", "on");
        Assert.Equal("pullping: use --new or --resume, not both", Error("--dry-run", "--new", "--resume").Split('\n')[0]);
        Assert.Equal("pullping: unknown scenario nope (pullping prompts list)", Error("--dry-run", "--scenario", "nope").Split('\n')[0]);
        Assert.Equal("pullping: --target nope: no such target (pullping targets list)", Error("--dry-run", "--target", "nope").Split('\n')[0]);
        Assert.Equal("pullping: No session linked to octo-org/widgets #12: --no-prompt resumes one", Error("--dry-run", "--no-prompt"));
        var fresh = Dry("--dry-run", "--scenario", "ciFailed");
        Assert.True(fresh.DryRun);
        Assert.Null(fresh.Automation.SessionID);
        Assert.Equal(Scenario.CiFailed, fresh.Scenario);
        Assert.Equal(Scenario.CiFailed.BuiltIn, fresh.Task);
        Assert.Equal("console", fresh.Target?.Id);
        Run("targets", "add", "wt", "--launcher", "windowsTerminal");
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--quiet");
        var resume = Dry("--dry-run", "--no-prompt", "--target", "wt");
        Assert.Equal(Sid, resume.Automation.SessionID);
        Assert.False(resume.Prompt);
        Assert.Equal(Launcher.WindowsTerminal, resume.Automation.Launcher);
        Assert.Null(Dry("--dry-run", "--new").Automation.SessionID);
        var plan = LaunchPlanner.Plan(resume.Automation, resume.Pr, null, Me, "R", dir.Path, dir.Path,
            new() { Target = resume.Target, Prompt = resume.Prompt, Scenario = resume.Scenario, Task = resume.Task });
        var text = AutomationCLI.DryRunText(plan, false, resume);
        Assert.Contains("target       wt (Windows Terminal)\nscenario     general (Anything else)", text);
        Assert.EndsWith("prompt       none (resume without prompt)", text);
    }

    [Fact]
    public void TestSessionResumeOptions()
    {
        Run("handler", "on");
        Run("targets", "add", "wt", "--launcher", "windowsTerminal", "--reuse", "off");
        Run("session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--quiet");
        var request = Resume(["--no-prompt", "--target", "wt", "--scenario", "conflicts"]);
        Assert.False(request.Prompt);
        Assert.Equal("wt", request.Target?.Id);
        Assert.Equal(Launcher.WindowsTerminal, request.Automation.Launcher);
        Assert.Equal(Scenario.Conflicts, request.Scenario);
        Assert.Equal("pullping: use --prompt or --no-prompt, not both (see pullping session --help)", ResumeError(["--no-prompt", "--prompt", "x"]));
        Assert.Equal("pullping: --target nope: no such target (pullping targets list) (see pullping session --help)", ResumeError(["--target", "nope"]));
        Assert.Equal("pullping: unknown scenario nope (pullping prompts list) (see pullping session --help)", ResumeError(["--scenario", "nope"]));
        // An informational launch note must leave the hand-off label usable by the cooldown.
        var done = request with { Note = request.Note + " (opened in Windows Terminal)" };
        Admit(done, "R1", T0);
        Assert.StartsWith("Resumed claude 1a2b3c4d… on ", AutomationCLI.FinishRun(done, "R1", null, store, T0).Output);
        Assert.Equal("Handle with Agent (resume 1a2b…, no prompt) · octo-org/widgets #12", store.Load().Runs.LastOrDefault()?.Label);
        Transcript(Sid, [CwdRow(dir.Path)], age: 600);
        Assert.Equal("pullping: Handed off 0 s ago", ResumeError());
    }

    [Fact]
    public void TestRunScenario()
    {
        AddRule("--prompt", "{task}");
        Assert.Equal(Scenario.ReadyToMerge.BuiltIn, Prepare(Short(Last), "--pr", "octo-org/widgets#12", "--scenario", "readyToMerge").Task);
        var request = Prepare(Short(Last), "--pr", "octo-org/widgets#12");
        Assert.Equal(Scenario.General, request.Scenario);
        Assert.Equal("console", request.Target?.Id);
        Status(2, Refusal(Short(Last), "--pr", "octo-org/widgets#12", "--scenario", "x"));
    }
}

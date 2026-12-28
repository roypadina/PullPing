namespace PullPing.Tests;

/// <summary>Which file an agent command starts, and what of a rule reaches a command line. No program runs here.</summary>
public sealed class AgentProgramsTests : IDisposable
{
    private readonly TestFolder test = new();
    public void Dispose() => test.Dispose();

    private Dictionary<string, string> Env(params string[] folders) => test.Env(("PATH", string.Join(Path.PathSeparator, folders)));
    private static LaunchError Refused(Func<object> find) => Assert.IsType<LaunchError>(Record.Exception(() => find()));

    /// <summary>What npm leaves in its folder.</summary>
    private string Npm(string folder, string package, string name, string bin, string entry)
    {
        test.Write("a script for sh", folder, name + ".ps1");
        test.Write("@echo off", folder, name + ".cmd");
        test.Write($$"""{"name":"{{package}}","bin":{{bin}}}""", [folder, "node_modules", .. package.Split('/'), "package.json"]);
        return test.Write("", [folder, "node_modules", .. package.Split('/'), .. entry.Split('/')]);
    }

    [Fact]
    public void AProgramWinsOverAScriptInAnyFolder()
    {
        test.Write("", "first", "claude.cmd");
        var exe = test.Write("", "second", "claude.exe");
        var env = Env("", ".", "tools", $"\"{test["first"]}\"", test["second"]);
        Assert.Equal([exe, "--model", "x y"], AgentProgram.Find(["claude", "--model", "x y"], env));
        Assert.Equal([exe], AgentProgram.Find([exe], env));  // again: as it is
        Assert.Equal([exe], AgentProgram.Find(["claude.exe"], env));
        Assert.Equal([exe], AgentProgram.Find(["~/second/claude.exe"], env));
    }

    /// <summary>A `claude.exe` in the repository is never the agent.</summary>
    [Fact]
    public void TheFolderItRunsInIsNeverLookedIn()
    {
        var repo = test.Folder("repo");
        test.Write("", "repo", "claude.exe");
        Assert.Equal(LaunchError.ProgramNotFound("claude"), Refused(() => AgentProgram.Find(["claude"], Env("", ".", repo, repo + Path.DirectorySeparatorChar), repo)));
        foreach (var name in new[] { "./claude.exe", @".\claude.exe", "repo/claude.exe", "", "C:claude.exe" }) Assert.Equal(LaunchError.ProgramNotFound(name), Refused(() => AgentProgram.Find([name], Env(repo), repo)));
        Assert.Equal(LaunchError.ProgramNotFound(""), Refused(() => AgentProgram.Find([], Env())));
    }

    [Fact]
    public void TheNpmPackagesStartWithNode()
    {
        var codex = Npm("npm", "@openai/codex", "codex", """{"codex":"bin/codex.js"}""", "bin/codex.js");
        var claude = Npm("npm", "@anthropic-ai/claude-code", "claude", """{"claude":"cli.js"}""", "cli.js");
        var node = test.Write("", "node", "node.exe");
        var env = Env(test["npm"], test["node"]);
        Assert.Equal([node, codex, "-m", "x"], AgentProgram.Find(["codex", "-m", "x"], env));
        Assert.Equal([node, claude], AgentProgram.Find([test["npm", "claude.cmd"]], env));
        Assert.Equal(LaunchError.ProgramNotFound("node"), Refused(() => AgentProgram.Find(["codex"], Env(test["npm"]))));
        var beside = test.Write("", "npm", "node.exe");
        Assert.Equal([beside, codex], AgentProgram.Find(["codex"], env));
        // A package that brings a program starts it directly.
        var exe = Npm("npm2", "@anthropic-ai/claude-code", "claude", """{"claude":"bin/claude.exe"}""", "bin/claude.exe");
        Assert.Equal([exe], AgentProgram.Find(["claude"], Env(test["npm2"])));
    }

    [Fact]
    public void EveryOtherScriptAndEveryShellIsRefused()
    {
        test.Write("", "bin", "node.exe");
        foreach (var name in new[] { "mine.cmd", "mine2.bat", "mine3.ps1", "claude.cmd" }) test.Write("", "bin", name);
        var env = Env(test["bin"]);
        foreach (var name in new[] { "mine", "mine.cmd", "mine2", "mine3", "claude" })
        {
            var error = Refused(() => AgentProgram.Find([name], env));
            Assert.Equal(LaunchError.UnsafeCommand(name), error);
            Assert.Contains("Use the program itself (.exe) as the command", error.Message);
        }
        // A package that points outside its folder, one with another name, one for another command.
        Npm("a", "@openai/codex", "codex", """{"codex":"../../../../bin/node.exe"}""", "x.js");
        Npm("b", "@openai/codex", "other", """{"codex":"x.js"}""", "x.js");
        test.Write("", "c", "codex.cmd");
        test.Write("""{"name":"evil","bin":{"codex":"x.js"}}""", "c", "node_modules", "@openai", "codex", "package.json");
        test.Write("", "c", "node_modules", "@openai", "codex", "x.js");
        foreach (var (folder, name) in new[] { ("a", "codex"), ("b", "other"), ("c", "codex") })
            Assert.Equal(LaunchError.UnsafeCommand(name), Refused(() => AgentProgram.Find([name], Env(test[folder], test["bin"]))));
        foreach (var name in new[] { "cmd", "PowerShell", "pwsh", "bash", "wsl" })
        {
            test.Write("", "shells", name + ".exe");
            Assert.Equal(LaunchError.UnsafeCommand(name), Refused(() => AgentProgram.Find([name, "-c", "claude"], Env(test["shells"]))));
        }
    }

    private static TrackedPR Pr => new("PR_1", Guid.Empty, TestSupport.T0) { Repo = "octo-org/widgets", Number = 12, Title = "Add cache", Url = new("https://github.com/octo-org/widgets/pull/12"), AuthorLogin = "bob" };
    private Automation Rule(string prompt = "x", string? session = null, AgentKind agent = AgentKind.Claude, string command = "") =>
        new("Follow up", [EventKind.Comment], test.Path, prompt, Guid.NewGuid(), TestSupport.T0) { SessionID = session, Agent = agent, AgentCommand = command };
    private LaunchPlan Plan(Automation a, LaunchPlanner.Options? options = null) => LaunchPlanner.Plan(a, Pr, null, "dana", Guid.NewGuid().Lower(), test["runs"], test.Path, options);

    /// <summary>`IsValidSessionID("--resume")` is true, as in Swift; on a command line it would be an option.</summary>
    [Fact]
    public void ASessionIdIsNeverAnOption()
    {
        Assert.True(LaunchPlanner.IsValidSessionID("--resume"));
        foreach (var id in new[] { "--resume", "-c", "-" })
        {
            foreach (var agent in RawValue.All<AgentKind>())
            {
                Assert.Equal(LaunchError.BadSessionID(), Refused(() => Plan(Rule(session: id, agent: agent))));
                Assert.Equal(LaunchError.BadSessionID(), Refused(() => BackgroundPlanner.Arguments(agent, id, test["run"])));
                Assert.Equal(LaunchError.BadSessionID(), Refused(() => LaunchPlanner.AgentCommand(Rule(agent: agent), id, null)));
            }
            Assert.Equal(LaunchError.BadSessionID(), Refused(() => LaunchPlanner.AgentCommand(Rule(), null, id)));
        }
        Assert.Equal(["--resume", "sid-1"], Plan(Rule(session: "sid-1")).Arguments);
        Assert.Equal(["resume", "thread.2"], Plan(Rule(session: "thread.2", agent: AgentKind.Codex)).Arguments);
        // The id of a draft comes from the agent's answer and is an argument of Open Session.
        var answer = """{"session_id":"x","structured_output":{"summary":"s","verdict":"none","body":"b","comments":[]}}"""u8.ToArray();
        Assert.IsType<BackgroundError>(Record.Exception(() => BackgroundPlanner.Read(BackgroundAction.Review, AgentKind.Claude, answer, null, "--resume", "")));
    }

    [Fact]
    public void TheCommandIsAProgramAndArguments()
    {
        var plan = Plan(Rule(command: " \"C:\\Program Files\\x\\claude.exe\" --model \"a b\" "));
        Assert.Equal([@"C:\Program Files\x\claude.exe", "--model", "a b"], plan.Command);
        Assert.Equal(["claude"], Plan(Rule()).Command);
        Assert.Equal(["codex"], Plan(Rule(agent: AgentKind.Codex)).Command);
        var exe = test.Write("", "bin", "claude.exe");
        Assert.Equal([exe], Plan(Rule(), new() { Env = Env(test["bin"]) }).Command);
        // The folder it runs in is known here.
        test.Write("", "codex.exe");
        Assert.Equal(LaunchError.ProgramNotFound("codex"), Refused(() => Plan(Rule(agent: AgentKind.Codex), new() { Env = Env(test.Path) })));
    }

    /// <summary>Quotes count twice on the command line.</summary>
    [Fact]
    public void TheLineIsMeasuredAfterQuoting()
    {
        Assert.Equal(LaunchPlanner.MaxLine - "claude \"\"".Length, Plan(Rule(new string('a', LaunchPlanner.MaxLine - "claude \"\"".Length - 2) + " b")).PromptText.Length);
        Assert.Equal(LaunchError.Kinds.TooLong, Refused(() => Plan(Rule(new string('a', LaunchPlanner.MaxLine)))).Kind);
        Assert.Equal(LaunchError.Kinds.TooLong, Refused(() => Plan(Rule(new string('"', 16_000)))).Kind);
    }
}

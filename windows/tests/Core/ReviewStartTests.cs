using System.Text.RegularExpressions;

namespace PullPing.Tests;

/// <summary>New, the Mac has no such tests: what an attack review of the start of an agent found. Text from GitHub is never an option, a folder, a program or a command.</summary>
public sealed class ReviewStartTests : IDisposable
{
    private const string PowerShellLine = "pwsh.exe -NoExit -Command \"cd '{cwd}'; & {script}\"";
    private readonly TestFolder test = new();
    public void Dispose() => test.Dispose();

    private Dictionary<string, string> Env(params string[] folders) => test.Env(("PATH", string.Join(Path.PathSeparator, folders)));
    private static TrackedPR Pr => new("PR_1", Guid.Empty, TestSupport.T0)
    {
        Repo = "octo-org/widgets", Number = 12, Title = "Add cache", Url = new("https://github.com/octo-org/widgets/pull/12"), AuthorLogin = "bob",
    };
    private static Automation Rule(string cwd, string prompt = "x", string? session = null, string custom = "") => new("Follow up", [EventKind.Comment], cwd, prompt, Guid.NewGuid(), TestSupport.T0)
    {
        SessionID = session, Launcher = custom.Length > 0 ? Launcher.Custom : Launcher.Console, CustomCommand = custom,
    };
    private LaunchPlan Plan(Automation a, TrackedPR? pr = null, PREvent? e = null, LaunchPlanner.Options? options = null) =>
        LaunchPlanner.Plan(a, pr ?? Pr, e, "dana", Guid.NewGuid().Lower(), test["runs"], test.Path, options);
    private static LaunchError Refused(Func<object> start)
    {
        object? came = null;
        var error = Record.Exception(() => { came = start(); });
        Assert.True(error is LaunchError, error?.ToString() ?? $"not refused: {(came is LaunchPlan plan ? CommandLine.Join([.. plan.CustomLine, .. plan.Command]) : string.Join(" | ", (IEnumerable<string>)came!))}");
        return (LaunchError)error!;
    }

    // 1: a folder named after a branch, in the user's own terminal line.

    [Fact]
    public void AFolderNamedAfterABranchStartsNoSecondCommandOfWt()
    {
        const string branch = "fix;calc.exe";
        var main = test.Folder("code", "widgets");
        test.Write("[remote \"origin\"]\n\turl = https://github.com/octo-org/widgets.git\n", "code", "widgets", ".git", "config");
        test.Write("ref: refs/heads/main\n", "code", "widgets", ".git", "HEAD");
        var tree = test.Folder("wt", branch);
        var git = test.Write($"gitdir: {main}/.git/worktrees/one\n", "wt", branch, ".git");
        test.Write(git + "\n", "code", "widgets", ".git", "worktrees", "one", "gitdir");
        test.Write($"ref: refs/heads/{branch}\n", "code", "widgets", ".git", "worktrees", "one", "HEAD");
        test.Write("", "bin", "wt.exe");
        var plan = Plan(Rule("{worktree_dir}", custom: "wt.exe -w 0 new-tab -d {cwd} {script} ; focus-tab -t 0"), Pr with { HeadRef = branch },
            options: new() { Folders = new RepoFolders { Roots = [test["code"]] } });
        Assert.Equal(tree, plan.Cwd);
        var line = new TerminalLauncher(test["runs"], "/x/pullping.exe").Line(plan, Env(test["bin"]));
        Assert.Contains(tree.Replace(";", "\\;", StringComparison.Ordinal), line);
        // The one the user typed is meant.
        Assert.Equal([";"], line.Where(x => Regex.IsMatch(x, @"^;|[^\\];")));
    }

    /// <summary>New, resumed and take-over runs, and a shell that another terminal starts.</summary>
    [Theory]
    [InlineData(PowerShellLine)]
    [InlineData("wt.exe new-tab " + PowerShellLine)]
    [InlineData("cmd.exe /k cd /d {cwd} && {script}")]
    [InlineData("\"C:\\Program Files\\Git\\bin\\bash.exe\" -c \"cd '{cwd}' && {script}\"")]
    public void AFolderNamedAfterABranchIsNoShellCommand(string custom)
    {
        foreach (var name in new[] { "x';calc;'", "a&calc", "$(calc)", "x’;calc;’", "`calc`", "%calc%" })
        {
            var folder = test.Folder("wt", name);
            var runs = new (Automation Rule, LaunchPlanner.Options? Options)[]
            {
                (Rule(folder, custom: custom), null),
                (Rule(folder, session: "sid-1", custom: custom), null),
                (Rule(folder, custom: custom), new() { TakeOver = new("The session is gone.", []) }),
            };
            foreach (var (rule, options) in runs)
            {
                var error = Refused(() => Plan(rule, options: options));
                Assert.Equal(LaunchError.Kinds.UnsafeFolder, error.Kind);
                Assert.StartsWith($"The folder's name can't go into this command line: {folder}", error.Message);
            }
        }
    }

    [Fact]
    public void AnOrdinaryFolderGoesIntoAShellsLine()
    {
        var folder = test.Folder("wt", "fix_cache-2.1 שלום");
        Assert.Equal(["pwsh.exe", "-NoExit", "-Command"], Plan(Rule(folder, custom: PowerShellLine)).CustomLine.Take(3));
        Assert.Contains($"cd '{folder}'", Plan(Rule(folder, custom: PowerShellLine)).CustomLine[3], StringComparison.Ordinal);
        // Without the folder in it, and with a program that takes its arguments as they are, any name will do.
        var odd = test.Folder("wt", "a';b");
        Assert.Equal(["pwsh.exe", "-File", "my.ps1"], Plan(Rule(odd, custom: "pwsh.exe -File my.ps1")).CustomLine);
        Assert.Equal(["my-terminal", "--dir", odd], Plan(Rule(odd, custom: "my-terminal --dir {cwd}")).CustomLine);
    }

    // 2: a program that the repository brings.

    [Theory]
    [InlineData("bin")]
    [InlineData(".")]
    [InlineData("../repo")]
    [InlineData("node_modules/.bin")]
    public void NothingInTheRepositoryIsTheAgent(string entry)
    {
        var repo = test.Folder("repo");
        test.Write("ref: refs/heads/main\n", "repo", ".git", "HEAD");
        foreach (var x in new[] { "bin", "node_modules/.bin", "." }) test.Write("", ["repo", .. x.Split('/'), "claude.exe"]);
        Assert.Equal(LaunchError.ProgramNotFound("claude"), Refused(() => AgentProgram.Find(["claude"], Env(repo + "/" + entry), repo)));
        // Also when the agent runs in a folder of the clone.
        Assert.Equal(LaunchError.ProgramNotFound("claude"), Refused(() => AgentProgram.Find(["claude"], Env(repo + "/" + entry), test.Folder("repo", "src"))));
    }

    /// <summary>The fallback folder is the user's own, and some keep it in git: his programs are in there.</summary>
    [Fact]
    public void ProgramsInTheUsersOwnFolderAreFound()
    {
        var own = test.Write("", ".local", "bin", "claude.exe");
        Assert.Equal([own], AgentProgram.Find(["claude"], Env(test[".local", "bin"]), test.Path));
        test.Write("ref: refs/heads/main\n", ".git", "HEAD");
        Assert.Equal([own], AgentProgram.Find(["claude"], Env(test[".local", "bin"]), test.Path));
    }

    // 3 and 4: programs that read their arguments as commands, by name and behind a link.

    [Theory]
    [InlineData("wt")]
    [InlineData("ssh")]
    [InlineData("git-bash")]
    public void AProgramThatHandsItsLineOnIsRefused(string name)
    {
        test.Write("", "bin", name + ".exe");
        var a = Rule(test.Path, "Look at {title}") with { AgentCommand = name + " claude" };
        var error = Refused(() => Plan(a, Pr with { Title = "x ; calc.exe" }, options: new() { Env = Env(test["bin"]) }));
        Assert.Equal(LaunchError.UnsafeCommand(name, shell: true), error);
        Assert.StartsWith($"{name} hands its arguments to a shell", error.Message);
    }

    /// <summary>As Volta puts `codex.exe` and `node.exe` in its folder: links to one program that starts the real one through `cmd`.</summary>
    [Fact]
    public void AFrontForCmdIsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "a link needs a right that few users have");
        var shim = test.Write("", "volta", "volta-shim.exe");
        foreach (var name in new[] { "codex", "node" }) File.CreateSymbolicLink(Path.Combine(test.Folder("bin"), name + ".exe"), shim);
        Assert.Equal(LaunchError.UnsafeCommand("codex", shell: true), Refused(() => AgentProgram.Find(["codex"], Env(test["bin"]))));
        // The Node that would run npm's package.
        test.Write("", "npm", "claude.cmd");
        test.Write("""{"name":"@anthropic-ai/claude-code","bin":{"claude":"cli.js"}}""", "npm", "node_modules", "@anthropic-ai", "claude-code", "package.json");
        test.Write("", "npm", "node_modules", "@anthropic-ai", "claude-code", "cli.js");
        Assert.Equal(LaunchError.UnsafeCommand("node", shell: true), Refused(() => AgentProgram.Find(["claude"], Env(test["npm"], test["bin"]))));
        // Any other link is the program it is.
        var real = test.Write("", "tools", "claude-2.exe");
        var link = Path.Combine(test.Folder("links"), "claude.exe");
        File.CreateSymbolicLink(link, real);
        Assert.Equal([link], AgentProgram.Find(["claude"], Env(test["links"])));
    }

    // 5: a comment as long as GitHub takes it, in few letters.

    [Fact]
    public void ALongLetterInACommentDoesNotStopTheRun()
    {
        var comment = "please look" + string.Concat(Enumerable.Repeat("a" + new string('\u0301', 500), 80));
        Assert.True(comment.Length < 65_536);
        var e = new PREvent("e1", "PR_1", EventKind.Comment, "mallory", TestSupport.T0, EventEngine.FirstLine(comment), null, false);
        Assert.StartsWith("Look at https://github.com/octo-org/widgets/pull/12: please look", Plan(Rule(test.Path, "Look at {pr_url}: {summary}"), e: e).PromptText);
        // Eight `char`s for a letter, and never half of a pair.
        var tones = string.Concat(Enumerable.Repeat("🏽", 40));
        Assert.Equal(1, Text.Count("a" + tones));
        Assert.Equal("a🏽🏽🏽", PromptTemplate.Clean("a" + tones, 1));
        Assert.Equal("👍🏽👍🏽", PromptTemplate.Clean("👍🏽👍🏽👍🏽", 2));
    }

    // 6: claimed, and then the package could not be read.

    [Fact]
    public void APackageThatIsBeingUpdatedIsAnEnd()
    {
        test.Write("@echo off", "npm", "claude.cmd");
        var about = test.Write("""{"name":"@anthropic-ai/claude-code","bin":{"claude":"cli.js"}}""", "npm", "node_modules", "@anthropic-ai", "claude-code", "package.json");
        // On Windows npm holds it.
        using var held = OperatingSystem.IsWindows() ? new FileStream(about, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(about, UnixFileMode.None);
        var (runs, id) = (test["data", "runs"], Guid.NewGuid().Lower());
        var plan = new LaunchPlan(id, test.Folder("work"), "t", "Do it", AgentRun.PromptPath(runs, id), [test["npm", "claude.cmd"]], [], Launcher.Console, []);
        Files.Write(AgentRun.PromptPath(runs, id), "Do it"u8.ToArray());
        Files.Write(AgentRun.RecordPath(runs, id), Json.Bytes(plan.ToJson(), JsonStyle.Pretties));
        Assert.Equal(AgentRun.NotStarted, AgentRun.Run(id, shell: false, runsDir: runs));
        Assert.True(File.Exists(AgentRun.ClaimedPath(runs, id)));
        Assert.Equal(AgentRun.NotStarted, DeliveryDesk.ReadExit(AgentRun.ExitPath(runs, id))?.Code);
        Assert.False(File.Exists(AgentRun.StartedPath(runs, id)));
    }
}

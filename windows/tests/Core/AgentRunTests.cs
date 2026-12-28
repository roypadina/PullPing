using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace PullPing.Tests;

/// <summary>
/// This test program started again as something else: `agent-run &lt;id&gt;` is the verb without the shell afterwards, `stand-in &lt;file&gt; &lt;exit code&gt; &lt;ms&gt; …` is an
/// agent that writes down how it was started, waits and ends. Never a real agent.
/// </summary>
internal static class StandIn
{
    internal const string Agent = "stand-in", Parent = "stand-in-parent", Copy = "stand-in-copy", Tree = "stand-in-tree";
    internal static string Self => Environment.ProcessPath!;

    [ModuleInitializer]
    internal static void Start()
    {
        var args = Environment.GetCommandLineArgs()[1..];
        if (args.Length == 0) return;
        switch (args[0])
        {
            case AgentRun.Verb: Environment.Exit(AgentRun.Run(args[1], shell: false)); break;
            case Agent:
                Files.Write(args[1], Json.Bytes(Json.Object(("arguments", Json.Array(args)), ("folder", Environment.CurrentDirectory), ("pid", Environment.ProcessId),
                    ("environment", Json.Map(Paths.Environment, x => x))), JsonStyle.Live));
                Thread.Sleep(int.Parse(args[3]));
                Environment.Exit(int.Parse(args[2]));
                break;
            case Parent:  // starts another one and stays
                using (var child = Process.Start(new ProcessStartInfo(Self, [Agent, args[1], "0", "60000"]))!) child.WaitForExit();
                Environment.Exit(0);
                break;
            case Copy:
                Console.Error.Write("trouble");
                using (var from = Console.OpenStandardInput()) using (var to = Console.OpenStandardOutput()) from.CopyTo(to);
                Environment.Exit(7);
                break;
            case Tree:  // a PullPing that starts a tree: <folder> <file of the child>
                Files.Write(Path.Combine(args[1], "in"), []);
                using (var tree = ProcessTree.Start([Self, Parent, args[2]], args[1], Paths.Environment, Path.Combine(args[1], "in"), Path.Combine(args[1], "out"), Path.Combine(args[1], "err")))
                    Thread.Sleep(60_000);
                Environment.Exit(0);
                break;
        }
    }

    internal static JsonObject Wait(string file, int seconds = 30)
    {
        Until(() => File.Exists(file), $"no {Path.GetFileName(file)}", seconds);
        return Json.Object(Json.Parse(Files.Read(file)!));
    }

    internal static void Until(Func<bool> done, string otherwise, int seconds = 30)
    {
        for (var clock = Stopwatch.StartNew(); !done(); Thread.Sleep(20)) Assert.True(clock.Elapsed.TotalSeconds < seconds, otherwise);
    }

    internal static bool Runs(int pid) => Processes.Current.Read(pid) is not null;
}

public sealed class AgentRunTests : IDisposable
{
    private const string Nasty = "\n--settings={\"hooks\":{}} \"quoted\" back\\slash\\\\\" %PATH% & calc | $(id) `id` ^ ; שלום 😀 !x!\nsecond line\t'end'\\";
    private readonly TestFolder test = new();
    private string Runs => test["data", "runs"];
    private string Seen => test["seen.json"];
    public void Dispose() => test.Dispose();

    /// <summary>Written as the launcher does.</summary>
    private LaunchPlan Save(string prompt = "Do it", int exit = 0, int wait = 0, IReadOnlyList<string>? command = null, string? cwd = null, Func<LaunchPlan, LaunchPlan>? change = null)
    {
        var id = Guid.NewGuid().Lower();
        var plan = new LaunchPlan(id, cwd ?? test.Folder("work ש"), "PullPing: octo-org/widgets #1", prompt, AgentRun.PromptPath(Runs, id),
            (command ?? [StandIn.Self, StandIn.Agent, Seen, $"{exit}", $"{wait}"]).ToValueList(), ["--resume", "sid-1"], Launcher.Console, []);
        plan = change?.Invoke(plan) ?? plan;
        Files.Write(AgentRun.PromptPath(Runs, id), Encoding.UTF8.GetBytes(prompt));
        Files.Write(AgentRun.RecordPath(Runs, id), Json.Bytes(plan.ToJson(), JsonStyle.Pretties));
        return plan;
    }

    private Process Begin(string id, params (string Name, string Value)[] more)
    {
        var info = new ProcessStartInfo(StandIn.Self, [AgentRun.Verb, id]) { RedirectStandardError = true, RedirectStandardOutput = true };
        info.Environment["PULLPING_HOME"] = test["data"];
        info.Environment.Remove("PULLPING_AUTOMATIONS");
        foreach (var (name, value) in more) info.Environment[name] = value;
        return Process.Start(info)!;
    }

    private (int Code, string Error) Run(string id, params (string Name, string Value)[] more)
    {
        using var process = Begin(id, more);
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, error);
    }

    private string[] Exit(string id) => Encoding.UTF8.GetString(Files.Read(AgentRun.ExitPath(Runs, id))!).Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void TheAgentGetsItsArgumentsFolderAndPrompt()
    {
        var plan = Save(Nasty + "\n\n", exit: 3);
        var (code, error) = Run(plan.RunID, ("CLAUDE_CODE_SESSION_ID", "outer"), ("codex_home_x", "outer"), ("SESSIONHOPPER_PROFILE", "outer"), ("KEPT_BY_TEST", "yes"));
        Assert.Equal((3, ""), (code, error));
        var seen = StandIn.Wait(Seen);
        // Byte for byte; only the line ends at the end go, as in the Mac's `"$(< file)"`.
        Assert.Equal([StandIn.Agent, Seen, "3", "0", "--resume", "sid-1", Nasty], seen.Need("arguments", Json.Texts));
        Assert.True(Paths.Same(plan.Cwd, seen.Need("folder", Json.Text)));
        var env = seen.Need("environment", x => Json.Map(x, Json.Text));
        Assert.Equal("yes", env.Find("KEPT_BY_TEST"));
        Assert.Equal(test["data"], env.Find("PULLPING_HOME"));
        Assert.DoesNotContain("outer", env.Values);
        var agent = AgentRun.AgentOf(Runs, plan.RunID)!;
        Assert.Equal(seen.Need("pid", Json.Int), agent.Pid);
        Assert.InRange(DateTimeOffset.UtcNow.Unix() - agent.Started, -5, 60);
        Assert.Equal("3", Exit(plan.RunID)[0]);
        Assert.InRange(int.Parse(Exit(plan.RunID)[1]), 0, 30);
    }

    [Fact]
    public void ARunWithoutAPromptHasNoArgumentForIt()
    {
        var plan = Save(change: x => x with { PromptPath = "" });
        Assert.Equal(0, Run(plan.RunID).Code);
        Assert.Equal("sid-1", StandIn.Wait(Seen).Need("arguments", Json.Texts)[^1]);
    }

    [Fact]
    public void ASecondCallStartsNothing()
    {
        var plan = Save();
        Assert.Equal(0, Run(plan.RunID).Code);
        File.Delete(Seen);
        var end = Exit(plan.RunID);
        var (code, error) = Run(plan.RunID);
        Assert.Equal(1, code);
        Assert.Contains("this run was started already", error);
        Assert.False(File.Exists(Seen));
        Assert.Equal(end, Exit(plan.RunID));
    }

    [Fact]
    public void ManyCallsAtOnceStartOneAgent()
    {
        var plan = Save(wait: 300);
        var all = Enumerable.Range(0, 5).Select(_ => Begin(plan.RunID)).ToList();
        var refused = all.Count(x => x.StandardError.ReadToEnd().Contains("started already", StringComparison.Ordinal));
        Assert.Equal(4, refused);
        foreach (var one in all) one.Dispose();
    }

    [Fact]
    public void OnlyAWholeRecordStarts()
    {
        foreach (var id in new[] { "", "RUN", "../x", "--help", Guid.NewGuid().Upper(), $"{Guid.NewGuid().Lower()}\n", $"{{{Guid.NewGuid().Lower()}}}" })
        {
            Assert.False(AgentRun.IsValidID(id));
            Assert.Equal(1, AgentRun.Run(id, shell: false, runsDir: Runs));
        }
        Assert.Equal(1, AgentRun.Run(Guid.NewGuid().Lower(), shell: false, runsDir: Runs));
        Func<LaunchPlan, LaunchPlan>[] broken =
        [
            x => x with { RunID = Guid.NewGuid().Lower() }, x => x with { Command = [] }, x => x with { Cwd = "work" }, x => x with { PromptPath = test["elsewhere.md"] },
        ];
        foreach (var change in broken)
        {
            var id = "";
            Save(change: x => { id = x.RunID; return change(x); });
            Assert.Equal(1, AgentRun.Run(id, shell: false, runsDir: Runs));
            Assert.False(File.Exists(AgentRun.ClaimedPath(Runs, id)));
        }
        var half = Save();
        var record = AgentRun.RecordPath(Runs, half.RunID);
        var bytes = File.ReadAllBytes(record);
        File.WriteAllBytes(record, bytes[..(bytes.Length / 2)]);
        Assert.Equal(1, AgentRun.Run(half.RunID, shell: false, runsDir: Runs));
        var alone = Save();
        File.Delete(alone.PromptPath);
        Assert.Equal(1, AgentRun.Run(alone.RunID, shell: false, runsDir: Runs));
        Assert.False(File.Exists(Seen));
    }

    [Fact]
    public void AnAgentThatCannotStartHasAnEnd()
    {
        LaunchPlan[] plans = [Save(command: ["no-such-agent"]), Save(command: [test.Write("@echo off", "agent.cmd")]), Save(cwd: test["gone"]), Save(new string('"', 20_000))];
        foreach (var plan in plans)
        {
            var (code, error) = Run(plan.RunID);
            Assert.Equal(AgentRun.NotStarted, code);
            Assert.Contains("the agent did not start", error);
            Assert.Equal("127", Exit(plan.RunID)[0]);
            Assert.Null(AgentRun.AgentOf(Runs, plan.RunID));
        }
        Assert.False(File.Exists(Seen));
    }

    /// <summary>Killed without a word: the agent is known, its end is not, and the run does not start again.</summary>
    [Fact]
    public void AKilledRunStaysClaimed()
    {
        var plan = Save(wait: 60_000);
        using var run = Begin(plan.RunID);
        var pid = StandIn.Wait(Seen).Need("pid", Json.Int);
        StandIn.Until(() => AgentRun.AgentOf(Runs, plan.RunID) is not null, "the agent was not written down");
        run.Kill();
        run.WaitForExit();
        try
        {
            Assert.False(File.Exists(AgentRun.ExitPath(Runs, plan.RunID)));
            Assert.True(LiveProcess.IsAlive(pid, AgentRun.AgentOf(Runs, plan.RunID)!.Started, Processes.Current));
            Assert.Equal(1, Run(plan.RunID).Code);
        }
        finally { using var agent = Process.GetProcessById(pid); agent.Kill(); }
    }

    /// <summary>Ctrl+C is the agent's; a closed window still leaves an end.</summary>
    [Fact]
    public void SignalsOffWindows()
    {
        if (OperatingSystem.IsWindows()) return;
        var plan = Save(wait: 60_000);
        using var run = Begin(plan.RunID);
        var pid = StandIn.Wait(Seen).Need("pid", Json.Int);
        try
        {
            StartedProgram.Signal(run.Id, 2);
            Assert.False(run.WaitForExit(500));
            StartedProgram.Signal(run.Id, 1);
            Assert.True(run.WaitForExit(10_000));
            Assert.Equal("129", Exit(plan.RunID)[0]);
        }
        finally { StartedProgram.Signal(pid, 9); }
    }

    /// <summary>A real console window, without a screen to show it on: closing it writes the end.</summary>
    [Fact]
    public void AClosedWindowHasAnEnd()
    {
        if (!OperatingSystem.IsWindows()) return;
        var plan = Save(wait: 60_000);
        var env = new Dictionary<string, string>(Paths.Environment, StringComparer.OrdinalIgnoreCase) { ["PULLPING_HOME"] = test["data"] };
        env.Remove("PULLPING_AUTOMATIONS");
        using var run = StartedProgram.Start([StandIn.Self, AgentRun.Verb, plan.RunID], test.Path, env, keep: true);
        var pid = StandIn.Wait(Seen).Need("pid", Json.Int);
        _ = FreeConsole();
        Assert.True(AttachConsole(run.Pid));
        var window = GetConsoleWindow();
        _ = FreeConsole();
        _ = AttachConsole(-1);
        Assert.NotEqual(0, window);
        Assert.True(PostMessage(window, 0x10, 0, 0));  // WM_CLOSE
        Assert.True(run.Wait(TimeSpan.FromSeconds(20)));
        Assert.NotEqual("0", Exit(plan.RunID)[0]);
        StandIn.Until(() => !StandIn.Runs(pid), "the agent outlived its window");
    }

    [Fact]
    public void TheEnvironmentIsTheUsersOwn()
    {
        var env = AgentRun.UserEnvironment();
        Assert.Contains("PATH", env.Keys, StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return;
        Assert.DoesNotContain("%SystemRoot%", env["PATH"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"\system32", env["PATH"], StringComparison.OrdinalIgnoreCase);
        foreach (var name in new[] { "USERPROFILE", "LOCALAPPDATA", "SystemRoot" }) Assert.True(env.ContainsKey(name), name);
    }

    [DllImport("kernel32")] private static extern int FreeConsole();
    [DllImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachConsole(int pid);
    [DllImport("kernel32")] private static extern nint GetConsoleWindow();
    [DllImport("user32", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint window, uint message, nint a, nint b);
}

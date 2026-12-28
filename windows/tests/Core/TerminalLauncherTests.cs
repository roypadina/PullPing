using System.Text;

namespace PullPing.Tests;

/// <summary>Windows Terminal is never started here: its line is checked. A new console is, on Windows, with this test program as `pullping.exe`.</summary>
public sealed class TerminalLauncherTests : IDisposable
{
    private const string Prompt = "\n--evil \"title\" & calc שלום";
    private readonly TestFolder test = new();
    private string Runs => test["data", "runs"];
    private string Seen => test["seen.json"];
    public void Dispose() => test.Dispose();

    private Dictionary<string, string> Env => new(Paths.Environment, StringComparer.OrdinalIgnoreCase) { ["PULLPING_HOME"] = test["data"], ["PULLPING_AUTOMATIONS"] = "" };
    private TerminalLauncher Launcher(int seconds = 30, string? program = null) => new(Runs, program ?? StandIn.Self) { UserEnvironment = _ => Env, Limit = TimeSpan.FromSeconds(seconds) };
    private LaunchPlan Plan(Launcher launcher, params string[] line)
    {
        var id = Guid.NewGuid().Lower();
        return new(id, test.Folder("work ש; x"), "PullPing: octo-org/widgets #1", Prompt, AgentRun.PromptPath(Runs, id), [StandIn.Self, StandIn.Agent, Seen, "0", "0"], [], launcher,
            line.Select(x => x == "{id}" ? id : x).ToValueList());
    }

    [Fact]
    public async Task AConsoleRunsTheAgent()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var focus in RawValue.All<OpenFocus>())
        {
            var plan = Plan(PullPing.Launcher.Console) with { Focus = focus };
            Assert.Equal((null, ""), await Launcher().Launch(plan));
            Assert.Equal(Prompt, StandIn.Wait(Seen).Need("arguments", Json.Texts)[^1]);
            StandIn.Until(() => File.Exists(AgentRun.ExitPath(Runs, plan.RunID)), "no end");
            File.Delete(Seen);
        }
    }

    [Fact]
    public async Task TheFilesHoldTheRunAndAnIdIsLaunchedOnce()
    {
        var plan = Plan(PullPing.Launcher.Custom, StandIn.Self, AgentRun.Verb, "{id}");
        Assert.Equal((null, ""), await Launcher().Launch(plan));
        Assert.Equal(Prompt, StandIn.Wait(Seen).Need("arguments", Json.Texts)[^1]);
        Assert.Equal(Prompt, Encoding.UTF8.GetString(Files.Read(plan.PromptPath)!));
        var saved = LaunchPlan.FromJson(Json.Parse(Files.Read(AgentRun.RecordPath(Runs, plan.RunID))!));
        Assert.Equal(plan with { PromptText = "" }, saved);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(plan.PromptPath));
        Assert.Contains("launched already", (await Launcher().Launch(plan)).Error);
    }

    /// <summary>The text of a pull request is in none of the lines, and `;` never starts a second command of `wt.exe`.</summary>
    [Fact]
    public void WhatATerminalGets()
    {
        var plan = Plan(PullPing.Launcher.Console);
        Assert.Equal([StandIn.Self, "agent-run", plan.RunID], Launcher().Line(plan, Env));
        Assert.EndsWith("pullping.exe", AgentRun.Program);
        Assert.True(Path.IsPathFullyQualified(AgentRun.Program));
        foreach (var other in new[] { PullPing.Launcher.Terminal, PullPing.Launcher.Ghostex })
        {
            Assert.False(Launcher().IsInstalled(other));
            Assert.Equal(LaunchError.NotInstalled(other.Title), Record.Exception(() => Launcher().Line(plan with { Launcher = other }, Env)));
        }
        if (!OperatingSystem.IsWindows()) return;
        var wt = test.Write("", "bin", "wt.exe");
        Assert.Equal([wt, "-w", "new", "new-tab", "--title", "PullPing: octo-org/widgets #1", "-d", plan.Cwd.Replace(";", "\\;"), @"C:\a\;b\pullping.exe", "agent-run", plan.RunID],
            Launcher(program: @"C:\a;b\pullping.exe").Line(plan with { Launcher = PullPing.Launcher.WindowsTerminal }, new Dictionary<string, string> { ["PATH"] = test["bin"] }));
    }

    /// <summary>Split first, then filled in: a value never becomes two arguments, `{script}` alone is the program and its two.</summary>
    [Fact]
    public void ACustomLineIsFilledInPerArgument()
    {
        var folder = test.Folder("my work ש");
        var rule = new Automation("Rule", [EventKind.Comment], folder, "{title}", Guid.NewGuid(), TestSupport.T0)
        { Launcher = PullPing.Launcher.Custom, CustomCommand = " \"C:\\my term\\t.exe\" --cwd={cwd} -t {title} -p {prompt_file} --run={script} {agent_command} {pr_url} -- {script} " };
        var pr = new TrackedPR("PR_1", Guid.Empty, TestSupport.T0) { Repo = "octo-org/widgets", Number = 12, Title = "\" & calc {cwd}", Url = new("https://github.com/octo-org/widgets/pull/12") };
        var id = Guid.NewGuid().Lower();
        var plan = LaunchPlanner.Plan(rule, pr, null, "dana", id, Runs, test.Path);
        Assert.Equal([@"C:\my term\t.exe", $"--cwd={folder}", "-t", "PullPing: octo-org/widgets #12", "-p", AgentRun.PromptPath(Runs, id), $"--run={CommandLine.Join(AgentRun.Line(id))}", "claude", "{pr_url}", "--",
            AgentRun.Program, "agent-run", id], plan.CustomLine);
        Assert.DoesNotContain("calc", string.Concat(plan.CustomLine));
        Assert.Equal("\n\" & calc {cwd}", plan.PromptText);
    }

    /// <summary>After an error the run can't start any more, also when its window comes late.</summary>
    [Fact]
    public async Task AFailedStarterLeavesNothingBehind()
    {
        var failed = Plan(PullPing.Launcher.Custom, StandIn.Self, StandIn.Agent, test["a.json"], "3", "0");
        Assert.Equal("The launcher exited with status 3", (await Launcher().Launch(failed)).Error);
        var slow = Plan(PullPing.Launcher.Custom, StandIn.Self, StandIn.Agent, test["b.json"], "0", "60000");
        Assert.Equal("The launcher did not finish within 2 seconds", (await Launcher(2).Launch(slow)).Error);
        var pid = StandIn.Wait(test["b.json"]).Need("pid", Json.Int);
        StandIn.Until(() => !StandIn.Runs(pid), "the starter still runs");
        foreach (var plan in new[] { failed, slow }) Assert.Equal(1, AgentRun.Run(plan.RunID, shell: false, runsDir: Runs));
        Assert.False(File.Exists(Seen));

        var script = test.Write("@echo off", "open.cmd");
        Assert.Equal(LaunchError.UnsafeCommand(script).Message, (await Launcher().Launch(Plan(PullPing.Launcher.Custom, script))).Error);
        Assert.Equal("no-such-terminal was not found in PATH", (await Launcher().Launch(Plan(PullPing.Launcher.Custom, "no-such-terminal"))).Error);
        Assert.Contains("Shorten the prompt", (await Launcher().Launch(Plan(PullPing.Launcher.Custom, StandIn.Self) with { PromptText = new('x', 40_000) })).Error);
        Assert.Contains("the run id is wrong", (await Launcher().Launch(Plan(PullPing.Launcher.Console) with { RunID = "../x" })).Error);
    }

    /// <summary>A terminal that stays as long as its window: the claim says that it opened, and it is left alone.</summary>
    [Fact]
    public async Task ATerminalThatStaysIsNoFailure()
    {
        var plan = Plan(PullPing.Launcher.Custom, StandIn.Self, AgentRun.Verb, "{id}") with { Command = [StandIn.Self, StandIn.Agent, Seen, "5", "1500"] };
        Assert.Equal((null, ""), await Launcher().Launch(plan));
        Assert.False(File.Exists(AgentRun.ExitPath(Runs, plan.RunID)));
        StandIn.Until(() => Files.Read(AgentRun.ExitPath(Runs, plan.RunID)) is { } end && Encoding.UTF8.GetString(end).StartsWith("5 ", StringComparison.Ordinal), "no end");
    }

    [Fact]
    public void OldRunsGoAfterSevenDays()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (name, days) in new[] { ("old.json", 8), ("old.prompt.md", 7.1), ("new.json", 6.9) }) File.SetLastWriteTimeUtc(test.Write("x", "runs", name), now.UtcDateTime.AddDays(-days));
        test.Write("x", "runs", "folder", "draft.json");
        Directory.SetLastWriteTimeUtc(test["runs", "folder"], now.UtcDateTime.AddDays(-8));
        TerminalLauncher.RemoveOldRuns(test["runs"], now);
        Assert.Equal(["new.json"], Directory.EnumerateFileSystemEntries(test["runs"]).Select(x => Path.GetFileName(x)));
        TerminalLauncher.RemoveOldRuns(test["no runs"], now);
    }
}

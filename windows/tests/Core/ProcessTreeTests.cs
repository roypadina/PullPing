using System.Diagnostics;

namespace PullPing.Tests;

/// <summary>Real processes: this test program as a stand-in (`StandIn`).</summary>
public sealed class ProcessTreeTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
    private readonly TestFolder test = new();
    private string Seen => test["child.json"];
    public void Dispose() => test.Dispose();

    private ProcessTree Start(params string[] command) => ProcessTree.Start(command, test.Path, Paths.Environment, test.Write("שלום\nprompt", "in"), test["out"], test["err"]);

    private string Written(string name) => System.Text.Encoding.UTF8.GetString(Files.Read(test[name])!);

    [Fact]
    public async Task InputOutputErrorsAndTheExitCode()
    {
        using var tree = Start(StandIn.Self, StandIn.Copy);
        Assert.Equal(7, await tree.Wait(Long));
        Assert.Equal("שלום\nprompt", Written("out"));
        Assert.Equal("trouble", Written("err"));
        tree.Stop();
        tree.Dispose();
        tree.Stop();  // after its end, and again: nothing
    }

    [Fact]
    public async Task ArgumentsAndFolderArriveWhole()
    {
        string[] odd = ["", "a b", "\"q\" \\\" \\", "%PATH% & | $(x) ^ ;", "שלום 😀", "--json-schema={\"a\":[1]}", "end\\"];
        using var tree = Start([StandIn.Self, StandIn.Agent, Seen, "0", "0", .. odd]);
        Assert.Equal(0, await tree.Wait(Long));
        var seen = StandIn.Wait(Seen);
        Assert.Equal(odd, seen.Need("arguments", Json.Texts).Skip(4));
        Assert.True(Paths.Same(test.Path, seen.Need("folder", Json.Text)));
    }

    [Fact]
    public async Task AProgramPathWithSpacesAndHebrew()
    {
        var program = test[OperatingSystem.IsWindows() ? "my שלום tool.exe" : "my שלום tool"];
        if (OperatingSystem.IsWindows()) File.Copy(Path.Combine(Environment.SystemDirectory, "whoami.exe"), program);
        else File.CreateSymbolicLink(program, "/usr/bin/whoami");
        using var tree = Start(program);
        Assert.Equal(0, await tree.Wait(Long));
        Assert.Contains(Environment.UserName, Written("out"), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What the program started ends too: at the time limit, on Stop, and when the program ends before it.</summary>
    [Theory]
    [InlineData("limit"), InlineData("stop"), InlineData("dispose")]
    public async Task NothingOutlivesIt(string how)
    {
        using var tree = Start(StandIn.Self, StandIn.Parent, Seen);
        var child = StandIn.Wait(Seen).Need("pid", Json.Int);
        Assert.NotEqual(tree.Pid, child);
        Assert.True(StandIn.Runs(child));
        if (how == "limit") Assert.Null(await tree.Wait(TimeSpan.FromMilliseconds(200)));
        else if (how == "stop")
        {
            var end = tree.Wait(Long);
            tree.Stop();
            Assert.NotEqual(0, await end);
        }
        else tree.Dispose();
        // After `Wait` nobody writes in the files any more.
        if (OperatingSystem.IsWindows() && how == "limit") Assert.False(StandIn.Runs(child));
        StandIn.Until(() => !StandIn.Runs(child) && !StandIn.Runs(tree.Pid), "a program outlived its tree");
    }

    /// <summary>PullPing is killed: Windows closes its job, and everything in it ends.</summary>
    [Fact]
    public void ItEndsWithPullPing()
    {
        if (!OperatingSystem.IsWindows()) return;  // a process group outlives its starter
        using var app = Process.Start(new ProcessStartInfo(StandIn.Self, [StandIn.Tree, test.Path, Seen]))!;
        var child = StandIn.Wait(Seen).Need("pid", Json.Int);
        Assert.True(StandIn.Runs(child));
        app.Kill();
        StandIn.Until(() => !StandIn.Runs(child), "the agent outlived PullPing");
    }

    [Fact]
    public void WhatCannotStartSaysSo()
    {
        Assert.Equal(LaunchError.ProgramNotFound("no-such-agent"), Record.Exception(() => Start("no-such-agent")));
        var script = test.Write("@echo off", "x.cmd");
        Assert.Equal(LaunchError.UnsafeCommand(script), Record.Exception(() => Start(script)));
        if (!OperatingSystem.IsWindows()) return;
        var broken = test.Write("no program", "broken.exe");
        Assert.IsType<System.ComponentModel.Win32Exception>(Record.Exception(() => Start(broken)));
    }
}

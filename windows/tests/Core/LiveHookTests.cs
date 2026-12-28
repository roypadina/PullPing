using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;
using static PullPing.Tests.LiveTests;

namespace PullPing.Tests;

public sealed class LiveHookTests : IDisposable
{
    private readonly LiveTestWorld world = new();
    private Live Live => world.Live;

    public void Dispose() => world.Dispose();

    private string Hook(string name, LiveProcess process, (string Key, string Value)[]? input = null,
        IReadOnlyDictionary<string, string>? env = null, DateTimeOffset? at = null)
    {
        var payload = Json.Object(("session_id", "conv-a"), ("cwd", world.Folder["work"]));
        foreach (var (key, value) in input ?? []) payload[key] = value;
        return LiveCLI.Hook(name, Json.Bytes(payload, JsonStyle.Line), env ?? world.Env(), process, world.Store.File, at ?? T0, world.Processes);
    }

    private static JsonObject Object(string output, string? key = null)
    {
        Assert.DoesNotContain('\n', output);
        var all = Json.Object(Json.Parse(Encoding.UTF8.GetBytes(output)));
        return key is null ? all : Json.Object(all[key]);
    }

    [Fact]
    public void TestSessionStartRegistersSilently()
    {
        var p = world.Process();
        var root = world.Folder["plugin"];
        var transcript = world.Folder["t.jsonl"];
        world.Folder.Write("""{"name":"pullping","version":"9.8.7"}""", "plugin", ".claude-plugin", "plugin.json");
        var env = world.Env(("CLAUDE_PLUGIN_ROOT", root));
        Assert.Empty(Hook("session-start", p, [("session_title", "Fix\nit"), ("transcript_path", transcript), ("source", "startup")], env));
        Assert.Equal(new LiveAgent("claude", p.Pid, p.Started, "conv-a", world.Folder["work"], T0, Name: "Fix it",
            ConfigDir: env["CLAUDE_CONFIG_DIR"], Transcript: transcript, PluginVersion: "9.8.7"), Live.Registered(p.Pid));
        Assert.Empty(Hook("session-start", p, [("session_id", "conv-b"), ("cwd", world.Folder["elsewhere"])]));
        var next = Live.Registered(p.Pid);
        Assert.NotNull(next);
        Assert.Equal("conv-b", next.Conversation);
        Assert.Equal(world.Folder["work"], next.Cwd);
        Assert.Empty(next.Name);
    }

    [Fact]
    public void TestNameFromTheSessionFileThenTheEndOfTheTranscript()
    {
        var p = world.Process();
        var transcript = world.Folder.Write("""{"customTitle":"Too early"}""" + new string(' ', 300_000)
            + "\n{\"customTitle\":\"Old\"}\n{\"customTitle\":\"From the transcript\"}\n{\"aiTitle\":\"AI\"}\n", "t.jsonl");
        Hook("stop", p, [("transcript_path", transcript)]);
        Assert.Equal("From the transcript", Live.Registered(p.Pid)?.Name);
        var file = world.Folder.Write("""{"pid":1,"name":"From the file"}""", "config", "sessions", $"{p.Pid}.json");
        Hook("stop", p, [("transcript_path", transcript)]);
        Assert.Equal("From the file", Live.Registered(p.Pid)?.Name);
        File.Delete(file);
        Hook("stop", p, [("transcript_path", world.Folder["gone"])]);
        Assert.Equal("From the file", Live.Registered(p.Pid)?.Name);
    }

    [Fact]
    public void TestSessionStartTellsALinkedSession()
    {
        var p = world.Process();
        world.Store.Mutate(f => f.SetLink(new(new("octo-org/widgets", 12), AgentKind.Claude, "conv-a", world.Folder["work"], T0, "cli", "")));
        var before = File.ReadAllBytes(world.Store.File!);
        var output = Object(Hook("session-start", p), "hookSpecificOutput");
        Assert.Equal("SessionStart", Json.Text(output["hookEventName"]));
        var text = Json.Text(output["additionalContext"]);
        Assert.Equal(3, Text.Lines(text).Count());
        foreach (var part in new[] { "octo-org/widgets #12", "pullping live show", "pullping live status" }) Assert.Contains(part, text);
        Assert.Equal(before, File.ReadAllBytes(world.Store.File!));
        Assert.Empty(Hook("session-start", p, [("session_id", "conv-b")]));
    }

    [Fact]
    public void TestSessionStartWarnsAboutASecondCopy()
    {
        var first = world.Agent();
        var p = world.Process();
        var text = Json.Text(Object(Hook("session-start", p), "hookSpecificOutput")["additionalContext"]);
        Assert.Contains($"already open in another window (process {first.Pid}, folder {world.Folder["work"]})", text);
        world.Processes.End(first.Pid);
        Assert.Empty(Hook("session-start", p));
    }

    [Fact]
    public void TestStopHandsOverWhatWaitsOnce()
    {
        var p = world.Process();
        Assert.Empty(Hook("stop", p));
        var a = Live.Registered(p.Pid);
        Assert.NotNull(a);
        Live.Push(Event(1), a);
        Live.Push(Event(2, "conv-old"), a);
        Live.Push(Event(3, line: "PullPing:\nheads-up", prompt: ""), a);
        var block = Object(Hook("stop", p));
        Assert.Equal("block", Json.Text(block["decision"]));
        Assert.Equal("PullPing (r): event 1\nPullPing: heads-up", Json.Text(block["reason"]));
        Assert.Equal(new EventState.Taken("stop", T0), Live.State(Event(1).Id, p.Pid));
        Assert.IsType<EventState.Read>(Live.State(Event(3).Id, p.Pid));
        Assert.Empty(Hook("stop", p));
        Assert.Equal(Event(2).Id, Assert.Single(Live.Inbox(p.Pid)).Id);
    }

    [Fact]
    public void TestStopRepeatsAShownUnreadEventOnce()
    {
        var p = world.Process();
        Hook("session-start", p);
        var a = Live.Registered(p.Pid);
        Assert.NotNull(a);
        for (var n = 1; n <= 2; n++) { Live.Push(Event(n), a); Live.Take(Event(n), "listener", a, T0); }
        Live.MarkRead(Event(2).Id);
        Assert.Empty(Hook("stop", p, at: T0.Plus(2)));
        Assert.Equal("PullPing (r): event 1", Json.Text(Object(Hook("stop", p, at: T0.Plus(60)))["reason"]));
        Assert.Empty(Hook("stop", p, at: T0.Plus(120)));
        Assert.False(Live.RingAgain(Event(1).Id));
    }

    [Fact]
    public void TestAskOpenRefusesOnceThenMarksTheQuestion()
    {
        var p = world.Process();
        Hook("session-start", p);
        var a = Live.Registered(p.Pid);
        Assert.NotNull(a);
        Live.Push(Event(1), a);
        var output = Object(Hook("ask-open", p), "hookSpecificOutput");
        Assert.Equal("PreToolUse", Json.Text(output["hookEventName"]));
        Assert.Equal("deny", Json.Text(output["permissionDecision"]));
        Assert.Equal("PullPing (r): event 1\nHandle this first. Ask your question afterwards if it still applies.", Json.Text(output["permissionDecisionReason"]));
        Assert.False(Live.Registered(p.Pid)?.Asking);
        Live.MarkRead(Event(1).Id);
        Assert.Empty(Hook("ask-open", p));
        Assert.True(Live.Registered(p.Pid)?.Asking);
        Assert.Empty(Hook("ask-closed", p));
        Assert.False(Live.Registered(p.Pid)?.Asking);
        Hook("ask-open", p);
        Hook("stop", p);
        Assert.False(Live.Registered(p.Pid)?.Asking);
    }

    [Fact]
    public void TestSessionEndRemovesOnlyItsOwnConversation()
    {
        var p = world.Process();
        Hook("session-start", p);
        File.WriteAllText(Live.ListenerLock(p.Pid), "x");
        Hook("session-start", p, [("session_id", "conv-b"), ("source", "clear")]);
        Assert.Empty(Hook("session-end", p));
        Assert.Equal("conv-b", Live.Registered(p.Pid)?.Conversation);
        Assert.Empty(Hook("session-end", p, [("session_id", "conv-b")]));
        Assert.Null(Live.Registered(p.Pid));
        Assert.True(File.Exists(Live.ListenerLock(p.Pid)));
        Assert.Empty(Hook("session-end", p));
    }

    [Fact]
    public void TestBadInputIsSilent()
    {
        var p = world.Process();
        foreach (var name in new[] { "session-start", "stop", "ask-open", "ask-closed", "session-end", "", "nope" })
        {
            foreach (var payload in new[] { "", "{", "[]", "null", """{"session_id":7}""", """{"session_id":"../../x"}""", """{"session_id":""}""", "\0\u0001" })
                Assert.Empty(LiveCLI.Hook(name, Encoding.UTF8.GetBytes(payload), world.Env(), p, null, T0, world.Processes));
            Assert.Empty(LiveCLI.Hook(name, """{"session_id":"conv-a"}"""u8.ToArray(), world.Env(), null, null, T0, world.Processes));
        }
        Assert.False(Directory.Exists(Live.Folder) || File.Exists(Live.Folder));
    }

    [Fact]
    public void TestABrokenFolderIsSilent()
    {
        var p = world.Process();
        world.Folder.Write("{", "automations.json");
        var blocked = world.Folder.Write("", "live");
        string[] names = ["session-start", "stop", "ask-open", "ask-closed", "session-end"];
        foreach (var name in names) Assert.Empty(Hook(name, p));
        File.Delete(blocked);
        Directory.CreateDirectory(Live.Folder);
        // A directory where the lock file belongs prevents hooks from taking the lock on either OS.
        Directory.CreateDirectory(Live.LockFile);
        try { foreach (var name in names) Assert.Empty(Hook(name, p)); }
        finally { Directory.Delete(Live.LockFile); }
        Assert.Empty(Hook("stop", p));
        File.WriteAllText(Live.AgentFile(p.Pid), "{\"pid\":");
        Assert.Empty(Hook("stop", p));
        Assert.Equal("conv-a", Live.Registered(p.Pid)?.Conversation);
    }

    private async Task<(string Output, string Error, int Status)> Run(string[] args, string? input)
    {
        var process = world.Command(["hook", .. args]);
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
        }
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
        return (await output, await error, process.ExitCode);
    }

    [Fact]
    public async Task Test_N04_theFiveHooksRegisterHandOverAtATurnEndAndProtectAnOpenQuestion()
    {
        var p = world.Process();
        Assert.Empty(Hook("session-start", p));
        var a = Live.Registered(p.Pid);
        Assert.NotNull(a);
        Live.Push(Event(1), a);
        var refused = Object(Hook("ask-open", p), "hookSpecificOutput");
        Assert.Equal("deny", Json.Text(refused["permissionDecision"]));
        Assert.False(Live.Registered(p.Pid)?.Asking);
        Live.MarkRead(Event(1).Id);
        Assert.Empty(Hook("ask-open", p));
        Assert.True(Live.Registered(p.Pid)?.Asking);
        Assert.Empty(Hook("ask-closed", p));
        Assert.False(Live.Registered(p.Pid)?.Asking);
        Live.Push(Event(2), a);
        var block = Object(Hook("stop", p));
        Assert.Equal(new[] { "block", "PullPing (r): event 2" }, new[] { Json.Text(block["decision"]), Json.Text(block["reason"]) });
        Assert.Empty(Hook("stop", p));
        Assert.Empty(Hook("session-end", p));
        Assert.Null(Live.Registered(p.Pid));

        var good = Json.Write(Json.Object(("session_id", "conv-h"), ("cwd", world.Folder["work"])), JsonStyle.Line);
        (string[] Args, string Input)[] cases =
        [
            (["stop"], ""), (["stop"], "{"), (["nope"], good), ([], good), (["session-start"], good), (["stop"], good),
            (["ask-open"], good), (["ask-closed"], good),
        ];
        foreach (var (args, input) in cases) Assert.Equal(("", "", 0), await Run(args, input));
        var here = new Live(Live.Folder);
        Assert.Equal(Environment.ProcessId, here.AgentHolding("conv-h")?.Pid);
        Assert.Equal(0, (await Run(["session-end"], good)).Status);
        Assert.Null(here.AgentHolding("conv-h"));
        var clock = Stopwatch.StartNew();
        Assert.Equal(("", "", 0), await Run(["stop"], null));
        Assert.True(clock.Elapsed.TotalSeconds < 4);
    }

    [Fact]
    public void TestANestedAgentLeavesTheOuterOnesFileAlone()
    {
        var outer = world.Agent("conv-outer");
        var inner = world.Process();
        var callers = new FakeProcesses { Self = 100 };
        callers.Add(outer.Pid, "claude.exe", started: Dates.FromUnix(outer.Started));
        callers.Add(inner.Pid, "claude.exe", outer.Pid, Dates.FromUnix(inner.Started));
        callers.Add(100, "pullping.exe", inner.Pid, Dates.FromUnix(inner.Started + 1));
        var selected = LiveProcess.AgentAbove(callers);
        Assert.NotNull(selected);
        Assert.Equal(inner.Pid, selected.Pid);
        Hook("session-start", selected, [("session_id", "conv-inner"), ("cwd", world.Folder["in"])]);
        Assert.Equal(outer, Live.Registered(outer.Pid));
        Assert.Equal(2, Directory.EnumerateFiles(world.Folder["live", "agents"], "*.json").Count());
    }
}

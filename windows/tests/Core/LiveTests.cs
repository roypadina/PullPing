using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using static PullPing.TestSupport;

namespace PullPing.Tests;

// TestShowWorksInsideASandbox requires the macOS sandbox-exec profile mechanism.
// POSIX file mode assertions run on Unix. Windows files use the sandbox folder's inherited ACL.
public sealed class LiveTests : IDisposable
{
    private readonly LiveTestWorld world = new();
    private Live Live => world.Live;

    public void Dispose() => world.Dispose();

    [Fact]
    public void TestDirectory()
    {
        var folder = world.Folder;
        Assert.Equal(folder["x", "l"], Live.DirectoryOf(folder.Env(("PULLPING_LIVE_DIR", folder["x", "l"]), ("PULLPING_AUTOMATIONS", folder["y", "a.json"]))));
        Assert.Equal(folder["y", "live"], Live.DirectoryOf(folder.Env(("PULLPING_AUTOMATIONS", folder["y", "a.json"]))));
        Assert.Equal(Path.Combine(AppHome.Folder, "live"), Live.DirectoryOf(folder.Env(("PULLPING_LIVE_DIR", ""))));
    }

    [Fact]
    public void TestRegistryRoundTripAndPermissions()
    {
        var a = world.Agent();
        Assert.Equal(a, Assert.Single(Live.Agents()));
        Assert.Equal(a, Live.AgentHolding("conv-a"));
        Assert.Null(Live.AgentHolding("conv-b"));
        Assert.False(Live.Connected(a));
        Live.Push(Event(1), a);
        string[] folders = [Live.Folder, Path.Combine(Live.Folder, "agents"), Path.Combine(Live.Folder, "inbox", $"{a.Pid}")];
        string[] files = [Live.AgentFile(a.Pid), Live.InboxFile(Event(1).Id, a.Pid)];
        Assert.All(folders, path => Assert.True(Directory.Exists(path), path));
        Assert.All(files, path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public void TestADeadProcessIsForgottenAndAReusedPidNotTrusted()
    {
        var a = world.Agent();
        var reused = world.Agent("conv-b");
        Live.Register(reused with { Started = reused.Started - 1 });
        Assert.Equal(a, Assert.Single(Live.Agents()));
        Assert.Null(Live.Registered(reused.Pid));
        world.Processes.End(a.Pid);
        Assert.Empty(Live.Agents());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Live.Folder, "agents")));
    }

    [Fact]
    public void TestAHalfWrittenRegistryFileIsSkippedNotRemoved()
    {
        var file = Live.AgentFile(world.Agent().Pid);
        File.WriteAllText(file, "{\"agent\":\"cla");
        Assert.Empty(Live.Agents());
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void TestTwoProcessesWithOneConversationTheOlderWins()
    {
        var old = world.Agent();
        var newer = world.Agent();
        Assert.True(old.Started < newer.Started);
        Assert.Equal(old.Pid, Live.AgentHolding("conv-a")?.Pid);
    }

    [Fact]
    public void TestPushTakeState()
    {
        var a = world.Agent();
        var e = Event(1);
        Assert.IsType<EventState.Unknown>(Live.State(e.Id, a.Pid));
        Live.Push(e, a);
        Assert.IsType<EventState.Inbox>(Live.State(e.Id, a.Pid));
        var taken = Live.Take(e, "listener", a, T0);
        Assert.NotNull(taken);
        Assert.Null(Live.Take(e, "stop", a, T0));
        Assert.Equal(new EventState.Taken("listener", T0), Live.State(e.Id, a.Pid));
        Assert.Equal(taken, Live.Taken(e.Id));
        Assert.Equal(a.Pid, taken.AgentPid);
        Assert.Throws<Live.AlreadyDelivered>(() => Live.Push(e, a));
        Live.MarkRead(e.Id);
        Assert.IsType<EventState.Read>(Live.State(e.Id, a.Pid));
    }

    [Fact]
    public async Task Test_N03_theLiveFolderDeliversAnEventOnceIntoTheConversationItWasWrittenFor()
    {
        var a = world.Agent();
        var b = world.Agent();
        var e = Event(1);
        Live.Push(e, a);
        Live.Push(e, b);
        Assert.NotNull(Live.Take(e, "listener", a, T0));
        Assert.Null(Live.Take(e, "listener", b, T0));
        Assert.Empty(Live.Inbox(b.Pid));
        Live.Push(Event(2), a);
        Assert.True(Live.Withdraw(Event(2).Id, a.Pid));
        Assert.Null(Live.Take(Event(2), "listener", a, T0));
        Assert.NotNull(Record.Exception(() => Live.Push(Event(3) with { Id = "../x" }, a)));

        var first = world.Listen(a.Pid);
        await LiveTestWorld.Eventually(() => Live.Connected(a));
        var second = world.Listen(a.Pid);
        await first.End.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.End.IsCompleted);
        Live.Push(Event(4, "conv-other"), a);
        Live.Push(Event(5), a);
        await LiveTestWorld.Eventually(() => !second.Lines.IsEmpty);
        Assert.Equal("PullPing (r): event 5", Assert.Single(first.Lines.Concat(second.Lines)));
        world.Processes.End(b.Pid);
        Assert.Equal(a.Pid, Assert.Single(Live.Agents()).Pid);
        Assert.False(File.Exists(Live.AgentFile(b.Pid)));
    }

    [Fact]
    public void TestWithdrawWinsWithoutAReaderAndLosesAgainstOne()
    {
        var a = world.Agent();
        Live.Push(Event(1), a);
        Assert.True(Live.Withdraw(Event(1).Id, a.Pid));
        Assert.IsType<EventState.Withdrawn>(Live.State(Event(1).Id, a.Pid));
        Assert.Null(Live.Take(Event(1), "listener", a, T0));
        Live.Push(Event(2), a);
        Assert.NotNull(Live.Take(Event(2), "listener", a, T0));
        Assert.False(Live.Withdraw(Event(2).Id, a.Pid));
    }

    [Fact]
    public void TestOnlyRealIdsBecomePaths()
    {
        var a = world.Agent();
        foreach (var id in new[] { "../x", "pp-00000000000g", "pp-000000000001/..", "pp-000000000001-10", "", "pp-000000000001\n" })
        {
            Assert.False(Live.IsValidID(id), id);
            Assert.NotNull(Record.Exception(() => Live.Push(Event(1) with { Id = id }, a)));
            Assert.IsType<EventState.Unknown>(Live.State(id, a.Pid));
            Assert.False(Live.Withdraw(id, a.Pid));
            Assert.Null(Live.Taken(id));
        }
        Assert.True(Live.IsValidID("pp-00000000000a-2"));
    }

    [Fact]
    public void TestInboxOrderAndJunk()
    {
        var a = world.Agent();
        Live.Push(Event(3, at: T0.Plus(0.5)), a);
        foreach (var n in new[] { 9, 2, 7 }) Live.Push(Event(n), a);
        File.WriteAllText(Live.InboxFile(Event(1).Id, a.Pid), "{");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Live.InboxFile(Event(1).Id, a.Pid))!, ".tmp"), "x");
        Assert.Equal(new[] { 9, 2, 7, 3 }.Select(n => Event(n).Id), Live.Inbox(a.Pid).Select(x => x.Id));
    }

    [Fact]
    public void TestRingAgainOnce()
    {
        var a = world.Agent();
        var e = Event(1);
        Assert.False(Live.RingAgain(e.Id));
        Live.Push(e, a);
        Assert.False(Live.RingAgain(e.Id));
        Live.Take(e, "listener", a, T0);
        Assert.True(Live.RingAgain(e.Id));
        Assert.IsType<EventState.Inbox>(Live.State(e.Id, a.Pid));
        var again = Assert.Single(Live.Inbox(a.Pid));
        Assert.True(again.Again);
        Assert.NotNull(Live.Take(again, "listener", a, T0.Plus(1)));
        Assert.False(Live.RingAgain(e.Id));
        Assert.Empty(Live.Unread(a));
    }

    [Fact]
    public void TestRingAgainNotForAReadEventOrAnotherConversation()
    {
        var a = world.Agent();
        for (var n = 1; n <= 2; n++) { Live.Push(Event(n), a); Live.Take(Event(n), "listener", a, T0); }
        Live.MarkRead(Event(1).Id);
        Assert.False(Live.RingAgain(Event(1).Id));
        Live.Register(a with { Conversation = "conv-b" });
        Assert.False(Live.RingAgain(Event(2).Id));
    }

    [Fact]
    public void TestUndelivered()
    {
        var a = world.Agent();
        var b = world.Agent("conv-b");
        Live.Push(Event(1), a);
        Live.Push(Event(2, "conv-b"), b);
        Assert.Empty(Live.Undelivered());
        Live.Register(b with { Conversation = "conv-c" });
        Assert.Equal(Event(2).Id, Assert.Single(Live.Undelivered()).Event.Id);
        world.Processes.End(a.Pid);
        Assert.Equal(new[] { a.Pid, b.Pid }.Order(), Live.Undelivered().Select(x => x.AgentPid).Distinct().Order());
    }

    [Fact]
    public void TestSweep()
    {
        var a = world.Agent();
        var dead = world.Agent("conv-b");
        foreach (var one in new[] { a, dead })
        {
            Live.Push(Event(one.Pid, one.Conversation), one);
            File.WriteAllBytes(Live.ListenerLock(one.Pid), []);
        }
        Live.Push(Event(1), a);
        Live.Take(Event(1), "listener", a, T0);
        Live.MarkRead(Event(1).Id);
        world.Processes.End(dead.Pid);
        Live.Sweep(DateTimeOffset.UtcNow);
        string[] Left() => Directory.EnumerateFileSystemEntries(Live.Folder, "*", SearchOption.AllDirectories)
            .Select(x => Path.GetRelativePath(Live.Folder, x).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { $"agents/{a.Pid}.json", $"agents/{a.Pid}.lock" }, Left().Where(x => x.StartsWith("agents/", StringComparison.Ordinal)));
        Assert.Equal(dead.Pid, Assert.Single(Live.Undelivered()).AgentPid);
        Assert.IsType<EventState.Read>(Live.State(Event(1).Id, a.Pid));
        Live.Sweep(DateTimeOffset.UtcNow.Plus(8 * 86_400));
        Assert.Equal(new[] { "agents", $"agents/{a.Pid}.json", $"agents/{a.Pid}.lock", "inbox", $"inbox/{a.Pid}", "live.lock", "read", "taken" }, Left());
    }

    [Fact]
    public async Task TestListenerPrintsInOrderAndOnlyItsConversation()
    {
        var a = world.Agent();
        var listener = world.Listen(a.Pid);
        await LiveTestWorld.Eventually(() => Live.Connected(a));
        for (var n = 1; n <= 10; n++) Live.Push(Event(n), a);
        await LiveTestWorld.Eventually(() => listener.Lines.Count == 10, 3);
        Assert.Equal(Enumerable.Range(1, 10).Select(n => $"PullPing (r): event {n}"), listener.Lines);
        Live.Push(Event(11, "conv-old"), a);
        File.Delete(Live.AgentFile(a.Pid));
        Live.Push(Event(12), a);
        await Task.Delay(600, TestContext.Current.CancellationToken);
        Assert.Equal(10, listener.Lines.Count);
        listener.Listener.Stop();
        Assert.Null(await listener.End.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(Live.Connected(a));
        Assert.Empty(File.ReadAllBytes(Live.ListenerLock(a.Pid)));
    }

    [Fact]
    public async Task TestOneLineWhateverTheTextHolds()
    {
        var a = world.Agent();
        var listener = world.Listen(a.Pid);
        Live.Push(Event(1, line: "PullPing (a\nb\r\u001B[31m\u2028c): x", prompt: ""), a);
        await LiveTestWorld.Eventually(() => !listener.Lines.IsEmpty);
        var line = Assert.Single(listener.Lines);
        Assert.DoesNotContain(line, c => c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029');
        Assert.DoesNotContain(line, c => c < 0x20);
        await LiveTestWorld.Eventually(() => Live.State(Event(1).Id, a.Pid) is EventState.Read);
    }

    [Fact]
    public async Task TestASecondListenerGivesUpAndTheFirstEndsWithItsAgent()
    {
        var child = world.WaitingChild();
        var here = new Live(Live.Folder);
        var process = LiveProcess.Of(child.Id, here.Processes);
        Assert.NotNull(process);
        var a = new LiveAgent("claude", process.Pid, process.Started, "conv-a", world.Folder["work"], T0);
        here.Register(a);
        var first = world.Listen(a.Pid, live: here);
        await LiveTestWorld.Eventually(() => here.Connected(a));
        var second = world.Listen(a.Pid, live: here);
        Assert.Null(await first.End.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(here.Connected(a));
        Assert.False(second.End.IsCompleted);
        child.Kill();
        await child.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Null(await second.End.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task TestOnce()
    {
        var a = world.Agent();
        for (var n = 1; n <= 2; n++) Live.Push(Event(n), a);
        var listener = world.Listen(a.Pid, once: true);
        await listener.End.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("PullPing (r): event 1", Assert.Single(listener.Lines));
        Assert.Equal(Event(2).Id, Assert.Single(Live.Inbox(a.Pid)).Id);
    }

    [Fact]
    public async Task TestAFailedPrintPutsTheEventBack()
    {
        var a = world.Agent();
        Live.Push(Event(1), a);
        var listener = world.Listen(a.Pid, emit: _ => false);
        await listener.End.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<EventState.Inbox>(Live.State(Event(1).Id, a.Pid));
        Assert.NotNull(Live.Take(Event(1), "stop", a, T0));
    }

    [Fact]
    public async Task TestRegistersItsAgentWhenNoHookDoes()
    {
        var process = world.Process();
        var own = new LiveAgent("codex", process.Pid, process.Started, "conv-x", world.Folder["w"], T0);
        var listener = world.Listen(process.Pid, patience: 0.2, fallback: own);
        await LiveTestWorld.Eventually(() => Live.AgentHolding("conv-x") == own);
        Assert.False(listener.End.IsCompleted);
        var nobody = world.Listen(world.Process().Pid, patience: 0.2);
        Assert.NotNull(await nobody.End.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task TestTheRealListener()
    {
        var child = world.Command("listen", "--agent", "other", "--session", "conv-r", "--cwd", world.Folder.Path);
        var here = new Live(Live.Folder);
        await LiveTestWorld.Eventually(() => here.AgentHolding("conv-r") is { } agent && here.Connected(agent));
        var agent = here.AgentHolding("conv-r");
        Assert.NotNull(agent);
        Assert.Equal(Environment.ProcessId, agent.Pid);
        Assert.Equal(world.Folder.Path, agent.Cwd);
        here.Push(Event(1, "conv-r", line: "one\ntwo"), agent);
        Assert.Equal("one two", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        child.StandardOutput.Close();
        here.Push(Event(2, "conv-r"), agent);
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, child.ExitCode);
        Assert.IsType<EventState.Inbox>(here.State(Event(2).Id, agent.Pid));
        Assert.False(here.Connected(agent));
    }

    [Fact]
    public async Task TestTheRealListenerEndsOnASignal()
    {
        var child = world.Command("listen", "--agent", "other", "--session", "conv-s", "--cwd", world.Folder.Path);
        var here = new Live(Live.Folder);
        var path = here.ListenerLock(Environment.ProcessId);
        await LiveTestWorld.Eventually(() => here.AgentHolding("conv-s") is { } agent && here.Connected(agent) && File.Exists(path));
        var agent = here.AgentHolding("conv-s");
        Assert.NotNull(agent);
        // A forced stop gives the listener no time to clean up. The dead listener and its lock must still stop counting.
        child.Kill();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await LiveTestWorld.Eventually(() => !here.Connected(agent));  // Windows gives a dead program's locks back a moment later
        Assert.Empty(File.ReadAllBytes(path));
        using var held = Files.TryLock(path, TimeSpan.Zero);
        Assert.NotNull(held);
    }

    [Fact]
    public void TestShowAnswersOnlyTheAgentTheEventWentTo()
    {
        var a = world.Agent();
        var b = world.Agent("conv-b");
        var e = Event(1, prompt: "Line 1\nLine 2");
        Assert.Equal(1, world.Cli(["show", e.Id], a.Pid).Status);
        Live.Push(e, a);
        Assert.Equal(1, world.Cli(["show", e.Id], a.Pid).Status);
        Live.Take(e, "listener", a, T0);
        var refused = world.Cli(["show", e.Id], b.Pid);
        Assert.Equal(1, refused.Status);
        Assert.DoesNotContain('\n', refused.Error);
        Assert.Equal(e.Prompt, world.Cli(["show", e.Id, "--any"]).Output);
        Assert.Equal(new EventState.Taken("listener", T0), Live.State(e.Id, a.Pid));
        var receipts = world.Folder.Write("", "live", "read");
        var unwritable = world.Cli(["show", e.Id], a.Pid);
        Assert.Equal(("", 1), (unwritable.Output, unwritable.Status));
        Assert.Contains("outside the sandbox", unwritable.Error);
        File.Delete(receipts);
        Assert.Equal(e.Prompt, world.Cli(["show", e.Id], a.Pid).Output);
        var again = world.Cli(["show", e.Id], a.Pid).Output;
        Assert.StartsWith("PullPing: this session fetched this event at ", again);
        Assert.EndsWith(e.Prompt, again);
        Assert.IsType<EventState.Read>(Live.State(e.Id, a.Pid));
        var hostile = world.Cli(["show", "../../outside\nx"], a.Pid);
        Assert.Equal(1, hostile.Status);
        Assert.DoesNotContain('\n', hostile.Error);
    }

    [Fact]
    public async Task TestStatus()
    {
        var a = world.Agent();
        world.Store.Mutate(f => f.SetLink(new(new("octo-org/widgets", 12), AgentKind.Claude, "conv-a", world.Folder["work"], T0, "cli", "")));
        Live.Push(Event(1), a);
        var text = world.Cli(["status"], a.Pid).Output;
        foreach (var part in new[] { "open, no live connection", "octo-org/widgets #12", Event(1).Id, "conv-a", "1.0" })
            Assert.Contains(part, text);
        var listener = world.Listen(a.Pid);
        await LiveTestWorld.Eventually(() => world.Cli(["status", "--session", "conv-a"]).Output.Contains("connected", StringComparison.Ordinal) && Live.Connected(a));
        var json = Json.Object(Json.Parse(Encoding.UTF8.GetBytes(world.Cli(["status", "--json"], a.Pid).Output)));
        Assert.Equal("connected", Json.Text(json["state"]));
        Assert.Equal("octo-org/widgets #12", Assert.Single(Json.Texts(json["pullRequests"])));
        listener.Listener.Stop();
        Assert.Contains("not running", world.Cli(["status", "--session", "gone"]).Output);
        Assert.Contains("open, no live connection", world.Cli(["status"], env: world.Env(("CLAUDE_CODE_SESSION_ID", "mine"))).Output);
        Assert.Equal(2, world.Cli(["status"]).Status);
        Assert.Equal(2, world.Cli(["status", "--session", "../x"]).Status);
    }

    [Fact]
    public async Task TestTest()
    {
        var a = world.Agent();
        Assert.Equal(3, world.Cli(["test", "--session", "gone"]).Status);
        var waiting = world.Cli(["test"], a.Pid);
        Assert.Equal(3, waiting.Status);
        Assert.Contains("no live connection", waiting.Output);
        var listener = world.Listen(a.Pid);
        await LiveTestWorld.Eventually(() => listener.Lines.Count == 1);
        var sent = world.Cli(["test", "--session", "conv-a", "--text", "Hello.", "--prompt", "Say hi."], wait: 3);
        Assert.Equal("delivered", sent.Output);
        Assert.Equal(0, sent.Status);
        var match = Regex.Match(listener.Lines.Last(), @"\AHello\. Run `pullping live show (pp-[0-9a-f]{12})` now", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        Assert.True(match.Success);
        Assert.Equal("Say hi.", world.Cli(["show", match.Groups[1].Value], a.Pid).Output);
        Assert.Equal("delivered", world.Cli(["test", "--session", "conv-a", "--text", "Run `pullping live show {id}` now", "--prompt", "x"], wait: 3).Output);
        Assert.Matches(@"\ARun `pullping live show pp-[0-9a-f]{12}` now\z", listener.Lines.Last());
        Assert.Equal("delivered", world.Cli(["test", "--session", "conv-a", "--text", "Plain", "--prompt", ""], wait: 3).Output);
        Assert.Equal("Plain", listener.Lines.Last());
    }

    [Fact]
    public void TestDispatchAndHelp()
    {
        var result = AutomationCLI.Run(["live", "--help"], new(null), world.Env(), T0);
        Assert.Equal(0, result.Status);
        Assert.Contains("pullping live show <event id>", result.Output);
        Assert.Equal(2, AutomationCLI.Run(["live", "nope"], new(null), world.Env(), T0).Status);
    }

    internal static LiveEvent Event(int n, string conversation = "conv-a", string? line = null, string prompt = "Do it.", DateTimeOffset? at = null) =>
        new($"pp-{n:x12}", conversation, "octo-org/widgets#12", line ?? $"PullPing (r): event {n}", prompt, at ?? T0);
}

internal sealed class LiveTestWorld : IDisposable
{
    internal TestFolder Folder { get; } = new();
    internal FakeProcesses Processes { get; } = new();
    internal Live Live { get; }
    internal AutomationStore Store { get; }
    private int next = 5;
    private readonly List<Process> children = [];
    private readonly List<(LiveListener Listener, Task<string?> End)> listeners = [];

    internal LiveTestWorld()
    {
        Live = new(Folder["live"], Processes);
        Store = new(Folder["automations.json"]);
        Processes.Add(Processes.Self, "pullping.exe");
    }

    internal Dictionary<string, string> Env(params (string Name, string Value)[] extra) =>
        Folder.Env([("PULLPING_LIVE_DIR", Live.Folder), ("PULLPING_AUTOMATIONS", Store.File!),
            ("PULLPING_REQUESTS", Folder["requests"]), ("CLAUDE_CONFIG_DIR", Folder["config"]), .. extra]);

    internal LiveProcess Process()
    {
        var pid = next++;
        Processes.Add(pid, started: T0.Plus(pid));
        return LiveProcess.Of(pid, Processes)!;
    }

    internal LiveAgent Agent(string conversation = "conv-a")
    {
        var process = Process();
        var agent = new LiveAgent("claude", process.Pid, process.Started, conversation, Folder["work"], T0, PluginVersion: "1.0");
        Live.Register(agent);
        return agent;
    }

    internal (ConcurrentQueue<string> Lines, LiveListener Listener, Task<string?> End) Listen(int pid, bool once = false, double patience = 10,
        LiveAgent? fallback = null, Func<string, bool>? emit = null, Live? live = null)
    {
        var lines = new ConcurrentQueue<string>();
        var folder = live ?? Live;
        var listener = new LiveListener(LiveProcess.Of(pid, folder.Processes)!, folder, emit ?? (line => { lines.Enqueue(line); return true; }), once, patience, fallback);
        var end = Task.Run(listener.Run);
        listeners.Add((listener, end));
        return (lines, listener, end);
    }

    internal static async Task Eventually(Func<bool> check, double seconds = 5)
    {
        var clock = Stopwatch.StartNew();
        while (!check())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, $"Condition did not hold within {seconds} seconds.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    internal CliResult Cli(string[] args, int? caller = null, IReadOnlyDictionary<string, string>? env = null, double wait = 0.2)
    {
        try
        {
            return LiveCLI.Run(args, Store, env ?? Env(), T0, Processes,
                callers: caller is { } id ? [LiveProcess.Of(id, Processes)!] : [], wait: wait);
        }
        catch (Exception e) { return AutomationCLI.Outcome(e, "live"); }
    }

    internal Process Command(params string[] args) => Start(new ProcessStartInfo(Environment.ProcessPath!, args), "live");

    internal Process WaitingChild() => Start(OperatingSystem.IsWindows()
        ? new ProcessStartInfo("ping", ["-n", "30", "127.0.0.1"])
        : new ProcessStartInfo("/bin/sleep", ["30"]));

    private Process Start(ProcessStartInfo info, string role = "")
    {
        info.UseShellExecute = false;
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
        foreach (var name in info.Environment.Keys.Where(x => x.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase)
            || x.StartsWith("CODEX", StringComparison.OrdinalIgnoreCase) || x.StartsWith("PULLPING_", StringComparison.OrdinalIgnoreCase)).ToList())
            info.Environment.Remove(name);
        foreach (var (name, value) in Env(("PULLPING_TEST_ROLE", role))) info.Environment[name] = value;
        var child = System.Diagnostics.Process.Start(info)!;
        children.Add(child);
        return child;
    }

    public void Dispose()
    {
        foreach (var (listener, _) in listeners) listener.Stop();
        foreach (var child in children)
        {
            try { if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(5000); } }
            catch (InvalidOperationException) { }
            child.Dispose();
        }
        try { Task.WhenAll(listeners.Select(x => x.End)).WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult(); }
        finally { Folder.Dispose(); }
    }
}

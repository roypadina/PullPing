using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>
/// The live folder with real programs: many readers, programs that are killed, held files and locks, listeners that replace each other. The programs are this
/// test program itself, started with a role (see <see cref="Roles"/>); the agent is this test process, or a program that only waits.
/// </summary>
public sealed class LiveWindowsTests : IDisposable
{
    private const string Role = "PULLPING_TEST_ROLE";
    private readonly TestFolder folder = new();
    private readonly List<Process> children = [];
    private readonly Live live;

    public LiveWindowsTests() => live = new Live(folder["live"]);

    public void Dispose()
    {
        foreach (var child in children)
        {
            try { child.Kill(entireProcessTree: true); child.WaitForExit(5000); } catch (InvalidOperationException) { }
            child.Dispose();
        }
        folder.Dispose();
    }

    // The programs

    internal static class Roles
    {
        /// <summary>Runs before the test runner's own `Main`: with a role this program is a child of a test and nothing else.</summary>
        [ModuleInitializer]
        internal static void Start()
        {
            if (Environment.GetEnvironmentVariable(Role) is not { Length: > 0 } role) return;
            var args = Environment.GetCommandLineArgs()[1..];
            var env = Paths.Environment;
            switch (role)
            {
                case "live":
                    var result = args[0] == "listen" ? LiveCLI.Listen(args[1..], env) : LiveCLI.Run(args, new AutomationStore(null), env, DateTimeOffset.UtcNow);
                    Console.Out.Write(result.Output);
                    Console.Error.Write(result.Error);
                    Environment.Exit(result.Status);
                    break;
                case "take":  // <agent> <events> <go file>: prints every event it won
                    var live = new Live(Live.DirectoryOf(env), lockWait: TimeSpan.FromSeconds(30));
                    var agent = live.Registered(int.Parse(args[0]))!;
                    Console.Out.WriteLine("ready");
                    while (!File.Exists(args[2])) Thread.Sleep(1);
                    for (var n = 1; n <= int.Parse(args[1]); n++)
                        if (live.Take(Event(n), "listener", agent, DateTimeOffset.UtcNow) is not null) Console.Out.WriteLine(Event(n).Id);
                    Environment.Exit(0);
                    break;
                case "stuck":  // <agent>: a listener that never gets to its output
                    var self = LiveProcess.Of(int.Parse(args[0]), Processes.Current)!;
                    new LiveListener(self, new Live(Live.DirectoryOf(env)), _ => { Console.Out.WriteLine("taken"); Thread.Sleep(Timeout.Infinite); return true; }).Run();
                    Environment.Exit(0);
                    break;
            }
        }
    }

    private Process Child(string role, params string[] args) => Start(new ProcessStartInfo(Environment.ProcessPath!, args), role);

    private Process Start(ProcessStartInfo info, string role = "")
    {
        (info.RedirectStandardInput, info.RedirectStandardOutput, info.RedirectStandardError, info.UseShellExecute) = (true, true, true, false);
        (info.StandardOutputEncoding, info.StandardErrorEncoding) = (Encoding.UTF8, Encoding.UTF8);
        foreach (var name in info.Environment.Keys.Where(x => x.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) || x.StartsWith("CODEX", StringComparison.OrdinalIgnoreCase)).ToList())
            info.Environment.Remove(name);
        foreach (var (name, value) in folder.Env(("PULLPING_LIVE_DIR", live.Folder), ("PULLPING_AUTOMATIONS", folder["automations.json"]), (Role, role))) info.Environment[name] = value;
        var child = Process.Start(info)!;
        children.Add(child);
        return child;
    }

    /// <summary>The real `live listen` for this test process.</summary>
    private Process Listen(params string[] more) => Child("live", ["listen", "--agent", "other", "--session", "conv-a", "--cwd", folder.Path, .. more]);

    private LiveAgent Register(int pid, string conversation = "conv-a")
    {
        var process = LiveProcess.Of(pid, Processes.Current)!;
        var agent = new LiveAgent("claude", process.Pid, process.Started, conversation, "/work", T0);
        live.Register(agent);
        return agent;
    }

    /// <summary>A program that only waits, in the role of an agent.</summary>
    private Process Sleeper() => Start(OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", ["-n", "120", "127.0.0.1"]) : new ProcessStartInfo("/bin/sleep", ["120"]));

    private static LiveEvent Event(int n, string prompt = "Do it.", string? line = null) => new($"pp-{n:x12}", "conv-a", "octo-org/widgets#12", line ?? $"PullPing (r): event {n}", prompt, T0);

    private static void Eventually(string what, Func<bool> check, double seconds = 10)
    {
        var clock = Stopwatch.StartNew();
        while (!check())
        {
            Assert.True(clock.Elapsed.TotalSeconds < seconds, $"not in {seconds} s: {what}");
            Thread.Sleep(10);
        }
    }

    private bool ListensFor(LiveAgent agent, Process listener) => live.Listener(agent.Pid)?.Pid == listener.Id && live.Connected(agent);

    // One taker

    [Fact]
    public async Task SixReadersAndOneEvent()
    {
        const int events = 60;
        var agent = Register(Environment.ProcessId);
        var readers = Enumerable.Range(0, 6).Select(_ => Child("take", $"{agent.Pid}", $"{events}", folder["go"])).ToList();
        foreach (var reader in readers) Assert.Equal("ready", await reader.StandardOutput.ReadLineAsync());
        for (var n = 1; n <= events; n++) live.Push(Event(n), agent);
        folder.Write("", "go");
        var won = (await Task.WhenAll(readers.Select(x => x.StandardOutput.ReadToEndAsync()))).SelectMany(x => Text.Lines(x)).ToList();
        foreach (var reader in readers) Assert.Equal("", await reader.StandardError.ReadToEndAsync());
        Assert.Equal(Enumerable.Range(1, events).Select(x => Event(x).Id), won.Order(StringComparer.Ordinal));
        Assert.Empty(live.Inbox(agent.Pid));
        Assert.All(Enumerable.Range(1, events), n => Assert.Equal(agent.Pid, live.Taken(Event(n).Id)!.AgentPid));
    }

    [Fact]
    public async Task WithdrawAndTakeHaveOneWinner()
    {
        var agent = Register(Environment.ProcessId);
        for (var n = 1; n <= 40; n++)
        {
            live.Push(Event(n), agent);
            var (other, id) = (new Live(live.Folder), Event(n).Id);
            var take = Task.Run(() => live.Take(Event(n), "listener", agent, T0) is not null);
            var back = Task.Run(() => other.Withdraw(id, agent.Pid));
            Assert.True(await take ^ await back);
            Assert.Equal(await take, live.State(id, agent.Pid) is EventState.Taken);
        }
    }

    /// <summary>`live show` against a session that takes over: one of them has the event, never both.</summary>
    [Fact]
    public async Task ReadingAndTakingOverHaveOneWinner()
    {
        var agent = Register(Environment.ProcessId);
        var (env, caller) = (folder.Env(("PULLPING_LIVE_DIR", live.Folder)), LiveProcess.Of(agent.Pid, Processes.Current)!);
        for (var n = 1; n <= 40; n++)
        {
            live.Push(Event(n), agent);
            Assert.NotNull(live.Take(Event(n), "listener", agent, T0));
            var id = Event(n).Id;
            var show = Task.Run(() => LiveCLI.Run(["show", id], new AutomationStore(null), env, T0, callers: [caller]).Output);
            var retired = await Task.Run(() => live.Retire(id));
            Assert.Equal(retired ? "PullPing: another session handles this event now. Do nothing for it." : "Do it.", await show);
            Assert.Equal(!retired, live.State(id, agent.Pid) is EventState.Read);
        }
    }

    [Fact]
    public void AnEventIsNotHandedToAConversationThatIsOver()
    {
        var agent = Register(Environment.ProcessId);
        live.Push(Event(1), agent);
        Register(agent.Pid, "conv-b");
        Assert.Null(live.Take(Event(1), "listener", agent, T0));
        Assert.IsType<EventState.Inbox>(live.State(Event(1).Id, agent.Pid));
        Register(agent.Pid);
        Assert.NotNull(live.Take(Event(1), "listener", agent, T0));
    }

    [Fact]
    public void ARepeatOfAnEventThatWasReadMeanwhileIsNotDelivered()
    {
        var agent = Register(Environment.ProcessId);
        live.Push(Event(1), agent);
        var taken = live.Take(Event(1), "listener", agent, T0);
        Assert.True(live.RingAgain(Event(1).Id));
        live.MarkRead(Event(1).Id);
        Assert.Null(live.Take(Event(1), "listener", agent, T0));
        Assert.Empty(live.Inbox(agent.Pid));
        Assert.False(live.PutBack(taken!));
    }

    // Programs that die

    [Fact]
    public async Task AListenerKilledBetweenTakeAndOutput()
    {
        var agent = Register(Environment.ProcessId);
        var stuck = Child("stuck", $"{agent.Pid}");
        live.Push(Event(1), agent);
        Assert.Equal("taken", await stuck.StandardOutput.ReadLineAsync());
        stuck.Kill();
        stuck.WaitForExit();
        Assert.False(live.Connected(agent));  // its name is still there: nothing cleaned up
        Assert.NotNull(live.Listener(agent.Pid));
        Assert.Equal(agent.Pid, live.Taken(Event(1).Id)!.AgentPid);
        Assert.Equal([Event(1).Id], live.Unread(agent).Select(x => x.Event.Id));

        // The next one serves at once, and the event comes once more, not twice.
        var next = Listen();
        Eventually("connected", () => ListensFor(agent, next));
        Assert.True(live.RingAgain(Event(1).Id));
        Assert.Equal("PullPing (r): event 1", await next.StandardOutput.ReadLineAsync());
        Assert.False(live.RingAgain(Event(1).Id));
    }

    [Fact]
    public async Task TheListenerEndsWithItsAgent()
    {
        var sleeper = Sleeper();
        Register(sleeper.Id);
        var listener = Child("stuck", $"{sleeper.Id}");
        Eventually("listens", () => live.Listener(sleeper.Id)?.Pid == listener.Id);
        sleeper.Kill();
        await listener.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(live.Listener(sleeper.Id));
    }

    [Fact]
    public async Task ReaderGoneTheEventIsPutBack()
    {
        var listener = Listen();
        Eventually("registered", () => live.AgentHolding("conv-a") is { } x && ListensFor(x, listener));
        var agent = live.AgentHolding("conv-a")!;
        Assert.Equal(Environment.ProcessId, agent.Pid);
        live.Push(Event(1, line: "PullPing (שלום 🎉\nb\r\u2028c): x"), agent);
        Assert.Equal("PullPing (שלום 🎉 b c): x", await listener.StandardOutput.ReadLineAsync());
        listener.StandardOutput.Close();
        live.Push(Event(2), agent);
        await listener.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, listener.ExitCode);
        Assert.IsType<EventState.Inbox>(live.State(Event(2).Id, agent.Pid));
        Assert.False(live.Connected(agent));
        Assert.NotNull(live.Take(Event(2), "stop", agent, T0));
    }

    /// <summary>As the plugin's monitor runs it: a shell stands between (Git Bash, which alone is three programs). The agent is still found, and so is the end of its reader.</summary>
    [Fact]
    public async Task ThroughTheShellOfTheMonitor()
    {
        const string gitBash = @"C:\Program Files\Git\bin\bash.exe";
        Assert.SkipUnless(!OperatingSystem.IsWindows() || File.Exists(gitBash), "no Git Bash here");
        var program = Environment.ProcessPath!.Replace('\\', '/');
        var shell = Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? gitBash : "/bin/bash", ["-c", $"\"{program}\" listen --agent other --session conv-a; exit $?"]), "live");
        Eventually("registered", () => live.AgentHolding("conv-a") is { } x && live.Connected(x), 15);
        var agent = live.AgentHolding("conv-a")!;
        Assert.Equal(Environment.ProcessId, agent.Pid);
        Assert.NotEqual(shell.Id, live.Listener(agent.Pid)!.Pid);
        live.Push(Event(1), agent);
        Assert.Equal("PullPing (r): event 1", await shell.StandardOutput.ReadLineAsync());
        shell.StandardOutput.Close();
        live.Push(Event(2), agent);
        await shell.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<EventState.Inbox>(live.State(Event(2).Id, agent.Pid));
    }

    // Listeners that replace each other

    [Fact]
    public async Task TheNewerListenerWins()
    {
        var agent = Register(Environment.ProcessId);
        var old = Listen();
        Eventually("the first one listens", () => ListensFor(agent, old));
        var clock = Stopwatch.StartNew();
        var next = Listen();
        await old.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(0, old.ExitCode);
        Eventually("the second one listens", () => ListensFor(agent, next));
        Assert.True(clock.Elapsed.TotalSeconds < 5, $"{clock.Elapsed}");
        live.Push(Event(1), agent);
        Assert.Equal("PullPing (r): event 1", await next.StandardOutput.ReadLineAsync());
        Assert.Equal("", await old.StandardOutput.ReadToEndAsync());
    }

    /// <summary>An old one that hangs in a write nobody reads keeps its lock for ever. It takes nothing any more, so the new one goes on.</summary>
    [Fact]
    public async Task AListenerThatHangsDoesNotStopTheNextOne()
    {
        var agent = Register(Environment.ProcessId);
        var stuck = Child("stuck", $"{agent.Pid}");
        live.Push(Event(1), agent);
        Assert.Equal("taken", await stuck.StandardOutput.ReadLineAsync());
        var next = Listen();
        live.Push(Event(2), agent);
        Assert.Equal("PullPing (r): event 2", await next.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(stuck.HasExited);
    }

    [Fact]
    public async Task OnceDoesNotTakeOverFromOneThatWorks()
    {
        var agent = Register(Environment.ProcessId);
        var plugin = Listen();
        Eventually("listens", () => ListensFor(agent, plugin));
        var once = Listen("--once");
        await once.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((0, ""), (once.ExitCode, await once.StandardOutput.ReadToEndAsync()));
        Assert.True(ListensFor(agent, plugin));
        plugin.Kill();
        plugin.WaitForExit();
        var again = Listen("--once");
        live.Push(Event(1), agent);
        await again.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("PullPing (r): event 1\n", await again.StandardOutput.ReadToEndAsync());
    }

    [Fact]
    public void OnceTakesOverFromOneThatWasLeftBehind()
    {
        var world = new FakeProcesses { Self = 30 };
        world.Add(10);
        world.Add(20, "bash", parent: 5);  // alive, but its parents do not lead to the agent
        world.Add(30, "bash", parent: 10, T0.Plus(1));
        var here = new Live(live.Folder, world);
        here.Register(new LiveAgent("claude", 10, T0.Unix(), "conv-a", "/work", T0));
        Files.Write(here.ListenerFile(10), Live.Encode(new LiveProcess(20, T0.Unix()).ToJson()));
        here.Push(Event(1), here.Registered(10)!);
        var lines = new List<string>();
        Assert.Null(new LiveListener(new LiveProcess(10, T0.Unix()), here, x => { lines.Add(x); return true; }, once: true).Run());
        Assert.Equal(["PullPing (r): event 1"], lines);
    }

    // Held files and locks

    /// <summary>A virus scanner has the event open and lets nobody move it.</summary>
    [Fact]
    public void AHeldFileStaysWhereItIsAndTheCallSaysSo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "elsewhere an open file can be moved");
        var agent = Register(Environment.ProcessId);
        var id = Event(1).Id;
        live.Push(Event(1), agent);
        using (new FileStream(live.InboxFile(id, agent.Pid), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var clock = Stopwatch.StartNew();
            Assert.Null(live.Take(Event(1), "listener", agent, T0));
            Assert.False(live.Withdraw(id, agent.Pid));
            Assert.InRange(clock.Elapsed.TotalSeconds, 1, 10);  // tried again, for a bounded time
            Assert.IsType<EventState.Inbox>(live.State(id, agent.Pid));
        }
        var taken = live.Take(Event(1), "listener", agent, T0)!;
        Assert.Equal(id, taken.Event.Id);
        using (new FileStream(live.TakenFile(id), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(live.PutBack(taken));
            Assert.False(live.Retire(id));
            Assert.Null(live.ClaimRepeat(id));
            Assert.IsType<EventState.Taken>(live.State(id, agent.Pid));
        }
        Assert.True(live.PutBack(taken));
        Assert.IsType<EventState.Inbox>(live.State(id, agent.Pid));

        // Held for a moment only: nobody notices.
        var moment = new FileStream(live.InboxFile(id, agent.Pid), FileMode.Open, FileAccess.Read, FileShare.Read);
        var take = Task.Run(() => live.Take(Event(1), "listener", agent, T0));
        Thread.Sleep(200);
        Assert.False(take.IsCompleted);
        moment.Dispose();
        Assert.NotNull(take.GetAwaiter().GetResult());
    }

    [Fact]
    public void AHeldLockChangesNothing()
    {
        var agent = Register(Environment.ProcessId);
        live.Push(Event(1), agent);
        var hurried = new Live(live.Folder, lockWait: TimeSpan.FromMilliseconds(100));
        using (Files.Lock(live.LockFile, TimeSpan.Zero))
        {
            Assert.Null(hurried.Take(Event(1), "listener", agent, T0));
            Assert.False(hurried.Withdraw(Event(1).Id, agent.Pid));
            Assert.Throws<TimeoutException>(() => hurried.Push(Event(2), agent));
            Assert.Throws<TimeoutException>(() => hurried.MarkRead(Event(1).Id));
            Assert.IsType<EventState.Inbox>(hurried.State(Event(1).Id, agent.Pid));
        }
        Assert.NotNull(hurried.Take(Event(1), "listener", agent, T0));
    }

    [Fact]
    public async Task AHookNeverWaitsLongerThanTwoSeconds()
    {
        async Task<(string Output, string Error, int Status, double Seconds)> Hook(string name, string? input)
        {
            var clock = Stopwatch.StartNew();
            var hook = Child("live", "hook", name);
            if (input is not null)
            {
                await hook.StandardInput.WriteAsync(input);
                hook.StandardInput.Close();
            }
            await hook.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return (await hook.StandardOutput.ReadToEndAsync(), await hook.StandardError.ReadToEndAsync(), hook.ExitCode, clock.Elapsed.TotalSeconds);
        }
        const string good = """{"session_id":"conv-a","cwd":"/work"}""";
        var agent = Register(Environment.ProcessId);
        live.Push(Event(1), agent);
        using (Files.Lock(live.LockFile, TimeSpan.Zero))
        {
            foreach (var name in new[] { "stop", "ask-open", "session-start" })
            {
                var held = await Hook(name, good);
                Assert.Equal(("", "", 0), (held.Output, held.Error, held.Status));
                Assert.InRange(held.Seconds, 0, 2.5);  // the test's own start of the program included
            }
        }
        Assert.IsType<EventState.Inbox>(live.State(Event(1).Id, agent.Pid));  // nothing was lost
        var endless = await Hook("stop", null);
        Assert.Equal(("", "", 0), (endless.Output, endless.Error, endless.Status));
        Assert.InRange(endless.Seconds, 1, 2.5);
        foreach (var broken in new[] { "", "{", "[]", """{"session_id":"../x"}""" })
        {
            var answer = await Hook("stop", broken);
            Assert.Equal(("", "", 0), (answer.Output, answer.Error, answer.Status));
        }
        Assert.Equal("""{"decision":"block","reason":"PullPing (r): event 1"}""", (await Hook("stop", good)).Output);
        Assert.Equal("", (await Hook("stop", good)).Output);
        Assert.Equal(Environment.ProcessId, live.AgentHolding("conv-a")!.Pid);
    }

    // Who the agent is

    private static LiveProcess? AgentOf(params (string Path, int Start, string[] Arguments)[] parents)
    {
        var world = new FakeProcesses { Self = 100 };
        world.Add(100, "pullping.exe", 101, T0.Plus(1000));
        for (var i = 0; i < parents.Length; i++) world.Add(101 + i, parents[i].Path, 102 + i, T0.Plus(parents[i].Start), parents[i].Arguments);
        return LiveProcess.AgentAbove(world);
    }

    [Fact]
    public void TheAgentIsTheNearestParentThatIsNoShell()
    {
        const string bash = @"C:\Program Files\Git\usr\bin\bash.exe";
        Assert.Equal(104, AgentOf((bash, 90, []), (bash, 80, []), (@"C:\Program Files\Git\bin\bash.exe", 70, []), (@"C:\Users\dana\.local\bin\claude.exe", 60, []), ("explorer.exe", 1, []))!.Pid);
        Assert.Equal(101, AgentOf((@"C:\Users\dana\.local\bin\claude.exe", 60, []), ("WindowsTerminal.exe", 1, []))!.Pid);
        Assert.Equal(106, AgentOf((@"C:\Windows\System32\cmd.exe", 90, []), ("PowerShell.EXE", 80, []), ("pwsh.exe", 70, []), ("conhost.exe", 60, []), ("-zsh", 50, []), ("codex.exe", 40, []))!.Pid);
        // `node` as a small program between, and as the agent itself.
        Assert.Equal(102, AgentOf(("node.exe", 90, ["node", @"C:\tools\run-it.js"]), ("claude.exe", 80, []))!.Pid);
        Assert.Equal(101, AgentOf((@"C:\Program Files\nodejs\node.exe", 90, ["node", @"C:\npm\node_modules\@openai\codex\bin\codex.js", "resume"]), ("explorer.exe", 1, []))!.Pid);
        Assert.Equal(101, AgentOf(("node.exe", 90, ["node", "C:/npm/node_modules/@anthropic-ai/claude-code/cli.js"]), ("explorer.exe", 1, []))!.Pid);
        // A parent that is younger than its child only has the number of one that is gone.
        Assert.Null(AgentOf((bash, 90, []), ("claude.exe", 95, [])));
        Assert.Null(AgentOf());
    }

    // Small things

    [Fact]
    public void EventsOfOneInstantKeepTheirOrder()
    {
        var agent = Register(Environment.ProcessId);
        int[] order = [9, 2, 7, 1, 8, 3, 6];
        foreach (var n in order) live.Push(Event(n), agent);
        Assert.Equal(order.Select(x => Event(x).Id), live.Inbox(agent.Pid).Select(x => x.Id));
    }

    [Fact]
    public void SweepTakesTheListenersNameOfADeadAgentToo()
    {
        var world = new FakeProcesses();
        var here = new Live(live.Folder, world);
        world.Add(7);
        foreach (var pid in new[] { 7, 8 })
        {
            Files.Write(here.ListenerFile(pid), "{}"u8);
            Files.Write(here.ListenerLock(pid), []);
        }
        here.Sweep(T0);
        Assert.Equal(["7.listener.json", "7.lock"], Directory.GetFiles(folder["live", "agents"]).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }
}

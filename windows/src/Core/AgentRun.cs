using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace PullPing;

/// <summary>
/// `pullping agent-run &lt;run id&gt;`: what a terminal window runs, in place of the Mac's shell script. It starts the agent of `runs\&lt;id&gt;.json` in its
/// console, writes down that it started and how it ended, and leaves the user's shell open.
/// <para>A run id works once. The files beside the record, in order: `&lt;id&gt;.claimed` (empty, made by exactly one), `&lt;id&gt;.started` (the agent's
/// `{"pid":…,"started":…}`, `AgentOf`), `&lt;id&gt;.exit` ("&lt;exit code&gt; &lt;seconds&gt;"). Claimed without started: a crash in between, or the launcher gave up
/// (`TerminalLauncher`); whether the agent ran is not known, and nothing starts it again. Started without exit while that process is gone: it ended, how is not known.</para>
/// </summary>
internal static class AgentRun
{
    internal const string Verb = "agent-run";
    /// <summary>The window was closed, or Windows shuts down: 128 + SIGHUP, as on the Mac.</summary>
    internal const int WindowClosed = 129;
    /// <summary>The agent could not start: what a shell answers.</summary>
    internal const int NotStarted = 127;

    /// <summary>As `Guid.Lower` writes it: the id names files.</summary>
    internal static bool IsValidID(string id) => Guid.TryParseExact(id, "D", out var guid) && guid.Lower() == id;

    internal static string RecordPath(string runsDir, string id) => Path.Combine(runsDir, id + ".json");
    internal static string PromptPath(string runsDir, string id) => Path.Combine(runsDir, id + ".prompt.md");
    internal static string ClaimedPath(string runsDir, string id) => Path.Combine(runsDir, id + ".claimed");
    internal static string StartedPath(string runsDir, string id) => Path.Combine(runsDir, id + ".started");
    internal static string ExitPath(string runsDir, string id) => Path.Combine(runsDir, id + ".exit");

    /// <summary>The agent of a run as `agent-run` started it; null when none was seen.</summary>
    internal static LiveProcess? AgentOf(string runsDir, string id) => IsValidID(id) ? Json.TryRead(Files.Read(StartedPath(runsDir, id)), LiveProcess.FromJson) : null;

    /// <summary>`pullping.exe`: this program, else the one that came with the app (in its plugin's `bin`). Always the full path: a bare name could be another program.</summary>
    internal static string Program => Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("pullping", StringComparison.OrdinalIgnoreCase) ? self
        : Path.Combine(AppContext.BaseDirectory, "claude-marketplace", "plugin", "bin", "pullping.exe");

    /// <summary>All a terminal gets: no text from GitHub, no folder.</summary>
    internal static ValueList<string> Line(string id, string? program = null) => [program ?? Program, Verb, id];

    /// <summary>
    /// Null: complete, and about this run. Else what is wrong. The prompt file can only be the run's own.
    /// </summary>
    internal static string? Flaw(LaunchPlan plan, string id, string runsDir) =>
        !IsValidID(id) || plan.RunID != id ? "the run id is wrong"
        : plan.Command.Count == 0 ? "the agent command is missing"
        : !Paths.IsAbsolute(plan.Cwd) ? "the folder is missing"
        : plan.PromptPath.Length > 0 && !Paths.Same(plan.PromptPath, PromptPath(runsDir, id)) ? "the prompt file is not its own" : null;

    /// <summary>The verb. Answers with the agent's exit code, after the shell was closed.</summary>
    /// <param name="shell">false: no shell afterwards, the window closes with the agent.</param>
    /// <param name="runsDir">null = `runs` beside the rules.</param>
    internal static int Run(string id, bool shell = true, string? runsDir = null)
    {
        runsDir ??= new AutomationStore(AutomationStore.DefaultPath, repair: false).RunsDirectory!;
        if (!IsValidID(id)) return Refuse("this is no run id");
        LaunchPlan plan;
        string prompt;
        try
        {
            plan = LaunchPlan.FromJson(Json.Parse(Files.Read(RecordPath(runsDir, id)) ?? throw new DecodeException("there is no such run")));
            if (Flaw(plan, id, runsDir) is { } flaw) throw new DecodeException(flaw);
            prompt = plan.PromptPath.Length == 0 ? "" : Encoding.UTF8.GetString(Files.Read(plan.PromptPath) ?? throw new DecodeException("the prompt file is missing"));
            if (!Files.Claim(ClaimedPath(runsDir, id))) return Refuse("this run was started already");
        }
        catch (Exception e) when (e is DecodeException or IOException or UnauthorizedAccessException) { return Refuse($"this run can't start: {e.Message}"); }

        var end = new End(ExitPath(runsDir, id));
        using var watch = new Signals(end);
        var env = UserEnvironment(plan.DropVariables);
        try { if (OperatingSystem.IsWindows()) Console.Title = plan.Title; } catch (IOException) { }  // no console
        try
        {
            if (!Directory.Exists(plan.Cwd)) throw LaunchError.BadWorkingDirectory(plan.Cwd);
            plan = plan with { Command = AgentProgram.Find(plan.Command, env, plan.Cwd) };
            plan.Measure(prompt);
            using var agent = Process.Start(StartedProgram.Info(plan.Line(prompt), plan.Cwd, env))!;
            WriteStarted(StartedPath(runsDir, id), agent);
            agent.WaitForExit();
            end.Write(agent.ExitCode);
        }
        catch (Exception e) when (e is LaunchError or Win32Exception or IOException or UnauthorizedAccessException)  // npm may be updating the package
        {
            end.Write(NotStarted);
            Console.Error.WriteLine($"PullPing: the agent did not start: {e.Message}");
        }
        if (shell && Shell(env, plan.Cwd) is { } own)
        {
            try
            {
                using var open = Process.Start(StartedProgram.Info(own, Directory.Exists(plan.Cwd) ? plan.Cwd : Paths.Home(env), env))!;
                open.WaitForExit();
            }
            catch (Win32Exception e) { Console.Error.WriteLine($"PullPing: {own[0]}: {e.Message}"); }
        }
        return end.Code;
    }

    private static int Refuse(string why)
    {
        Console.Error.WriteLine($"PullPing: {why}");
        return 1;
    }

    /// <summary>A file that cannot be written does not end the agent, which runs already: the run then stays "not confirmed".</summary>
    private static void WriteStarted(string path, Process agent)
    {
        try
        {
            var at = Processes.Current.Read(agent.Id)?.StartedAt ?? new DateTimeOffset(agent.StartTime.ToUniversalTime());
            Files.Write(path, Json.Bytes(new LiveProcess(agent.Id, at.Unix()).ToJson(), JsonStyle.Live));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    /// <summary>
    /// What a new terminal of the user has: the variables Windows keeps for the user and the machine, as they are now (a tray app that started at
    /// sign-in has old ones, and a `PATH` without what was installed since), over the ones this program has. An agent's own variables (`drop`) go from
    /// the second part only: they come from a session PullPing was opened in. What the user saved himself, such as `CLAUDE_CONFIG_DIR`, stays, as what
    /// the shell profile sets does on the Mac.
    /// </summary>
    internal static Dictionary<string, string> UserEnvironment(IReadOnlyList<string>? drop = null)
    {
        var env = LaunchPlanner.LaunchEnvironment(Paths.Environment, drop);
        if (OperatingSystem.IsWindows())
            foreach (var (name, value) in Saved()) env[name] = value;
        return env;
    }

    /// <summary>Read from the registry by Windows itself, which also joins the two `PATH`s and fills in `%NAME%`. Empty when it cannot.</summary>
    [SupportedOSPlatform("windows")]
    private static unsafe Dictionary<string, string> Saved()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        if (!CreateEnvironmentBlock(out var block, user.AccessToken.DangerousGetHandle(), false)) return found;
        try
        {
            for (var at = block; *at != 0;)
            {
                var line = new string(at);
                at += line.Length + 1;
                if (line.IndexOf('=', 1) is > 0 and var i && line[0] != '=') found[line[..i]] = line[(i + 1)..];
            }
        }
        finally { _ = DestroyEnvironmentBlock(block); }
        return found;
    }

    /// <summary>PowerShell 7, else the one of Windows, else cmd; null off Windows (tests).</summary>
    private static ValueList<string>? Shell(IReadOnlyDictionary<string, string> env, string cwd)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (AgentProgram.Locate("pwsh.exe", env, cwd) is { } seven) return [seven, "-NoLogo"];
        var five = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(five) ? [five, "-NoLogo"] : [Path.Combine(Environment.SystemDirectory, "cmd.exe")];
    }

    /// <summary>The end of the agent, written once: by whoever sees it first, the wait or the closing window.</summary>
    private sealed class End(string path)
    {
        private readonly Lock gate = new();
        private readonly long began = Stopwatch.GetTimestamp();
        private bool written;
        internal int Code { get; private set; }

        internal void Write(int code)
        {
            lock (gate)
            {
                if (written) return;
                (written, Code) = (true, code);
                var seconds = (long)Stopwatch.GetElapsedTime(began).TotalSeconds;
                try { Files.Write(path, Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{code} {seconds}\n"))); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"PullPing: {e.Message}"); }
            }
        }
    }

    /// <summary>
    /// Ctrl+C and Ctrl+Break are for the agent, and later for the shell: both sit in this console and get them too. Closing the window, signing out and shutting
    /// down end this program right after the handler, so the end is written in it.
    /// </summary>
    private sealed unsafe class Signals : IDisposable
    {
        private static End? current;
        private readonly PosixSignalRegistration[] all;

        internal Signals(End end)
        {
            current = end;
            all =
            [
                PosixSignalRegistration.Create(PosixSignal.SIGINT, x => x.Cancel = true), PosixSignalRegistration.Create(PosixSignal.SIGQUIT, x => x.Cancel = true),
                PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => end.Write(WindowClosed)), PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => end.Write(WindowClosed)),
            ];
            // .NET has no word for signing out.
            if (OperatingSystem.IsWindows()) _ = SetConsoleCtrlHandler(&OnConsole, true);
        }

        [UnmanagedCallersOnly]
        private static int OnConsole(uint what)
        {
            if (what == 5) current?.Write(WindowClosed);  // CTRL_LOGOFF_EVENT
            return 0;
        }

        public void Dispose()
        {
            if (OperatingSystem.IsWindows()) _ = SetConsoleCtrlHandler(&OnConsole, false);
            foreach (var one in all) one.Dispose();
        }
    }

    [DllImport("kernel32")]
    private static extern unsafe int SetConsoleCtrlHandler(delegate* unmanaged<uint, int> handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("userenv")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CreateEnvironmentBlock(out char* block, nint token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv")]
    private static extern unsafe int DestroyEnvironmentBlock(char* block);
}

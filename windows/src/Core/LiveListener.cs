using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PullPing;

/// <summary>
/// Hands the events of one agent process to `emit`, one line each. It serves the process: which conversation that holds is the registry's business,
/// asked again for every event. Nothing may depend on its end: Windows kills it.
/// Different from the Mac, where the second listener of an agent leaves: here the newest one serves. Claude Code may leave an old one behind when its plugin
/// is loaded again, and Windows does not tell that one that nobody reads it any more. The newest writes its name into `agents/&lt;pid&gt;.listener.json`; only the
/// one named there takes events (checked under `live.lock`), and any other ends at its next look.
/// </summary>
/// <param name="emit">false = nobody reads any more.</param>
/// <param name="patience">Seconds, how long it waits for the agent's registration.</param>
/// <param name="fallback">Registered when no hook does within `patience`.</param>
internal sealed class LiveListener(LiveProcess agent, Live live, Func<string, bool> emit, bool once = false, double patience = 10, LiveAgent? fallback = null, Func<bool>? isOpen = null)
{
    /// <summary>
    /// Between two looks at the inbox, the agent and its own name. Looking costs a listing and two small files; a watcher would save half a second and
    /// would still need the looks for the rest.
    /// </summary>
    private const int Tick = 500;
    /// <summary>How long it waits for the listener before it to end. That one may hang in a write nobody reads; it takes nothing any more either way.</summary>
    private const double Handover = 3;

    internal LiveProcess Agent { get; } = agent;
    internal Live Live { get; } = live;
    internal Func<string, bool> Emit { get; } = emit;
    internal bool Once { get; } = once;
    internal double Patience { get; } = patience;
    internal LiveAgent? Fallback { get; } = fallback;
    internal Func<bool> IsOpen { get; } = isOpen ?? (() => true);

    private readonly string run = Guid.NewGuid().Lower();
    private readonly SemaphoreSlim wake = new(0);
    private volatile bool stopped;

    internal void Stop()
    {
        stopped = true;
        wake.Release();
    }

    /// <summary>No other listener wrote its name since. A file that is gone or cannot be read names nobody else.</summary>
    private bool IsNamed
    {
        get
        {
            try { return Files.Read(Live.ListenerFile(Agent.Pid)) is not { } data || Json.AsText(Json.TryParse(data).At("run")) is not { } name || name == run; }
            catch (Exception e) when (Live.IsFileTrouble(e)) { return true; }
        }
    }

    private bool IsOver => stopped || !LiveProcess.IsAlive(Agent.Pid, Agent.Started, Live.Processes) || !IsOpen() || !IsNamed;

    /// <summary>
    /// A listener that is alive and still below this agent. One whose parents do not lead to the agent any more was left behind.
    /// </summary>
    private bool IsServed => Live.Listener(Agent.Pid) is { } other && LiveProcess.IsAlive(other.Pid, other.Started, Live.Processes) &&
        LiveProcess.Parents(16, Live.Processes, other.Pid).Any(x => x.Pid == Agent.Pid);

    /// <summary>
    /// Until the agent ends, `Stop()`, a newer listener comes, or nobody reads the output. null = it ended as it should; else why it did not start.
    /// </summary>
    internal string? Run()
    {
        // `--once` ends after one event and nobody would start the plugin's listener again: it never takes over from one that works.
        if (Once && IsServed) return null;
        try
        {
            var me = LiveProcess.Of(Live.Processes.Self, Live.Processes) ?? new LiveProcess(Live.Processes.Self, 0);
            var name = me.ToJson();
            name["run"] = run;
            Live.Locked(() => { Files.Write(Live.ListenerFile(Agent.Pid), Live.Encode(name)); return true; });
        }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return $"can't write in {Live.Folder}"; }
        FileStream? life = null;
        try
        {
            for (var clock = Stopwatch.StartNew(); life is null && clock.Elapsed.TotalSeconds < Handover && !IsOver;)
                life = Files.TryLock(Live.ListenerLock(Agent.Pid), TimeSpan.FromMilliseconds(100));
            return Serve();
        }
        catch (Exception e) when (Live.IsFileTrouble(e)) { return $"can't write in {Live.Folder}"; }
        finally
        {
            // Only so that the app sees it at once: a name whose process is gone counts for nobody.
            Live.Locked(() => IsNamed && Files.Delete(Live.ListenerFile(Agent.Pid)), false);
            life?.Dispose();
        }
    }

    private string? Serve()
    {
        var clock = Stopwatch.StartNew();
        while (Live.Registered(Agent.Pid) is null)  // the plugin starts the hook and the listener together
        {
            if (IsOver) return null;
            if (clock.Elapsed.TotalSeconds >= Patience)
            {
                if (Fallback is null) return "no agent session to listen for; use --session <id>";
                Live.Register(Fallback);
                break;
            }
            Thread.Sleep(100);
        }
        while (!IsOver)
        {
            foreach (var e in Live.Inbox(Agent.Pid))
            {
                if (IsOver) return null;
                // A program that dies from here on leaves the event delivered and unread, with its agent's name on it: it is repeated once.
                var taken = Live.Locked(() => IsNamed && Live.Registered(Agent.Pid) is { } holder ? Live.Take(e, "listener", holder, DateTimeOffset.UtcNow) : null, null);
                if (taken is null) continue;
                if (!Emit(LiveCLI.OneLine(taken.Event.Line)))
                {
                    Live.PutBack(taken);
                    return null;
                }
                if (taken.Event.Prompt.Length == 0)
                {
                    try { Live.MarkRead(taken.Event.Id); } catch (Exception x) when (Live.IsFileTrouble(x)) { }
                }
                if (Once) return null;
            }
            wake.Wait(Tick);
        }
        return null;
    }
}

/// <summary>
/// The program's standard output for the listener. Not `Console`: that one takes a reader who went away for success, and this is the only sign of it.
/// </summary>
internal static class ListenerOutput
{
    /// <summary>One line in UTF-8, written at once. false: nobody reads any more.</summary>
    internal static bool WriteLine(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        try
        {
            if (OperatingSystem.IsWindows()) return WriteWindows(bytes);
            using var stream = new FileStream(new SafeFileHandle(1, ownsHandle: false), FileAccess.Write, 0);
            stream.Write(bytes);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static unsafe bool WriteWindows(ReadOnlySpan<byte> bytes)
    {
        var output = GetStdHandle(-11);
        fixed (byte* all = bytes)
            for (var done = 0; done < bytes.Length;)
            {
                if (!WriteFile(output, all + done, bytes.Length - done, out var written, 0) || written <= 0) return false;
                done += written;
            }
        return true;
    }

    [DllImport("kernel32")]
    private static extern nint GetStdHandle(int which);

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool WriteFile(nint file, byte* data, int length, out int written, nint overlapped);
}

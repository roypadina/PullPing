namespace PullPing;

/// <summary>`TrackedState` as JSON (ISO 8601 dates): whole-file writes, debounced 1 s. Thread-safe. Only the app writes it; the command line reads.</summary>
internal sealed class StateStore
{
    /// <summary>`state.json` in the data folder; `PULLPING_STATE` names another one.</summary>
    internal static string DefaultPath => Paths.Data(Paths.Environment, "PULLPING_STATE", "state.json");

    /// <summary>How long changes are collected before they are written.</summary>
    internal static TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

    private readonly Lock gate = new();
    /// <summary>One write at a time, and never an older state over a newer one.</summary>
    private readonly Lock writing = new();
    private TrackedState value = new();
    private bool saveScheduled, waiting;
    private int holds;

    /// <summary>null = memory only.</summary>
    internal string? File { get; }

    /// <summary>
    /// A corrupt file is renamed (`Files.SetAside`) and the store starts empty. A file that is there but cannot be read (another
    /// program holds it) throws: starting empty would write over it.
    /// </summary>
    internal StateStore(string? file)
    {
        File = file;
        if (file is null || Files.Read(file) is not { } data) return;
        try { value = Decode(data); }
        catch (DecodeException e)
        {
            EventLog.Error("state", $"state file unreadable, moved to {Files.SetAside(file, "state")}", e);
        }
    }

    /// <summary>Swift's `StateStore.decoder` on a whole state; throws <see cref="DecodeException"/>.</summary>
    internal static TrackedState Decode(byte[] data) => TrackedState.FromJson(Json.Parse(data));
    internal static byte[] Encode(TrackedState state) => Json.Bytes(state.ToJson(), JsonStyle.Compact);

    /// <summary>For the command line: the state as it is on disk, empty when there is none or it cannot be read. Never moves the file.</summary>
    internal static TrackedState Peek(string? file = null)
    {
        try { return Files.Read(file ?? DefaultPath) is { } data ? Decode(data) : new(); }
        catch (Exception e) when (e is DecodeException or IOException or UnauthorizedAccessException) { return new(); }
    }

    /// <summary>A copy: setting its properties changes nothing here.</summary>
    internal TrackedState State { get { lock (gate) return value with { }; } }

    /// <summary>Changes a copy under the lock, makes it the state, then schedules a save. When `body` throws, nothing changed.</summary>
    internal T Update<T>(Func<TrackedState, T> body)
    {
        T result;
        lock (gate)
        {
            var copy = value with { };
            result = body(copy);
            value = copy with { };  // `body` may have kept the object
        }
        ScheduleSave();
        return result;
    }

    internal void Update(Action<TrackedState> body) => Update(state => { body(state); return true; });

    /// <summary>Writes now (on quit, at the end of smoke mode). A failure is logged and the state stays in memory. True when it is on disk; false during a `Hold`.</summary>
    internal bool Save()
    {
        if (File is null) return true;
        lock (writing)
        {
            TrackedState snapshot;
            lock (gate)
            {
                saveScheduled = false;
                if (holds > 0)
                {
                    waiting = true;
                    return false;
                }
                snapshot = value;
            }
            try
            {
                Files.Write(File, Encode(snapshot));
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                EventLog.Error("state", "state save failed", e);
                return false;
            }
        }
    }

    /// <summary>A check is under way or being handled.</summary>
    internal bool IsHeld { get { lock (gate) return holds > 0; } }

    /// <summary>
    /// Nothing is written until this is given back. Held from a check of GitHub until the runs that follow from its events are saved: after a
    /// crash in between, the next check finds the same events again. (The Mac saves on its own clock and could lose a rule's start.)
    /// </summary>
    internal IDisposable Hold()
    {
        lock (gate) holds++;
        return new Held(this);
    }

    private sealed class Held(StateStore store) : IDisposable
    {
        private StateStore? store = store;
        public void Dispose() => Interlocked.Exchange(ref store, null)?.Release();
    }

    private void Release()
    {
        lock (gate)
        {
            if (--holds > 0 || !waiting) return;
            waiting = false;
        }
        ScheduleSave();
    }

    /// <summary>Drops closed/merged PRs past retention (by `ClosedAt`) and ignored ids. Open PRs never expire.</summary>
    internal static void Prune(TrackedState state, int retentionDays, DateTimeOffset now)
    {
        var cutoff = now.Plus(-retentionDays * 86_400.0);
        state.Prs = state.Prs.Filter((id, pr) => !state.IgnoredIDs.Contains(id) && (pr.State == PRState.Open || (pr.ClosedAt ?? now) > cutoff));
    }

    private void ScheduleSave()
    {
        if (File is null) return;
        lock (gate)
        {
            if (holds > 0)
            {
                waiting = true;
                return;
            }
            if (saveScheduled) return;
            saveScheduled = true;
        }
        _ = Task.Delay(SaveDelay).ContinueWith(_ => Save(), TaskScheduler.Default);  // holds the store: a pending write outlives the last reference
    }
}

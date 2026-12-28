namespace PullPing;

/// <summary>
/// "Something changed in the data folder": how the running app hears of what the command line wrote (Swift: `ConfigChange`, a
/// broadcast that says no more either). It is a hint to look, never the only one: the app's clock looks too.
/// </summary>
internal sealed class FolderWatch : IDisposable
{
    /// <summary>From the first change to the call, as on the Mac: a flood is one look per quarter second.</summary>
    internal static readonly TimeSpan Burst = TimeSpan.FromMilliseconds(250);
    /// <summary>How often it looks whether the folder is still the one it watches: nobody says when the folder itself was moved away.</summary>
    private static readonly TimeSpan Check = TimeSpan.FromSeconds(5);

    private readonly record struct Stamp(DateTime Written, long Length);

    private readonly Lock gate = new();
    private readonly string folder;
    private readonly Action changed;
    private readonly string[] except;
    private readonly SynchronizationContext? context = SynchronizationContext.Current;
    private readonly Timer flush, check;
    private readonly HashSet<string> touched = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Stamp?> own = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? watcher;
    private DateTime made;
    private bool pending, missed, disposed;

    /// <param name="folder">With everything below it. It may not exist yet, or go away and come back.</param>
    /// <param name="changed">Called on the thread this is made on when that has a `SynchronizationContext` (the app's), else on the pool.</param>
    /// <param name="except">Folders directly in it that do not count, as on the Mac: the live folder, which hooks write to all day.</param>
    internal FolderWatch(string folder, Action changed, params string[] except)
    {
        (this.folder, this.changed, this.except) = (Path.GetFullPath(folder), changed, except);
        flush = new Timer(_ => Flush());
        check = new Timer(_ => { if (watcher is null || made != MadeAt()) Start(again: true); });
        Start(again: false);
        check.Change(Check, Check);
    }

    /// <summary>
    /// The app itself just wrote, replaced or deleted this file: no call for it, until somebody else changes it. Call it while
    /// the file's lock is still held, else another program's write in between is taken for the app's.
    /// </summary>
    internal void Wrote(string path)
    {
        lock (gate) own[Path.GetRelativePath(folder, Path.GetFullPath(path))] = Look(path);
    }

    public void Dispose()
    {
        FileSystemWatcher? old;
        lock (gate)
        {
            disposed = true;
            (old, watcher) = (watcher, null);
            flush.Dispose();
            check.Dispose();
        }
        old?.Dispose();
    }

    private void Start(bool again)
    {
        FileSystemWatcher? next = null, old;
        var at = MadeAt();
        try
        {
            if (Directory.Exists(folder))
            {
                next = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                };
                next.Created += (_, e) => Touch(e.Name);
                next.Changed += (_, e) => Touch(e.Name);
                next.Deleted += (_, e) => Touch(e.Name);
                next.Renamed += (_, e) => { Touch(e.OldName); Touch(e.Name); };
                // Too much at once, or the folder is gone. Whatever it was: begin again, soon but not in a tight loop.
                next.Error += (_, _) => Broken();
                next.EnableRaisingEvents = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)  // gone since the line above
        {
            next?.Dispose();
            next = null;
        }
        lock (gate)
        {
            (old, watcher) = disposed ? (next, null) : (watcher, next);
            made = at;
            if (watcher is not null && again)
            {
                missed = true;
                Schedule();
            }
        }
        old?.Dispose();
    }

    private void Broken()
    {
        lock (gate)
        {
            if (disposed) return;
            made = default;
            check.Change(Burst, Check);
        }
    }

    private DateTime MadeAt()
    {
        try { return Directory.GetCreationTimeUtc(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
    }

    private void Touch(string? name)
    {
        if (string.IsNullOrEmpty(name) || IsIgnored(name)) return;
        lock (gate)
        {
            if (disposed) return;
            touched.Add(name);
            Schedule();
        }
    }

    private void Schedule()
    {
        if (pending) return;
        pending = true;
        flush.Change(Burst, Timeout.InfiniteTimeSpan);
    }

    /// <summary>`Files` writes a `.tmp` beside the file first, and every reader opens the `.lock`.</summary>
    private bool IsIgnored(string name) =>
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
        except.Contains(name.Split(Path.DirectorySeparatorChar)[0], StringComparer.OrdinalIgnoreCase);

    private void Flush()
    {
        string[] names;
        bool news;
        lock (gate)
        {
            (names, news) = ([.. touched], missed);
            touched.Clear();
            pending = missed = false;
        }
        foreach (var name in names) news |= IsNews(name);
        if (!news) return;
        if (context is null) Call();
        else context.Post(_ => Call(), null);
    }

    private void Call()
    {
        lock (gate) if (disposed) return;
        changed();
    }

    private bool IsNews(string name)
    {
        var path = Path.Combine(folder, name);
        if (Directory.Exists(path)) return false;  // Windows reports a folder too when a file in it changes
        lock (gate)
        {
            if (!own.TryGetValue(name, out var stamp)) return true;
            if (stamp == Look(path)) return false;
            own.Remove(name);
            return true;
        }
    }

    /// <summary>null: no such file.</summary>
    private static Stamp? Look(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new Stamp(file.LastWriteTimeUtc, file.Length) : null;
    }
}

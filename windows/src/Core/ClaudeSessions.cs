using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>What Claude Code's own files say about its sessions. `env` decides the folders: `CLAUDE_CONFIG_DIR` then `.claude` in the user profile.</summary>
internal static class ClaudeSessions
{
    internal const int MaxBytes = 256 * 1024;
    internal const int MaxLines = 20;

    internal static string? LaunchDirectory(string sessionID, IReadOnlyDictionary<string, string> env)
    {
        if (!LaunchPlanner.IsValidSessionID(sessionID)) return null;
        foreach (var path in TranscriptPaths(sessionID, env))
        {
            try
            {
                using var stream = Files.Open(path);
                var bytes = new byte[MaxBytes];
                var data = bytes.AsSpan(0, stream.ReadAtLeast(bytes, bytes.Length, false));
                for (var lines = 0; lines < MaxLines && !data.IsEmpty;)
                {
                    var end = data.IndexOf((byte)'\n');
                    var line = end < 0 ? data : data[..end];
                    data = end < 0 ? [] : data[(end + 1)..];
                    if (line.IsEmpty) continue;
                    lines++;
                    if (Json.AsText(Json.TryParse(line).At("cwd")) is { Length: > 0 } cwd) return Paths.FromGitBash(cwd);
                }
            }
            catch (Exception e) when (Unreadable(e)) { }
        }
        return null;
    }

    internal static string? TranscriptPath(string sessionID, IReadOnlyDictionary<string, string> env) =>
        LaunchPlanner.IsValidSessionID(sessionID) ? TranscriptPaths(sessionID, env).FirstOrDefault(path => File.Exists(path) || Directory.Exists(path)) : null;

    private static IEnumerable<string> TranscriptPaths(string sessionID, IReadOnlyDictionary<string, string> env) =>
        ProjectDirectories(env).SelectMany(projects => Entries(projects).Select(project => Path.Combine(project, sessionID + ".jsonl")));

    internal static ValueList<string> ProjectDirectories(IReadOnlyDictionary<string, string> env)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var projects = new List<string>();
        foreach (var config in DefaultConfigs(env))
        {
            var folder = Path.Combine(config, "projects");
            if (!Directory.Exists(folder)) continue;
            try
            {
                if (seen.Add(Paths.Key(RealDirectory(folder)))) projects.Add(folder);
            }
            catch (Exception e) when (Unreadable(e)) { }
        }
        return projects.ToValueList();
    }

    private static string RealDirectory(string path)
    {
        // The symlink can be the profile itself or any of its parents.
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        foreach (var part in Paths.Parts(full[root.Length..]))
        {
            var directory = new DirectoryInfo(Path.Combine(root, part));
            root = directory.ResolveLinkTarget(returnFinalTarget: true) is { } target ? RealDirectory(target.FullName) : directory.FullName;
        }
        return root;
    }

    internal static ValueList<string> ConfigDirectories(IReadOnlyDictionary<string, string> env) =>
        [.. DefaultConfigs(env), .. Entries(AgentHome(env)).Where(path => Path.GetFileName(path).StartsWith(".claude-", StringComparison.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal)];

    private static IEnumerable<string> DefaultConfigs(IReadOnlyDictionary<string, string> env)
    {
        if (Paths.Variable(env, "CLAUDE_CONFIG_DIR") is { } config) yield return config;
        yield return Path.Combine(AgentHome(env), ".claude");
    }

    internal static string AgentHome(IReadOnlyDictionary<string, string> env) =>
        Paths.Variable(env, "USERPROFILE") ?? Paths.Home(env);

    internal static string[] Entries(string folder)
    {
        try { return Directory.GetFileSystemEntries(folder); }
        catch (Exception e) when (Unreadable(e)) { return []; }
    }

    internal static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException;

    /// <summary>One line of Claude's session list.</summary>
    internal sealed record Running(string? Name = null, string? Socket = null, bool Busy = false)
    {
        internal int Pid { get; init; }
        internal string? Status { get; init; }
        internal DateTimeOffset? StatusAt { get; init; }
        internal string? WaitingFor { get; init; }
    }

    /// <summary>Swift's `running(sessionID:env:configDir:isAlive:)`. `isAlive` null = asks `processes` whether the process is alive and started before the file was written.</summary>
    internal static ValueList<Running> RunningNow(string sessionID, IReadOnlyDictionary<string, string> env, IProcesses processes, string? configDir = null, Func<int, bool>? isAlive = null)
    {
        var seen = new HashSet<int>();
        var found = new List<Running>();
        foreach (var config in configDir is null ? ConfigDirectories(env) : [configDir])
        {
            foreach (var path in Entries(Path.Combine(config, "sessions")).OrderBy(path => path, StringComparer.Ordinal))
            {
                if (!path.EndsWith(".json", StringComparison.Ordinal)) continue;
                try
                {
                    var entry = Json.TryRead(Files.Read(path), ReadEntry);
                    if (entry is not null && entry.SessionID == sessionID && entry.Session.Pid > 0 && seen.Add(entry.Session.Pid)
                        && (isAlive?.Invoke(entry.Session.Pid) ?? Owns(entry.Session.Pid, path, processes)))
                    {
                        found.Add(entry.Session);
                    }
                }
                catch (Exception e) when (Unreadable(e)) { }
            }
        }
        return found.ToValueList();
    }

    private static bool Owns(int pid, string path, IProcesses processes)
    {
        if (processes.Read(pid) is not { } process) return false;
        try
        {
            var file = new FileInfo(path);
            return !file.Exists || process.StartedAt <= new DateTimeOffset(file.CreationTimeUtc).Plus(1);
        }
        catch (Exception e) when (Unreadable(e)) { return true; }
    }

    internal static ValueList<int> Pids(IReadOnlyDictionary<string, string> env) =>
        ConfigDirectories(env).SelectMany(config => Entries(Path.Combine(config, "sessions"))).Select(Path.GetFileName)
            .Where(name => name is not null && name.EndsWith(".json", StringComparison.Ordinal))
            .Select(name => Text.Int(name![..^5])).OfType<int>().ToValueList();

    private sealed record Entry(string SessionID, Running Session);

    private static Entry ReadEntry(JsonNode? node)
    {
        var entry = Json.Object(node);
        var status = entry.Read("status", Json.Text);
        return new(entry.Need("sessionId", Json.Text), new(entry.Read("name", Json.Text), entry.Read("messagingSocketPath", Json.Text), status == "busy")
        {
            Pid = entry.Need("pid", Json.Int),
            Status = status,
            StatusAt = entry.Read("statusUpdatedAt", Json.Millis1970),
            WaitingFor = entry.Read("waitingFor", Json.Text),
        });
    }
}

namespace PullPing;

/// <summary>
/// The data folder: `%LOCALAPPDATA%\PullPing`, or `PULLPING_HOME` (tests, a second instance). Off Windows this code only runs as a
/// test, so there it needs `PULLPING_HOME` and refuses the Mac app's own folder, however it is spelled.
/// </summary>
internal static class AppHome
{
    internal const string Variable = "PULLPING_HOME";

    internal static string Folder => FolderFrom(Environment.GetEnvironmentVariable(Variable));

    /// <summary>A folder of its own was named: only then may another server address be used (`GitHubServer`).</summary>
    internal static bool IsTest => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Variable)) &&
        (!OperatingSystem.IsWindows() || !Same(Resolved(Folder), Resolved(DefaultFolder())));

    internal static string FolderFrom(string? named)
    {
        if (!string.IsNullOrEmpty(named))
        {
            var folder = Path.GetFullPath(named);
            Guard(folder);
            return folder;
        }
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException($"refused: outside Windows this program needs {Variable}, a test folder");
        return DefaultFolder();
    }

    internal static string DefaultFolder()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrEmpty(local) ? throw new InvalidOperationException("cannot find the local application data folder") : Path.Combine(local, "PullPing");
    }

    /// <summary>Called by every write (`Files`): nothing on a Mac may touch the Mac app's data.</summary>
    internal static void Guard(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var resolved = Resolved(path);
        const string tail = "Library/Application Support/PullPing";
        foreach (var home in new[] { Path.Combine("/Users", Environment.UserName), Environment.GetEnvironmentVariable("HOME") ?? "" })
            if (home.Length > 0 && Inside(resolved, Resolved(Path.Combine(home, tail))))
                throw new InvalidOperationException($"refused: this is the Mac app's own data folder. Set {Variable} to a test folder.");
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Inside(string path, string folder) =>
        Same(path, folder) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>The full path with every link followed, also when its last parts do not exist yet.</summary>
    internal static string Resolved(string path, int depth = 0)
    {
        var full = Path.GetFullPath(path);
        const string dataVolume = "/System/Volumes/Data";
        if (!OperatingSystem.IsWindows() && full.StartsWith(dataVolume + "/", StringComparison.OrdinalIgnoreCase)) full = full[dataVolume.Length..];
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, part);
            var target = depth < 40 ? new FileInfo(next).LinkTarget : null;
            current = target is null ? next : Resolved(Path.Combine(current, target), depth + 1);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }
}

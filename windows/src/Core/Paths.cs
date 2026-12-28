namespace PullPing;

/// <summary>Folders and files as people, settings and transcripts write them.</summary>
internal static class Paths
{
    /// <summary>The environment as Swift's `ProcessInfo.environment`; on Windows names have no case.</summary>
    internal static IReadOnlyDictionary<string, string> Environment
    {
        get
        {
            var all = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry one in System.Environment.GetEnvironmentVariables())
                if (one is { Key: string key, Value: string value }) all[key] = value;
            return all;
        }
    }

    /// <summary>A variable that is set and not empty.</summary>
    internal static string? Variable(IReadOnlyDictionary<string, string> env, string name) => env.GetValueOrDefault(name) is { Length: > 0 } value ? value : null;

    /// <summary>The user's folder: `HOME` (Git Bash writes it its own way), else `USERPROFILE`, else what the system says.</summary>
    internal static string Home(IReadOnlyDictionary<string, string> env) =>
        Variable(env, "HOME") is { } home && IsAbsolute(FromGitBash(home)) ? FromGitBash(home)
            : Variable(env, "USERPROFILE") ?? System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);

    internal static bool IsAbsolute(string path) => Path.IsPathFullyQualified(path);

    /// <summary>Starts with `~` alone or before a slash.</summary>
    internal static bool HasTilde(string path) => path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal);

    /// <summary>`~`, `~/x` and `~\x` in the user's folder; anything else as it is.</summary>
    internal static string Expand(string path, string home) =>
        path == "~" ? home : HasTilde(path) ? home + Path.DirectorySeparatorChar + path[2..] : path;

    /// <summary>`/c/Users/x` as `C:\Users\x`, `/c` as `C:\`. Only for texts of Git Bash, and only on Windows (<paramref name="windows"/>).</summary>
    internal static string FromGitBash(string path, bool? windows = null)
    {
        if (!(windows ?? OperatingSystem.IsWindows()) || path.Length < 2 || path[0] != '/' || !char.IsAsciiLetter(path[1]) || (path.Length > 2 && path[2] != '/')) return path;
        return char.ToUpperInvariant(path[1]) + ":\\" + (path.Length > 3 ? path[3..].Replace('/', '\\') : "");
    }

    /// <summary>One spelling for comparing: `/` between parts, none at the end (but for a root), no letter case.</summary>
    internal static string Key(string path)
    {
        var key = path.Replace('\\', '/');
        var end = key.TrimEnd('/');
        return (end.Length == 0 || end.EndsWith(':') ? key.Length == 0 ? "" : end + "/" : end).ToLowerInvariant();
    }

    internal static bool Same(string a, string b) => string.Equals(Key(a), Key(b), StringComparison.Ordinal);

    /// <summary>The folder itself or something in it.</summary>
    internal static bool Inside(string path, string folder)
    {
        var (key, parent) = (Key(path), Key(folder));
        return key == parent || key.StartsWith(parent.EndsWith('/') ? parent : parent + "/", StringComparison.Ordinal);
    }

    /// <summary>The parts between slashes of both kinds, without empty ones.</summary>
    internal static string[] Parts(string path) => path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Where a file of the app is: what the variable names (tests, scratch runs), else its name in the data folder. A name without a folder
    /// counts from the data folder, never from the current one.
    /// </summary>
    internal static string Data(IReadOnlyDictionary<string, string> env, string variable, params string[] name) =>
        Variable(env, variable) is not { } path ? Path.Combine([AppHome.Folder, .. name]) : Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(AppHome.Folder, path));
}

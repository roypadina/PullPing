using System.Diagnostics;
using System.Text;

namespace PullPing;

/// <summary>One worktree of a clone.</summary>
/// <param name="Main">Its main worktree.</param>
/// <param name="Keys">`owner/name` of its remotes, lowercased.</param>
/// <param name="Root">The Repository folder it was found under; null when it was looked at by itself.</param>
internal sealed record RepoEntry(string Path, string Main, string? Branch, ValueList<string> Keys, string? Root);

/// <summary>The clones under the Repository folders, by their remotes.</summary>
internal sealed record RepoIndex(DateTimeOffset ScannedAt)
{
    internal const int MaxDepth = 3, MaxDirectories = 5000;
    internal const double MaxSeconds = 2.0;

    internal ValueList<RepoEntry> Entries { get; init; } = [];
    internal ValueList<string> Roots { get; init; } = [];
    internal bool Truncated { get; init; }

    /// <summary>
    /// Each root (`~` expanded, skipped unless an existing folder) and the folders up to 3 levels below it, in order; hidden names, `node_modules`
    /// and `.build` are skipped and a clone is a leaf (submodules and nested clones are not indexed). A main clone adds its linked worktrees,
    /// wherever they are. At most `cap` folders and 2 s.
    /// </summary>
    internal static RepoIndex Scan(IReadOnlyList<string> roots, string home, DateTimeOffset now, int cap = MaxDirectories)
    {
        var entries = new List<RepoEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var visited = 0;
        var clock = Stopwatch.StartNew();
        // False: a cap stopped the walk.
        bool Walk(string root)
        {
            if (Add(EntriesAt(root, root))) return true;
            List<string> level = [root];
            for (var depth = 1; depth <= MaxDepth; depth++)
            {
                var next = new List<string>();
                foreach (var folder in level)
                    foreach (var name in Names(folder).Where(x => !x.StartsWith('.') && x is not ("node_modules" or ".build")))
                    {
                        var path = Path.Combine(folder, name);
                        if (!Directory.Exists(path)) continue;
                        visited++;
                        if (visited > cap || clock.Elapsed.TotalSeconds > MaxSeconds) return false;
                        if (!Add(EntriesAt(path, root)) && depth < MaxDepth) next.Add(path);
                    }
                level = next;
            }
            return true;
        }
        bool Add(ValueList<RepoEntry>? found)
        {
            entries.AddRange((found ?? []).Where(x => seen.Add(Paths.Key(x.Path))));
            return found is not null;
        }
        var whole = roots.Select(x => LaunchPlanner.FindDirectory(x, home)).OfType<string>().All(Walk);
        return new(now) { Entries = entries.ToValueList(), Roots = roots.ToValueList(), Truncated = !whole };
    }

    /// <summary>The clone that contains `path` (walks up at most 8 levels to the nearest `.git`); null when none.</summary>
    internal static RepoEntry? Inspect(string path)
    {
        string? folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var i = 0; i <= 8 && folder is not null; i++, folder = Path.GetDirectoryName(folder))
            if (EntriesAt(folder, null) is { Count: > 0 } found) return found[0];
        return null;
    }

    /// <summary>
    /// `owner/repo`, lowercased: the last two path segments of a remote URL, `.git` and a trailing `/` dropped, the host ignored
    /// (SSH aliases, GitHub Enterprise, mirrors). null when it doesn't end in two name segments.
    /// </summary>
    internal static string? Key(string remoteURL)
    {
        var url = Text.TrimSpaces(remoteURL).TrimEnd('/');
        if (url.EndsWith(".git", StringComparison.Ordinal)) url = url[..^4];
        var parts = url.Split(['/', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var key = $"{parts[^2]}/{parts[^1]}";
        return LaunchPlanner.IsValidRepo(key) ? key.ToLowerInvariant() : null;
    }

    /// <summary>
    /// The worktree at exactly `folder` (no walking up): a main clone with its linked worktrees whose folder still exists, or one
    /// linked worktree. null = not a clone. (Swift's `entries(at:root:)`.)
    /// </summary>
    internal static ValueList<RepoEntry>? EntriesAt(string folder, string? root)
    {
        var git = Path.Combine(folder, ".git");
        if (Directory.Exists(git))
        {
            var keys = RemoteKeys(Path.Combine(git, "config"));
            var found = new List<RepoEntry> { new(folder, folder, Branch(git), keys, root) };
            var worktrees = Path.Combine(git, "worktrees");
            foreach (var name in Names(worktrees))
            {
                // `gitdir` holds `<worktree>/.git`.
                var one = Path.Combine(worktrees, name);
                if (FirstLine(Path.Combine(one, "gitdir")) is { } line && Resolve(line, one) is var target && Path.Exists(target) && Path.GetDirectoryName(target) is { } tree)
                    found.Add(new(tree, folder, Branch(one), keys, root));
            }
            return found.ToValueList();
        }
        // A linked worktree (or a `--separate-git-dir` clone): `gitdir: <main>/.git/worktrees/<name>`.
        if (FirstLine(git) is not { } link || !link.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
        var gitdir = Resolve(Text.TrimSpaces(link[7..]), folder);
        var (main, common) = (folder, gitdir);
        if (FirstLine(Path.Combine(gitdir, "commondir")) is { } shared)
        {
            common = Path.TrimEndingDirectorySeparator(Resolve(shared, gitdir));
            if (Path.GetFileName(common) == ".git") main = Path.GetDirectoryName(common) ?? folder;
        }
        return [new(folder, main, Branch(gitdir), RemoteKeys(Path.Combine(common, "config")), root)];
    }

    /// <summary>`ref: refs/heads/&lt;branch&gt;` in `HEAD`: the branch; detached: null.</summary>
    private static string? Branch(string gitdir)
    {
        const string prefix = "ref: refs/heads/";
        return FirstLine(Path.Combine(gitdir, "HEAD")) is { } line && line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..] : null;
    }

    /// <summary>Every `url = …` in a `[remote "…"]` section, as keys.</summary>
    private static ValueList<string> RemoteKeys(string config)
    {
        var keys = new List<string>();
        var inRemote = false;
        foreach (var line in Text.Lines(ReadText(config) ?? "").Select(Text.TrimSpaces))
        {
            if (line.StartsWith('[')) { inRemote = line.StartsWith("[remote ", StringComparison.Ordinal); continue; }
            var at = line.IndexOf('=');
            if (inRemote && at >= 0 && Text.TrimSpaces(line[..at]) == "url" && Key(line[(at + 1)..]) is { } key && !keys.Contains(key)) keys.Add(key);
        }
        return keys.ToValueList();
    }

    private static string? FirstLine(string path) =>
        Text.Lines(ReadText(path) ?? "").FirstOrDefault() is { } line && Text.TrimSpaces(line) is { Length: > 0 } text && !text.Contains('\0') ? text : null;

    /// <summary>Null when it cannot be read or is no UTF-8. Git may have it open.</summary>
    private static string? ReadText(string path)
    {
        try
        {
            using var reader = new StreamReader(Files.Open(path), new UTF8Encoding(false, throwOnInvalidBytes: true));
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException) { return null; }
    }

    /// <summary>The names in a folder, sorted; none when it cannot be read.</summary>
    internal static IEnumerable<string> Names(string folder)
    {
        try { return [.. Directory.EnumerateFileSystemEntries(folder).Select(x => Path.GetFileName(x)).Order(StringComparer.Ordinal)]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Absolute as is, else relative to `folder` (git 2.48 and later can write relative worktree paths); `..` resolved. Git writes `C:/…` on Windows, some shells `/c/…`.</summary>
    private static string Resolve(string path, string folder) => Path.GetFullPath(Path.Combine(folder, Paths.FromGitBash(path)));
}

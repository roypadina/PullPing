namespace PullPing;

/// <summary>
/// Finds the program behind an agent command: Windows' part of what the Mac leaves to the user's shell. Only programs (`.exe`) start: a `.cmd`,
/// `.bat` or `.ps1` hands its arguments to a shell, and the prompt holds text from GitHub. The npm packages of the two agents are
/// known by their folder, and their script starts with Node directly.
/// </summary>
internal static class AgentProgram
{
    private static readonly string[] Packages = ["@anthropic-ai/claude-code", "@openai/codex"];
    private static readonly string[] Shells = ["cmd", "powershell", "pwsh", "bash", "sh", "zsh", "fish", "nu", "wsl", "git-bash", "git-cmd"];
    /// <summary>`;` starts another command of theirs, also inside an argument.</summary>
    private static readonly string[] WindowsTerminals = ["wt", "wtd", "WindowsTerminal"];
    /// <summary>`ssh` gives its arguments to the shell of the other computer, Volta's `claude.exe` and `node.exe` are links to a program that gives them to `cmd`.</summary>
    private static readonly string[] Fronts = [.. WindowsTerminals, "ssh", "volta-shim"];
    private static readonly string[] Extensions = [".exe", ".cmd", ".bat", ".ps1"];

    /// <summary>
    /// `command` with its first word as a full path: looked up in `PATH`, `.exe` in every folder before scripts in any; the npm packages of
    /// Claude Code and Codex become `node.exe` and their script. Throws `LaunchError.ProgramNotFound` or `.UnsafeCommand`. A command that
    /// went through here comes back as it is.
    /// </summary>
    /// <param name="cwd">Where the agent will run, the repository's folder most of the time: never looked in, also when `PATH` names it or a folder of the same clone.</param>
    internal static ValueList<string> Find(IReadOnlyList<string> command, IReadOnlyDictionary<string, string> env, string? cwd = null)
    {
        var name = command.Count > 0 ? command[0] : "";
        var found = Locate(name, env, cwd) ?? throw LaunchError.ProgramNotFound(name);
        if (!IsProgram(found)) return [.. Packaged(found, env, cwd) ?? throw LaunchError.UnsafeCommand(name), .. command.Skip(1)];
        if (HandsOn(found)) throw LaunchError.UnsafeCommand(name, shell: true);
        return [found, .. command.Skip(1)];
    }

    /// <summary>The program of this word of a command line is a shell.</summary>
    internal static bool IsShell(string word) => Shells.Contains(NameOf(word), StringComparer.OrdinalIgnoreCase);
    internal static bool IsWindowsTerminal(string word) => WindowsTerminals.Contains(NameOf(word), StringComparer.OrdinalIgnoreCase);
    private static string NameOf(string program) => Path.GetFileNameWithoutExtension(Paths.Parts(program).LastOrDefault() ?? "");

    /// <summary>It, or the program it is a link to, reads its arguments once more as commands.</summary>
    private static bool HandsOn(string program)
    {
        var real = program;
        try { real = File.ResolveLinkTarget(program, returnFinalTarget: true)?.FullName ?? program; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }  // Windows cannot start it either
        return new[] { program, real }.Any(x => IsShell(x) || Fronts.Contains(NameOf(x), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The file behind a name, a program or a script; null when there is none. Only absolute folders of `PATH` count: `.`, an empty entry or
    /// `tools\x.exe` would mean the folder the agent runs in, and anybody can put a `claude.exe` in a repository: nothing in the clone around `cwd` is found.
    /// </summary>
    internal static string? Locate(string name, IReadOnlyDictionary<string, string> env, string? cwd = null)
    {
        name = Paths.Expand(Paths.FromGitBash(name), Paths.Home(env));
        if (name.Length == 0 || name.Contains('\0')) return null;
        IEnumerable<string> folders;
        if (Paths.IsAbsolute(name)) folders = [""];
        else if (name.IndexOfAny(['/', '\\', ':']) >= 0) return null;
        else
        {
            var at = cwd is null ? null : Path.GetFullPath(cwd);
            var clone = at is null ? null : RepoIndex.Inspect(at)?.Path;
            // Some keep their own folder in git: their programs are in there.
            if (clone is not null && Paths.Inside(Paths.Home(env), clone)) clone = null;
            folders = (Paths.Variable(env, "PATH") ?? "").Split(Path.PathSeparator).Select(x => x.Trim().Trim('"')).Where(Paths.IsAbsolute).Select(Path.GetFullPath)
                .Where(x => (at is null || !Paths.Same(x, at)) && (clone is null || !Paths.Inside(x, clone))).ToList();
        }
        IEnumerable<string> endings = Extensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase) ? [""] : OperatingSystem.IsWindows() ? Extensions : ["", .. Extensions];
        return endings.SelectMany(_ => folders, (ending, folder) => Path.Combine(folder, name + ending)).FirstOrDefault(File.Exists) is { } file ? Path.GetFullPath(file) : null;
    }

    /// <summary>On a Mac (tests) a program has no ending.</summary>
    internal static bool IsProgram(string file) =>
        Path.GetExtension(file) is var ending && (ending.Equals(".exe", StringComparison.OrdinalIgnoreCase) || (!OperatingSystem.IsWindows() && !Extensions.Contains(ending)));

    /// <summary>
    /// npm's `claude.cmd` or `codex.cmd`: the package lies beside it in `node_modules`, and its own package.json says what the command starts.
    /// The text of the `.cmd` is never read. Null: another script.
    /// </summary>
    private static ValueList<string>? Packaged(string file, IReadOnlyDictionary<string, string> env, string? cwd)
    {
        if (!Path.GetExtension(file).Equals(".cmd", StringComparison.OrdinalIgnoreCase)) return null;
        var folder = Path.GetDirectoryName(file)!;
        var name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
        foreach (var package in Packages)
        {
            var home = Path.GetFullPath(Path.Combine(folder, "node_modules", package));
            var about = Path.Combine(home, "package.json");
            if (!File.Exists(about) || Json.TryParse(File.ReadAllBytes(about)) is not { } json || Json.AsText(json.At("name")) != package ||
                Json.AsText(json.At("bin").At(name)) is not { } entry) continue;
            var script = Path.GetFullPath(Path.Combine(home, entry));
            if (!Paths.Inside(script, home) || !File.Exists(script)) continue;
            var ending = Path.GetExtension(script).ToLowerInvariant();
            if (ending == ".exe") return [script];
            if (ending is not (".js" or ".mjs" or ".cjs")) continue;
            var beside = Path.Combine(folder, "node.exe");
            var node = File.Exists(beside) ? beside : Locate("node", env, cwd);
            if (node is null || !IsProgram(node)) throw LaunchError.ProgramNotFound("node");
            return HandsOn(node) ? throw LaunchError.UnsafeCommand("node", shell: true) : [node, script];
        }
        return null;
    }
}

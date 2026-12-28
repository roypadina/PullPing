using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>`{name}` placeholders in prompts, working directories and custom launch lines.</summary>
internal static partial class PromptTemplate
{
    /// <summary>One pass, so an inserted value is never expanded again; unknown tokens (and a stray `{}`) stay as typed.</summary>
    internal static string Render(string template, IReadOnlyDictionary<string, string> values) =>
        Token().Replace(template, m => values.GetValueOrDefault(m.Groups[1].Value) ?? m.Value);

    /// <summary>
    /// Text written by others on GitHub: C0/C1 control characters (newlines too) become spaces, invisible ones go
    /// (`Text.IsInvisible`), trimmed, at most `max` characters. One of them can carry thousands of accents, and a command line on Windows is short:
    /// so also at most 8 `char`s for each, which no ordinary text needs.
    /// </summary>
    internal static string Clean(string text, int max)
    {
        var kept = new StringBuilder(text.Length);
        foreach (var c in text.EnumerateRunes())
            if (!Text.IsInvisible(c)) kept.Append(c.Value is < 0x20 or (>= 0x7F and <= 0x9F) ? new Rune(' ') : c);
        var cut = Text.Prefix(Text.TrimSpaces(kept.ToString()), max);
        var most = (int)Math.Min(max * 8L, int.MaxValue);
        return cut.Length <= most ? cut : cut[..(char.IsHighSurrogate(cut[most - 1]) ? most - 1 : most)];
    }

    // Swift matches whole characters: a brace with a combining mark on it is no brace.
    [GeneratedRegex(@"\{([a-z_]+)\}(?!\p{M})", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}

/// <summary>
/// What starts one agent session. Different from the Mac, which writes a shell script: here it is a program with its arguments, a folder and an
/// environment rule, saved as `runs\&lt;id&gt;.json` (`ToJson`). The terminal gets one line, `pullping.exe agent-run &lt;id&gt;`; `agent-run` claims the id
/// (once), reads this file, adds the prompt file's text as the last argument, and starts the program in that console. Nothing here ever
/// passes through a shell.
/// </summary>
/// <param name="Cwd">Where the agent runs.</param>
/// <param name="Title">The window's title, cleaned.</param>
/// <param name="PromptText">What `PromptPath` will hold; "" without a prompt.</param>
/// <param name="PromptPath">`runs\&lt;id&gt;.prompt.md`; "" = no prompt argument (Resume Without Prompt).</param>
/// <param name="Command">The agent's program and the user's own arguments (`Automation.AgentCommand` split by Windows' rules, else the agent's name); found and checked by `AgentProgram`.</param>
/// <param name="Arguments">What PullPing adds after `Command`: `--session-id X`, `--resume X`, `resume X`. Not the prompt.</param>
/// <param name="Launcher">Console, WindowsTerminal or Custom.</param>
/// <param name="CustomLine">Custom: the user's line, split into arguments first, then every placeholder filled in per argument.</param>
internal sealed record LaunchPlan(string RunID, string Cwd, string Title, string PromptText, string PromptPath, ValueList<string> Command, ValueList<string> Arguments, Launcher Launcher,
    ValueList<string> CustomLine)
{
    /// <summary>Where `{repo_dir}` and the other folder placeholders point, and why (`Source`); null when no template uses one.</summary>
    internal RepoLocation? Repo { get; init; }
    /// <summary>Open &amp; Show or Open Without Showing.</summary>
    internal OpenFocus Focus { get; init; } = OpenFocus.Show;
    /// <summary>Variables whose name starts with one of these are not given to the agent (`LaunchPlanner.LaunchEnvironment`).</summary>
    internal ValueList<string> DropVariables { get; init; } = LaunchPlanner.AgentVariables;

    /// <summary>For people and `--dry-run`: the command line as it will be, with `&lt;prompt&gt;` for the prompt.</summary>
    internal string LaunchLine => CommandLine.Join([.. Command, .. Arguments, .. PromptPath.Length > 0 ? new[] { "<prompt>" } : []]);

    /// <summary>
    /// The whole argument list, the prompt last. Line ends at its end go, as in the Mac's `"$(&lt; file)"`; a zero would end the line for Windows.
    /// </summary>
    internal ValueList<string> Line(string prompt) => [.. Command, .. Arguments, .. PromptPath.Length > 0 ? [prompt.Replace("\0", "", StringComparison.Ordinal).TrimEnd('\n')] : Array.Empty<string>()];

    /// <summary>Throws `LaunchError.TooLong`. Measured after quoting: quotes and backslashes in a prompt make it longer.</summary>
    internal void Measure(string prompt)
    {
        var length = CommandLine.Join(Line(prompt)).Length;
        if (length > LaunchPlanner.MaxLine) throw LaunchError.TooLong(length);
    }

    /// <summary>`runs\&lt;id&gt;.json`: what `agent-run` needs. The prompt is in its own file.</summary>
    internal JsonObject ToJson() => Json.Object(("runID", RunID), ("cwd", Cwd), ("title", Title), ("promptPath", PromptPath), ("command", Json.Array(Command)), ("arguments", Json.Array(Arguments)),
        ("launcher", Launcher.Raw()), ("customLine", Json.Array(CustomLine)), ("focus", Focus.Raw()), ("dropVariables", Json.Array(DropVariables)));

    /// <summary>`PromptText` and `Repo` are not in the file.</summary>
    internal static LaunchPlan FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Need("runID", Json.Text), o.Need("cwd", Json.Text), o.Need("title", Json.Text), "", o.Need("promptPath", Json.Text), o.Need("command", Json.Texts), o.Need("arguments", Json.Texts),
            o.Need("launcher", Json.Word<Launcher>), o.Need("customLine", Json.Texts)) { Focus = o.Need("focus", Json.Word<OpenFocus>), DropVariables = o.Need("dropVariables", Json.Texts) };
    }
}

/// <summary>What the app and the command line call to open a terminal. Windows' own is in the launch package; tests write down the plans.</summary>
internal interface ILauncher
{
    /// <summary>Whether this terminal can be used here.</summary>
    bool IsInstalled(Launcher launcher);
    /// <summary>
    /// Writes the prompt and run files and opens the window. `Error` null = the window opened (not: the agent runs). `Note` is added to the run's detail.
    /// Call it only after `AutomationStore.Admit` said Go, or for a `Delivery.Action.Resume` that was saved.
    /// </summary>
    Task<(string? Error, string Note)> Launch(LaunchPlan plan);
}

/// <summary>Why a run cannot be planned or started. Two are equal when kind and detail are.</summary>
internal sealed class LaunchError : Exception, IEquatable<LaunchError>
{
    internal enum Kinds { BadWorkingDirectory, BadSessionID, EmptyCustomCommand, BadRepository, NoLinkedSession, SessionFolderGone, NotInstalled, SessionGone, ProgramNotFound, UnsafeCommand, UnsafeFolder, TooLong }

    internal Kinds Kind { get; }
    internal string Detail { get; }

    private LaunchError(Kinds kind, string detail, string message) : base(message) => (Kind, Detail) = (kind, detail);

    internal static LaunchError BadWorkingDirectory(string path) => new(Kinds.BadWorkingDirectory, path, $"Working directory is not an existing folder: {path}");
    internal static LaunchError BadSessionID() => new(Kinds.BadSessionID, "", "Session id may only contain letters, digits, '.', '_' and '-' (at most 128)");
    internal static LaunchError EmptyCustomCommand() => new(Kinds.EmptyCustomCommand, "", "The custom command is empty");
    internal static LaunchError BadRepository(string repo) => new(Kinds.BadRepository, repo, $"Unexpected repository name: {repo}");
    internal static LaunchError NoLinkedSession() => new(Kinds.NoLinkedSession, "", "No linked session on this pull request");
    internal static LaunchError SessionFolderGone(string path) => new(Kinds.SessionFolderGone, path, $"The session's folder is gone: {path}");
    internal static LaunchError SessionGone(string id) => new(Kinds.SessionGone, id, $"The session's transcript is gone: {id}");
    internal static LaunchError NotInstalled(string app) => new(Kinds.NotInstalled, app, $"{app} is not installed; choose another app under Open in (--launcher)");
    // Windows only.
    internal static LaunchError ProgramNotFound(string program) => new(Kinds.ProgramNotFound, program, $"{program} was not found in PATH");
    /// <summary>A `.cmd`, `.bat` or `.ps1` hands its arguments to a shell, and the prompt holds text from GitHub. The same for a shell itself, and for `wt` and `ssh`.</summary>
    internal static LaunchError UnsafeCommand(string program, bool shell = false) => new(Kinds.UnsafeCommand, program, $"{program} {(shell ? "hands its arguments to a shell" : "is a script")}: it can't take the prompt safely. Use the program itself (.exe) as the command");
    /// <summary>`{cwd}` in the user's own line, where a shell reads it: a folder can be named after a branch, and so by anybody.</summary>
    internal static LaunchError UnsafeFolder(string path) => new(Kinds.UnsafeFolder, path, $"The folder's name can't go into this command line: {path}. A shell would read a part of it as a command. Take {{cwd}} out of the custom command, or open it with another terminal");
    internal static LaunchError TooLong(int length) => new(Kinds.TooLong, $"{length}", $"The command line would have {length} characters; Windows takes {LaunchPlanner.MaxLine}. Shorten the prompt");

    public bool Equals(LaunchError? other) => other is not null && Kind == other.Kind && Detail == other.Detail;
    public override bool Equals(object? obj) => Equals(obj as LaunchError);
    public override int GetHashCode() => HashCode.Combine(Kind, Detail);
}

/// <summary>Handle with Another Session: a new session takes over from one that could not be reached.</summary>
/// <param name="Note">Takes the `{resume_note}` place (`AutomationFile.TakeOverNote`).</param>
/// <param name="Values">`lost_session_name`, `lost_session_id`, `lost_agent`, `lost_session_dir`, `lost_reason`, `lost_transcript`.</param>
internal sealed record TakeOver(string Note, ValueMap<string, string> Values);

/// <summary>What to write and run for one automation run. Pure but for the working-directory check. Prompt text never enters a shell line.</summary>
internal static partial class LaunchPlanner
{
    /// <summary>The whole command line after quoting, the prompt included. Windows' own limit is a little higher.</summary>
    internal const int MaxLine = 32_000;

    /// <summary>`SESSIONHOPPER_` / `AGENTCTL_`: session-switching tools that wrap claude and export their own session ids.</summary>
    internal static readonly ValueList<string> AgentVariables = ["CLAUDE", "SESSIONHOPPER_", "CODEX_", "AGENTCTL_"];

    /// <summary>Claude: a UUID; Codex: a UUID or a thread name.</summary>
    internal static bool IsValidSessionID(string id) => SessionForm().IsMatch(id);

    internal static bool IsValidRepo(string repo) => RepoForm().IsMatch(repo);

    /// <summary>
    /// The launched agent's environment: `env` minus the agent-session variables it inherits when opened from an agent's
    /// terminal (a session id, a child-session flag, a messaging token), so a launched agent starts as a fresh session. Windows' names have no case.
    /// </summary>
    internal static Dictionary<string, string> LaunchEnvironment(IReadOnlyDictionary<string, string> env, IReadOnlyList<string>? drop = null) =>
        env.Where(x => !(drop ?? AgentVariables).Any(prefix => x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The id to start a new Claude session with (`--session-id`), so its pull request can link it; null for Codex (no way to
    /// choose one) and for a resume.
    /// </summary>
    internal static string? NewSessionID(Automation a) => a.Agent == AgentKind.Claude && string.IsNullOrEmpty(a.SessionID) ? Guid.NewGuid().Lower() : null;

    /// <summary>Everything `Plan` can be told beside the item. The defaults are Swift's.</summary>
    internal sealed record Options
    {
        /// <summary>A UUID: a new Claude session starts with this id; ignored for Codex and resumes.</summary>
        internal string? NewSessionID { get; init; }
        /// <summary>`Folders`, `Index`, `Hints`: `RepoLocator.Locate`, only when a template uses one of its placeholders (null `Index`: scanned here).</summary>
        internal RepoFolders Folders { get; init; } = new();
        internal RepoIndex? Index { get; init; }
        internal ValueList<string> Hints { get; init; } = [];
        /// <summary>`ILauncher.IsInstalled`; null = all are.</summary>
        internal Func<Launcher, bool>? Installed { get; init; }
        /// <summary>Where it opens (app, custom line); null = the automation's own `Launcher` / `CustomCommand`.</summary>
        internal LaunchTarget? Target { get; init; }
        /// <summary>false (Resume Without Prompt): no prompt file and no prompt argument.</summary>
        internal bool Prompt { get; init; } = true;
        /// <summary>
        /// `Scenario` and `Task` (null = its built-in text) fill `{task}` first, with `ResumeNote` (null = `ScenarioText.ResumeNote`, only on a
        /// resume) in `{resume_note}` and `SessionLife` (null = `ScenarioText.SessionLife`) in `{session_life_note}`, then the values fill everything in one pass.
        /// </summary>
        internal Scenario Scenario { get; init; } = Scenario.General;
        internal string? Task { get; init; }
        internal string? ResumeNote { get; init; }
        internal string? SessionLife { get; init; }
        /// <summary>Its note is the resume note, first in the prompt when nothing places it.</summary>
        internal TakeOver? TakeOver { get; init; }
        /// <summary>A custom command opens as its line says.</summary>
        internal OpenFocus Focus { get; init; } = OpenFocus.Show;
        /// <summary>Started with a click, so somebody waits (`ScenarioText.StartedByHand`).</summary>
        internal bool ByHand { get; init; }
        /// <summary>The user's environment (`AgentRun.UserEnvironment()`), for `AgentProgram.Find`; null = the program is not looked up (tests, `--dry-run` off Windows).</summary>
        internal IReadOnlyDictionary<string, string>? Env { get; init; }
    }

    /// <summary>`e` null = a manual run (Run menu, Try). `home` expands a leading `~`. Throws `LaunchError`.</summary>
    internal static LaunchPlan Plan(Automation a, TrackedPR pr, PREvent? e, string account, string runID, string runsDir, string home, Options? options = null)
    {
        var o = options ?? new();
        var (launcher, customCommand) = (o.Target?.Launcher ?? a.Launcher, o.Target?.CustomCommand ?? a.CustomCommand);
        if (!IsValidRepo(pr.Repo)) throw LaunchError.BadRepository(pr.Repo);
        if (o.Installed?.Invoke(launcher) == false) throw LaunchError.NotInstalled(launcher.Title);
        var session = string.IsNullOrEmpty(a.SessionID) ? null : a.SessionID;
        if (session is not null && !IsValidSessionID(session)) throw LaunchError.BadSessionID();
        var newSession = session is null && a.Agent == AgentKind.Claude ? o.NewSessionID : null;
        if (newSession is not null && !Guid.TryParseExact(newSession, "D", out _)) throw LaunchError.BadSessionID();
        var parts = pr.Repo.Split('/');
        var note = o.TakeOver?.Note ?? (session is null ? "" : o.ResumeNote ?? ScenarioText.ResumeNote);
        var life = o.SessionLife ?? ScenarioText.SessionLife;
        // An edited note stays as it is.
        var notes = new Dictionary<string, string>
        {
            ["resume_note"] = note,
            ["session_life_note"] = o.ByHand && life == ScenarioText.SessionLife ? ScenarioText.StartedByHand + " " + life : life,
        };
        var values = new Dictionary<string, string>(notes)
        {
            ["pr_url"] = pr.Url.Text, ["pr_number"] = Number(pr.Number), ["repo"] = pr.Repo, ["repo_owner"] = parts[0], ["repo_name"] = parts[1],
            ["is_issue"] = pr.IsIssue ? "true" : "false", ["item"] = pr.Noun, ["head_sha"] = pr.HeadOID,
            ["event"] = e?.Kind.Raw() ?? "manual", ["event_label"] = e?.Kind.Label ?? "Manual run",
            ["account"] = account, ["session_id"] = session ?? "", ["automation"] = a.Name,
            ["title"] = PromptTemplate.Clean(pr.Title, 200), ["author"] = PromptTemplate.Clean(pr.AuthorLogin, 64),
            ["actor"] = PromptTemplate.Clean(e?.Actor ?? account, 64), ["summary"] = PromptTemplate.Clean(e?.Summary ?? "", 120),
            ["branch"] = !pr.IsPullRequest ? "" : PromptTemplate.Clean(pr.HeadRef ?? "", 255),
            ["scenario"] = o.Scenario.Raw(), ["scenario_label"] = o.Scenario.Label,
            ["event_url"] = EventURL(e, pr), ["reviewed_sha"] = ReviewedSha(pr),
        };
        foreach (var key in LostKeys) values[key] = PromptTemplate.Clean(o.TakeOver?.Values.Find(key) ?? "", 1024);
        // Config into config first: GitHub values below are inserted once and never expanded again.
        var taskText = o.Task ?? o.Scenario.BuiltIn;
        var template = PromptTemplate.Render(a.Prompt, new Dictionary<string, string>(notes) { ["task"] = PromptTemplate.Render(taskText, notes) });
        if (o.TakeOver is not null && !Has(a.Prompt, "resume_note") && !(Has(a.Prompt, "task") && Has(taskText, "resume_note"))) template = note + "\n\n" + template;
        RepoLocation? location = null;
        if (FolderKeys.Any(x => Has(a.WorkingDirectory, x) || Has(template, x)))
        {
            location = RepoLocator.Locate(pr.Repo, pr.IsPullRequest ? pr.HeadRef : null, o.Hints, o.Folders, o.Index ?? RepoIndex.Scan(o.Folders.Roots, home, DateTimeOffset.UtcNow), home);
            foreach (var (key, value) in FolderKeys.Zip([location.RepoDir, location.RepoRoot, location.MainDir, location.WorktreeDir])) values[key] = value;
        }
        // GitHub text never picks the folder the agent runs in.
        var cwd = DirectoryOf(PromptTemplate.Render(a.WorkingDirectory, values.Where(x => !PromptOnly.Contains(x.Key)).ToDictionary()), home);
        values["cwd"] = cwd;
        var title = PromptTemplate.Clean($"PullPing: {pr.Ref.InWords}", 200);
        var promptPath = o.Prompt ? Path.Combine(runsDir, runID + ".prompt.md") : "";
        var (command, arguments) = AgentCommand(a, session, newSession);
        if (o.Env is { } env) command = AgentProgram.Find(command, env, cwd);
        var promptText = o.Prompt ? PromptTemplate.Render(template, values) : "";
        // The prompt is the agent's positional argument: starting with "-" it would be an option (`{summary}` = "--settings=…"),
        // and a bare placeholder could be a subcommand (`logout`). A leading line break makes it plain text for claude and codex alike.
        if (o.Prompt && (promptText.StartsWith('-') || template.StartsWith('{'))) promptText = "\n" + promptText;
        ValueList<string> line = [];
        if (launcher == Launcher.Custom)
        {
            var custom = Text.Trim(customCommand);
            if (custom.Length == 0) throw LaunchError.EmptyCustomCommand();
            var script = AgentRun.Line(runID);
            var filled = new Dictionary<string, string>
            {
                ["script"] = CommandLine.Join(script), ["cwd"] = cwd, ["title"] = title, ["prompt_file"] = promptPath, ["agent_command"] = CommandLine.Join([.. command, .. arguments]),
            };
            // `{script}` by itself is a program and its two arguments: terminals take what to run as arguments of its own (`-e {script}`).
            var words = CommandLine.Split(custom);
            // These read their arguments once more. Only what is filled in is escaped: a `;` that the user typed is meant.
            // A shell can stand inside a word: `conhost.exe "cmd.exe /k …"`.
            if (words.SelectMany(x => x.Split(' ').Append(x)).Any(AgentProgram.IsShell) && words.Any(x => Has(x, "cwd")) && !cwd.All(c => char.IsLetterOrDigit(c) || " \\/:._-".Contains(c))) throw LaunchError.UnsafeFolder(cwd);
            if (words.Any(AgentProgram.IsWindowsTerminal))
                (script, filled) = (script.Select(TerminalLauncher.Escaped).ToValueList(), filled.ToDictionary(x => x.Key, x => TerminalLauncher.Escaped(x.Value)));
            line = words.SelectMany(x => x == "{script}" ? script : [PromptTemplate.Render(x, filled)]).ToValueList();
        }
        var plan = new LaunchPlan(runID, cwd, title, promptText, promptPath, command, arguments, launcher, line)
        { Repo = location, Focus = OpenFocus.Supported(launcher) ? o.Focus : OpenFocus.Show };
        plan.Measure(promptText);
        return plan;
    }

    private static readonly string[] FolderKeys = ["repo_dir", "repo_root", "main_dir", "worktree_dir"];
    private static readonly string[] LostKeys = ["lost_session_name", "lost_session_id", "lost_agent", "lost_session_dir", "lost_reason", "lost_transcript"];
    private static readonly HashSet<string> PromptOnly =
        ["title", "author", "actor", "summary", "branch", "scenario", "scenario_label", "resume_note", "session_life_note", "event_url", "reviewed_sha", .. LostKeys];

    private static bool Has(string template, string key) => template.Contains($"{{{key}}}", StringComparison.Ordinal);
    internal static string Number(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>`{reviewed_sha}`: the commit of my own review, "" when it is not a whole commit id.</summary>
    internal static string ReviewedSha(TrackedPR pr) => pr.MyReview?.CommitOID is { Length: 40 } sha && !sha.AsSpan().ContainsAnyExcept("0123456789abcdef") ? sha : "";

    /// <summary>`{event_url}`: the triggering comment's or review's URL when it is `https` on the pull request's own host, else the pull request's URL.</summary>
    internal static string EventURL(PREvent? e, TrackedPR pr) =>
        e?.Url is { Scheme: "https", Host: { } host } url && host == pr.Url.Host ? url.Text : pr.Url.Text;

    /// <summary>
    /// Interactive sessions: the user watches and steers. The command override replaces the leading word; no permission flags ever. `Command` is not looked up yet.
    /// (Swift's `agentCommand`.) An id that starts with `-` would be an option of the agent: `LaunchError.BadSessionID`.
    /// </summary>
    internal static (ValueList<string> Command, ValueList<string> Arguments) AgentCommand(Automation a, string? session, string? newSession)
    {
        if ((newSession ?? session)?.StartsWith('-') == true) throw LaunchError.BadSessionID();
        var own = Text.Trim(a.AgentCommand);
        return (own.Length == 0 ? [a.Agent.Raw()] : CommandLine.Split(own).ToValueList(),
            newSession is not null ? ["--session-id", newSession] : session is null ? [] : [a.Agent == AgentKind.Claude ? "--resume" : "resume", session]);
    }

    /// <summary>Trimmed, a leading `~` expanded.</summary>
    internal static string Expand(string raw, string home) => Paths.Expand(Text.TrimSpaces(raw), home);

    /// <summary>Absolute, existing, no `..` part, after `~` expansion; null when it is not. For a name from settings, never for GitHub text. On Windows with `\` only (`~/Code` has both).</summary>
    internal static string? FindDirectory(string raw, string home)
    {
        var path = Expand(raw, home);
        return Paths.IsAbsolute(path) && !Paths.Parts(path).Contains("..") && Directory.Exists(path)
            ? OperatingSystem.IsWindows() ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : path : null;
    }

    /// <summary>The same, or `LaunchError.BadWorkingDirectory`. (Swift's `directory(_:home:)`.)</summary>
    internal static string DirectoryOf(string raw, string home) => FindDirectory(raw, home) ?? throw LaunchError.BadWorkingDirectory(Expand(raw, home));

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SessionForm();
    [GeneratedRegex(@"\A[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoForm();
}

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PullPing;

internal static partial class AutomationCLI
{
    internal static string TargetsCommand(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, Func<Launcher, bool> installed)
    {
        var (values, flags, positional) = Parse(args,
            command is "add" or "edit" ? ValueSet.Create<string>(["name", "launcher", "custom-command", "reuse", "by"]) : ValueSet.Create<string>(["by"]),
            command == "add" ? ValueSet.Create<string>(["first", "json"]) : ValueSet.Create<string>(["json"]));
        string One() => positional.Count == 1 ? positional[0] : throw new Usage($"{command} takes one target id");
        static Failure Missing(string id) => new($"no target {id} (pullping targets list)");
        var by = PromptTemplate.Clean(values.GetValueOrDefault("by") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "", 64);

        switch (command)
        {
            case "list":
            {
                NoArguments(positional);
                var file = store.Load();
                if (flags.Contains("json")) return EncodeText(Json.Array(file.Targets.Select(x => x.ToJson())));
                return string.Join('\n', file.Targets.Select((t, i) => $"{Pad(t.Id, 12)}  {t.Name}  {t.Summary}" +
                    (i == 0 ? "  default" : "") + (t.Source == "cli" ? "  cli" : "")));
            }
            case "add" or "edit":
            {
                var id = One();
                var adding = command == "add";
                if (adding)
                {
                    if (!LaunchTarget.IsValidID(id) || id == "default")
                        throw new Usage($"a target id is a-z, 0-9 and -, at most 32 characters, not default: {id}");
                    if (!values.ContainsKey("launcher")) throw new Usage("--launcher is required (pullping launchers)");
                }
                else if (values.Count == 0) throw new Usage("edit needs an option to change");

                var (target, isDefault) = store.Mutate(file =>
                {
                    var index = file.Targets.FindIndex(x => x.Id == id);
                    LaunchTarget t;
                    if (adding)
                    {
                        if (index >= 0) throw new Usage($"there is already a target {id}");
                        if (file.Targets.Count >= LaunchTarget.MaxCount)
                            throw new Usage($"at most {LaunchTarget.MaxCount} targets; remove one first (pullping targets rm <id>)");
                        t = new(id, "", Launcher.Default);
                    }
                    else t = index >= 0 ? file.Targets[index] : throw Missing(id);

                    if (values.TryGetValue("launcher", out var raw))
                    {
                        var launcher = Choice<Launcher>(raw, "--launcher");
                        if (!installed(launcher)) throw new Usage($"--launcher {raw}: {launcher.Title} is not installed (see pullping launchers)");
                        t = t with { Launcher = launcher };
                    }
                    if (values.TryGetValue("custom-command", out var custom))
                    {
                        if (t.Launcher != Launcher.Custom) throw new Usage("--custom-command is for --launcher custom");
                        t = t with { CustomCommand = custom };
                    }
                    if (t.Launcher != Launcher.Custom) t = t with { CustomCommand = "" };
                    else if (Text.IsBlank(t.CustomCommand)) throw new Usage("--launcher custom needs --custom-command");
                    // Older scripts still pass this option.
                    if (values.TryGetValue("reuse", out var reuse) && reuse is not ("on" or "off")) throw new Usage("--reuse must be on or off");
                    var name = values.TryGetValue("name", out var given) ? PromptTemplate.Clean(given, 40) : t.Name;
                    t = t with { Name = name.Length == 0 ? t.Launcher.Title : name, Source = "cli", By = by };
                    file.Targets = index >= 0 ? file.Targets.SetItem(index, t)
                        : flags.Contains("first") ? file.Targets.Insert(0, t) : file.Targets.Add(t);
                    return (t, file.Targets[0].Id == id);
                });
                if (flags.Contains("json")) return EncodeText(target.ToJson());
                return $"{(adding ? "Added" : "Updated")} target {target.Id}: {target.Name} · {target.Summary}{(isDefault ? " (default)" : "")}.";
            }
            case "default":
            {
                var id = One();
                var target = store.Mutate(file =>
                {
                    var i = file.Targets.FindIndex(x => x.Id == id);
                    if (i < 0) throw Missing(id);
                    file.Targets = file.Targets.SetItem(i, file.Targets[i] with { Source = "cli", By = by });
                    file.MakeDefault(id);
                    return file.Targets[0];
                });
                return $"{target.Name} is the default: notification buttons, pullping session resume and rules without --target open there.";
            }
            case "rm":
            {
                var id = One();
                var (moved, fallback) = store.Mutate(file =>
                {
                    if (!file.Targets.Any(x => x.Id == id)) throw Missing(id);
                    if (file.Targets.Count <= 1) throw new Failure($"{id} is the only target; add another first");
                    var moved = file.RemoveTarget(id);
                    return (moved, file.DefaultTarget.Name);
                });
                return $"Removed target {id}" + (moved == 0 ? "." : $"; {moved} {(moved == 1 ? "rule uses" : "rules use")} the default ({fallback}) now.");
            }
            case "--help" or "help":
                throw new HelpRequested();
            default:
                throw new Usage($"unknown targets command {command}");
        }
    }

    private sealed record PromptEntry(string Key, string Label, string BuiltIn)
    {
        internal string In(AutomationFile file) => file.CustomPrompt(Key) ?? BuiltIn;
        internal JsonObject ToJson(AutomationFile file)
        {
            var text = In(file);
            return Json.Object(("scenario", Key), ("label", Label), ("custom", !Text.Same(text, BuiltIn)), ("text", text), ("builtIn", BuiltIn));
        }
    }

    // Swift pads these columns in UTF-16 units, truncating any label that is wider.
    private static string Pad(string text, int length) => text.Length > length ? text[..length] : text.PadRight(length);

    // CRLF is one character in Swift, so it is not a separator in split(separator: "\n").
    private static string[] SplitLf(string text) => Regex.Split(text, @"(?<!\r)\n", RegexOptions.CultureInvariant);

    internal static string PromptsCommand(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env)
    {
        var (values, flags, positional) = Parse(args, command == "set" ? ValueSet.Create<string>(["text", "file"]) : ValueSet<string>.Empty,
            ValueSet.Create<string>(["json"]));
        var entries = RawValue.All<Scenario>().Select(s => new PromptEntry(s.Raw(), s.Label, s.BuiltIn))
            .Concat(AutomationFile.PromptNotes.Select(n => new PromptEntry(n.Key, n.Label, n.BuiltIn))).ToValueList();
        PromptEntry One()
        {
            if (positional.Count != 1) throw new Usage($"{command} takes one scenario (pullping prompts list)");
            return entries.FirstOrDefault(x => x.Key == positional[0]) ?? throw new Usage($"unknown scenario {positional[0]} (pullping prompts list)");
        }

        switch (command)
        {
            case "list":
            {
                NoArguments(positional);
                var file = store.Load();
                if (flags.Contains("json")) return JsonText(Json.Array(entries.Select(e => e.ToJson(file))));
                return string.Join('\n', entries.Select(e =>
                {
                    var text = e.In(file);
                    var first = SplitLf(text).FirstOrDefault(line => line.Length > 0) ?? "";
                    return Pad(e.Key, 18) + Pad(e.Label, 26) + Pad(Text.Same(text, e.BuiltIn) ? "built-in" : "custom", 10) +
                        (Text.Count(first) > 60 ? Text.Prefix(first, 59) + "…" : first);
                }));
            }
            case "show":
            {
                var entry = One();
                var file = store.Load();
                if (flags.Contains("json")) return JsonText(entry.ToJson(file));
                var text = entry.In(file);
                var custom = !Text.Same(text, entry.BuiltIn);
                return $"{entry.Key} — {entry.Label} ({(custom ? "custom" : "built-in")})\n{text}" + (custom ? $"\n\nBuilt-in:\n{entry.BuiltIn}" : "");
            }
            case "set":
            {
                var entry = One();
                var text = values.GetValueOrDefault("text");
                var path = values.GetValueOrDefault("file");
                if ((text is null) == (path is null)) throw new Usage("set needs --text <text> or --file <path | ->");
                text ??= Contents(path!, "--file", env);
                if (Text.IsBlank(text)) throw new Usage($"the text is empty; pullping prompts reset {entry.Key} goes back to the built-in");
                var length = Text.Count(text);
                if (length > ScenarioText.MaxTaskLength) throw new Usage($"a task text has at most {ScenarioText.MaxTaskLength} characters (this one {length})");
                var file = store.Mutate(file =>
                {
                    file.ScenarioPrompts = file.ScenarioPrompts.SetItem(entry.Key, text);
                    return file;
                });
                return flags.Contains("json") ? JsonText(entry.ToJson(file)) : $"Set the {entry.Label} prompt.";
            }
            case "reset":
            {
                var entry = One();
                var had = store.Mutate(file =>
                {
                    var had = file.ScenarioPrompts.ContainsKey(entry.Key);
                    file.ScenarioPrompts = file.ScenarioPrompts.Remove(entry.Key);
                    return had;
                });
                return had ? $"Reset the {entry.Label} prompt to the built-in." : $"The {entry.Label} prompt is already the built-in.";
            }
            case "--help" or "help":
                throw new HelpRequested();
            default:
                throw new Usage($"unknown prompts command {command}");
        }
    }

    internal static string SetupCommand(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, Func<Launcher, bool> installed, string version)
    {
        var (_, flags, positional) = Parse(args, ValueSet<string>.Empty,
            command is "install" or "uninstall" ? ValueSet.Create<string>(["claude", "print"]) : ValueSet.Create<string>(["json"]));
        NoArguments(positional);
        switch (command)
        {
            case "install" or "uninstall":
            {
                var install = command == "install";
                if (!flags.Contains("claude")) throw new Usage($"setup {command} needs --claude (the only agent with a plugin)");
                var folder = AgentSetup.BundledPlugin();
                if (folder is null && install) throw new Failure("no plugin inside this build: run the pullping.exe from an installed or packaged PullPing");
                if (flags.Contains("print")) return AgentSetup.PluginCommands(install, folder ?? "");
                var ran = AgentSetup.ChangePlugin(install, folder ?? "", AgentSetup.RealClaude(env));
                if (!install) return ran.Count == 0 ? "The plugin is not installed." : "Removed the PullPing plugin from Claude Code.";
                return "Installed the PullPing plugin in Claude Code. New sessions connect by themselves, open ones usually within a minute; restart one that does not.";
            }
            case "guide": return AgentSetup.Guide;
            case "prompt": return AgentSetup.Prompt;
            case "status":
            {
                var file = store.Load();
                var clones = RepoIndex.Scan(file.RepoFolders.Roots, Paths.Home(env), DateTimeOffset.UtcNow).Entries.Count;
                var handler = file.Handler;
                var rules = file.Automations.Where(x => !x.IsHook).ToValueList();
                var automatic = rules.Where(x => x.Enabled && x.Mode == RunMode.Auto).ToValueList();
                var custom = RawValue.All<Scenario>().Where(s => !Text.Same(file.TaskText(s), s.BuiltIn)).Select(s => s.Raw()).ToList();
                if (!Text.Same(file.ResumeNote, ScenarioText.ResumeNote)) custom.Add(AutomationFile.ResumeKey);
                var agents = AgentSetup.LiveAgents(env);
                var prompt = Text.Same(handler.Prompt, Automation.DefaultHandlerPrompt) ? "default" : handler.Prompt.Contains("{task}", StringComparison.Ordinal) ? "custom" : "custom, no {task}";
                if (flags.Contains("json"))
                {
                    var (sessions, versions, older) = AgentSetup.PluginState(agents, version);
                    return JsonText(Json.Object(
                        ("version", version), ("automations", file.Enabled), ("findSessions", file.FindSessions), ("targets", Json.Array(file.Targets.Select(t => t.ToJson()))),
                        ("handler", Json.Object(("enabled", handler.Enabled), ("agent", handler.Agent.Raw()), ("command", handler.AgentCommand), ("cwd", handler.WorkingDirectory),
                            ("kinds", Json.Array(handler.Kinds.Count == 0 ? ["all"] : KindNames(handler))), ("prompt", prompt))),
                        ("launchers", Json.Array(LauncherText.Here.Where(installed).Select(l => l.Raw()))),
                        ("folders", Json.Object(("roots", Json.Array(file.RepoFolders.Roots)), ("fallback", file.RepoFolders.Fallback), ("clones", clones))),
                        ("customPrompts", Json.Array(custom)), ("rules", rules.Count), ("hooks", file.Automations.Count - rules.Count),
                        ("plugin", Json.Object(("sessions", sessions), ("versions", Json.Array(versions)), ("olderThanApp", older))),
                        ("automaticRules", Json.Array(automatic.Select(r => Json.Object(("id", ShortID(r)), ("name", r.Name))))), ("linkedSessions", file.Sessions.Count),
                        ("background", Json.Object(("enabled", file.Background.Enabled), ("dailyCap", file.Background.DailyCap),
                            ("rules", Json.Array(rules.Select(r => r.Background?.Raw()).OfType<string>()))))));
                }
                return string.Join('\n',
                    $"PullPing {(version.Length == 0 ? "(development build)" : version)} · Run Automations {(file.Enabled ? "on" : "off")}",
                    $"Handle with Agent: {(handler.Enabled ? "on" : "off")} · {AgentWord(handler)} · {handler.WorkingDirectory} · prompt {prompt}",
                    "Open With: " + string.Join("; ", file.Targets.Select((t, i) => $"{t.Name}{(i == 0 ? " (default)" : "")} · {t.Summary}")),
                    $"Repository folders: {string.Join(", ", file.RepoFolders.Roots)} ({clones} clones) · fallback {file.RepoFolders.Fallback}",
                    $"Look for earlier sessions: {(file.FindSessions ? "on" : "off")} · custom prompts: {(custom.Count == 0 ? "none" : string.Join(", ", custom))}",
                    $"Rules: {rules.Count} ({automatic.Count} automatic) · hooks: {file.Automations.Count - rules.Count} · linked sessions: {file.Sessions.Count}",
                    $"Background runs: {(file.Background.Enabled ? "on" : "off")} · at most {file.Background.DailyCap} a day · {rules.Count(r => r.Background is not null)} background rules",
                    AgentSetup.PluginLine(agents, version));
            }
            case "--help" or "help":
                throw new HelpRequested();
            default:
                throw new Usage($"unknown setup command {command}");
        }
    }

    /// <summary>`handler …` but for `run`.</summary>
    internal static string HandlerCommand(string command, IReadOnlyList<string> args, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now, Func<Launcher, bool> installed)
    {
        ValueSet<string> options = command switch
        {
            "set" => ["on", "applies-to", "agent", "command", "launcher", "custom-command", "cwd", "prompt", "prompt-file", "find-sessions", "by", .. Limits.OfHandler.Select(l => l.Option)],
            "on" or "off" => ["by"],
            _ => [],
        };
        var (values, flags, positional) = Parse(args, options, ValueSet.Create<string>(["json"]));
        NoArguments(positional);
        Automation saved;
        bool find;
        switch (command)
        {
            case "show":
                var file = store.Load();
                (saved, find) = (file.Handler, file.FindSessions);
                break;
            case "set" or "on" or "off":
                ReadPromptFile(values, env);
                if (command == "set" && values.Count == 0) throw new Usage("set needs an option to change");
                bool? findSessions = null;
                if (values.Remove("find-sessions", out var raw))
                    findSessions = raw switch { "on" => true, "off" => false, _ => throw new Usage("--find-sessions must be on or off") };
                ValueSet<string> toggle = command == "set" ? [] : [command == "on" ? "enable" : "disable"];
                (saved, find) = store.Mutate(file =>
                {
                    var h = file.Handler;
                    // A standalone --find-sessions change keeps the handler's provenance.
                    if (values.Count > 0 || toggle.Count > 0)
                    {
                        Apply(values, toggle, ref h, hook: false, env, now, installed);
                        SelectTarget(values, ref h, file, handler: true);
                    }
                    file.Handler = h;
                    if (findSessions is { } choice) file.FindSessions = choice;
                    return (h, file.FindSessions);
                });
                break;
            case "--help" or "help":
                throw new HelpRequested();
            default:
                throw new Usage($"unknown handler command {command}");
        }
        if (flags.Contains("json")) return EncodeText(saved.ToJson());
        return command == "show" ? Show(saved, [("find sessions", find ? "on" : "off")]) : HandlerLine(saved) + (find ? " · find sessions on" : "");
    }

    internal static string HandlerLine(Automation h) => $"{h.Name}: {(h.Enabled ? "on" : "off")} · {AgentWord(h)} in {h.Launcher.Title} · {h.WorkingDirectory}";
    internal static string ShortID(Automation a) => a.Id.Lower()[..8];
    internal static string AgentWord(Automation a) => a.AgentCommand.Length == 0 ? a.Agent.Raw() : a.AgentCommand;
    internal static string SessionWord(Automation a) => a.UsesLinkedSession ? "linked session" : a.SessionID is { } id ? $"resume {Text.Prefix(id, 4)}…" : "new session";

    /// <summary>
    /// A run's name in Recent Runs and Activity: a rule's name; for the handler "Handle with Agent (resume 1a2b… · Changes
    /// requested)", "(resume 1a2b…, no prompt)". The hand-off brake finds resumes by " (resume ".
    /// </summary>
    internal static string RunName(Automation a, Scenario? scenario, bool prompt = true) => a.Id != Automation.HandlerID ? a.Name
        : $"{a.Name} ({SessionWord(a)}{(!prompt ? ", no prompt" : scenario is { } one ? $" · {one.Label}" : "")})";
}

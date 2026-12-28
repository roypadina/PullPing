using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>Settings and account switches are stored directly. Item and repository requests are queued for the app.</summary>
internal static partial class AutomationCLI
{
    internal static string SettingsHelp { get; } = """
        Usage: pullping settings list|describe|get|set|reset|export|import|path

        Every setting of the app: its own (the Settings window) and the automations' (automations.*, handler.*, targets,
        prompts, background.*).
          list [--json]                 every setting: value, default, allowed values, what it does; * = not the default.
                                        --json: one object, key → value. ntfyTopic is shortened
          describe [<key>] [--json]     the same for one key; --json: key → {value, default, allowed, type, help}
          get <key> [--json]            one value (text prints bare without --json)
          set <key> <value> [--merge]   replace the value; --merge adds a JSON object's entries to an object setting
          set <key> --add <a,b> | --remove <a,b>
                                        change a list setting; --remove also takes entries out of an object setting
          reset <key> | --all --yes     back to the default, one setting or every one (rules and accounts stay)
          export [<file> | -]           the portable settings, the rules and which accounts are on, as one JSON file,
                                        written over an older one (- or no file: print it)
          import <file | -> [--dry-run] [--replace-rules]
                                        apply such a file, or a part of one you wrote
          path                          where settings are stored
          --by <text>                   set, reset, import: who writes, shown in Settings; default $CLAUDE_CODE_SESSION_ID

        Values are JSON; a value that isn't JSON is text, and a list setting also takes a,b,c.
          pullping settings set ignoreBots true
          pullping settings set updateKinds merged,closed
          pullping settings set updateKinds --add newCommits --remove closed
          pullping settings set updateKindsByRepo '{"octo-org/widgets":["merged"],"octo-org/*":[]}' --merge
          pullping settings set updateKindsByRepo --remove octo-org/widgets
          pullping settings set needStyles '{"mentioned":"alert"}' --merge
          pullping settings set pausedUntil 2026-12-11T18:00:00Z     (null resumes)
        A value the setting doesn't allow is refused with the allowed ones: exit 1, nothing changed.

        Updates: updateKinds is the checklist for every repository. A repository in updateKindsByRepo uses its own list
        instead, never both: owner/name wins over owner/*, which wins over updateKinds. comment and the review kinds are
        for repositories at level Everything (pullping repos watch --everything, everythingInMine), where every event of
        its checklist alerts: on your own items "New comments" (needStyles) tells you.

        Import checks the whole file first and then applies all of it or nothing. It prints each change as key: old → new, or
        "no changes"; --dry-run only prints. Unknown keys refuse the file. What the file leaves out stays as it is. Rules are
        matched by id: updated or added, and marked as written by the command line; rules that are not in the file stay
        unless --replace-rules. An account that is not signed in here is named, not added.
        An export never holds a token, a linked session, a hook or a run, and leaves out the ntfy topic, folders, terminals
        and commands; automatic rules are written as Ask. It prints what it left out.

        The running app reads a change at once. When you change something in the app at the same moment, both changes stay: the
        app saves only what it changed, entry by entry in lists and objects. The same entry changed on both sides takes
        the app's.

        """ + "\n" + Setting.NotHere;

    internal static string AccountsHelp => """
        Usage: pullping accounts list [--json] | enable <login> | disable <login>

        The GitHub accounts PullPing polls: login, name, sign-in kind and whether it is on. A disabled account is not polled
        and its items leave every list. Not here: tokens and sign-in (Settings → Accounts).
        """;

    internal static string PrHelp => Words.Pc("""
        Usage: pullping dismiss <ref> | undismiss <ref>
               pullping pr mute|unmute|read <ref> | pr snooze <ref> 15m|1h|3h|tomorrow

        What the menu of a pull request, issue or discussion does, for a tracked item: <ref> is a URL or owner/repo#number (a
        discussion only by its URL). The change is queued for the app: applied within 30 seconds, or at the next launch when PullPing is not running.

          dismiss    Out of Needs Me and the menu-bar number until something new happens on it by someone else.
          undismiss  Bring it back now.
        """);

    internal static string ReposHelp => """
        Usage: pullping repos watch <owner/name | owner/*> [--everything] | unwatch <owner/name | owner/*>
               pullping repos mute|unmute|exclude|include <owner/name>

          watch            Follow a repository you have no part in, or all of an owner's (settings watchedIssueRepos and
                           everythingRepos). Without --everything: what is new there, one alert each. --everything: every
                           event ticked in its Updates checklist alerts; bots stay quiet. Again on a watched one: sets its
                           level. What is followed: trackIssues, trackPullRequests, trackDiscussions (pullping settings).
          unwatch          Off the list, with its level.
          mute|unmute      Mute Repository: its items are muted, new ones too (queued for the app, like pullping pr).
          exclude|include  Leave a repository out of the watched ones (setting excludedIssueRepos).

        The repositories you own are watched already (watchOwnedIssues); all events there: pullping settings set
        everythingInMine true. A checklist for one repository: pullping settings set updateKindsByRepo … --merge.
        """;

    internal static CliResult SettingsCommand(string command, IReadOnlyList<string> args, Prefs prefs, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now,
        Func<Launcher, bool> installed)
    {
        var (values, flags, positional) = command switch
        {
            "set" => Parse(args, Opt("add", "remove", "by"), Opt("merge")),
            "reset" => Parse(args, Opt("by"), Opt("all", "yes")),
            "import" => Parse(args, Opt("by"), Opt("dry-run", "replace-rules")),
            _ => Parse(args, Opt(), Opt("json")),
        };
        var asJson = flags.Contains("json");
        var context = new SettingContext(env, now, PromptTemplate.Clean(values.GetValueOrDefault("by") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "", 64), installed);

        Setting NamedSetting()
        {
            if (positional.Count == 0) throw new Usage($"{command} needs a key (pullping settings list)");
            var key = positional[0];
            return Setting.ByKey.Find(key) ?? throw new Failure(UnknownSetting(key));
        }

        ConfigState Load(IEnumerable<Setting> settings) => prefs.Locked(() =>
        {
            var file = settings.Any(x => x.InFile) ? store.Load() : new();
            if (store.Failure is { } failure) throw new Failure(failure);
            return new ConfigState(prefs, file);
        });

        switch (command)
        {
            case "list":
            {
                NoArguments(positional);
                var state = Load(Setting.All);
                if (asJson) return Pretty(Json.Map(Setting.ByKey, s => Shown(s, state)));
                var sections = Setting.Catalog.Select(section => string.Join("\n", section.Settings.Select(s => Describe(s, state)).Prepend(section.Title)));
                return CliResult.Done(string.Join("\n\n", sections.Append(Setting.NotHere)));
            }
            case "describe":
            {
                if (positional.Count > 1) throw new Usage("describe takes one key");
                var settings = positional.Count == 0 ? Setting.All : [NamedSetting()];
                var state = Load(settings);
                if (!asJson) return CliResult.Done(string.Join("\n", settings.Select(s => Describe(s, state))));
                return Pretty(new JsonObject(settings.Select(s => KeyValuePair.Create<string, JsonNode?>(s.Key, new JsonObject
                {
                    ["value"] = Shown(s, state), ["default"] = s.DefaultValue, ["allowed"] = s.Type.AllowedJson, ["type"] = s.Type.Word, ["help"] = s.Help,
                }))));
            }
            case "get":
            {
                var setting = NamedSetting();
                if (positional.Count != 1) throw new Usage("get takes one key");
                var value = Shown(setting, Load([setting]));
                return CliResult.Done(!asJson && Json.AsText(value) is { } text ? text : ValueText(value));
            }
            case "set":
            {
                var setting = NamedSetting();
                var edits = values.ContainsKey("add") || values.ContainsKey("remove");
                if (positional.Count != (edits ? 1 : 2))
                    throw new Usage(edits ? "use a value, or --add and --remove, not both" : "set needs a key and a value");
                if (edits && flags.Contains("merge")) throw new Usage("--merge needs a value, not --add or --remove");
                var changes = Change(prefs, store, context, setting.InFile, (state, ctx) =>
                {
                    var value = edits ? Edited(setting, setting.Read(state), values.GetValueOrDefault("add"), values.GetValueOrDefault("remove"), ctx)
                        : flags.Contains("merge") ? Merged(setting, setting.Read(state), positional[1], ctx)
                        : setting.Checked(setting.Type.Parse(positional[1]), ctx);
                    setting.Put(value, state, ctx);
                });
                return CliResult.Done(SaidAfter(setting, changes));
            }
            case "reset":
            {
                if (flags.Contains("all"))
                {
                    if (positional.Count != 0) throw new Usage("use a key or --all, not both");
                    if (!flags.Contains("yes")) throw new Usage("reset --all puts every setting back to its default; add --yes to do it (pullping settings export <file> keeps a copy, without folders, terminals and commands; automatic rules come back as Ask)");
                    var changes = Change(prefs, store, context, true, (state, ctx) =>
                    {
                        foreach (var s in Setting.All)
                            if (s.Key != Setting.OpenAtLogin || state.Switches.Find(DefaultsKey.OpenAtLogin) == true)
                                s.Reset(state, ctx);
                    });
                    return CliResult.Done(changes.Lines.Count == 0 ? "no changes" : string.Join("\n", changes.Lines));
                }
                var setting = NamedSetting();
                if (positional.Count != 1) throw new Usage("reset takes one key");
                return CliResult.Done(SaidAfter(setting, Change(prefs, store, context, setting.InFile, setting.Reset)));
            }
            case "export":
            {
                if (positional.Count > 1) throw new Usage("export takes one file");
                var state = Load(Setting.All);
                var (content, note) = SettingsFile.Export(state);
                if (positional.Count == 0 || positional[0] == "-") return new(content, note, 0);
                var path = positional[0];
                try
                {
                    path = PathOf(path, env);
                    Files.Write(path, Encoding.UTF8.GetBytes(content + "\n"));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    throw new Failure($"can't write {path}: {e.Message}");
                }
                return new($"Exported the settings, {state.File.Automations.Count(x => !x.IsHook)} rules and {state.Accounts.Count} accounts to {path}.", note, 0);
            }
            case "import":
            {
                if (positional.Count != 1) throw new Usage("import takes one file, or - for stdin");
                var file = SettingsFile.Read(Contents(positional[0], "the file", env));
                var replace = flags.Contains("replace-rules");
                if (replace && file.Rules is null) throw new Usage("--replace-rules: the file has no rules");
                ValueList<string> notes = [];
                var dry = flags.Contains("dry-run");
                var changes = Change(prefs, store, context, true, (state, ctx) => notes = file.Apply(state, replace, ctx), dry);
                var lines = changes.Lines.Count == 0 ? ["no changes"] : dry ? changes.Lines.Add("Dry run: nothing changed.") : changes.Lines;
                return new(string.Join("\n", lines), string.Join("\n", notes), 0);
            }
            case "path":
            {
                var path = store.File;
                var settings = path is null ? "memory" : Path.Combine(Path.GetDirectoryName(path)!, "settings.json");
                return CliResult.Done($"App settings: {settings}\nautomations.*, handler.*, targets, prompts, background.*: {path ?? "memory"}");
            }
            case "--help" or "help": throw new HelpRequested();
            default: throw new Usage($"unknown settings command '{command}'");
        }

        static CliResult Pretty(JsonNode value) => CliResult.Done(Json.Write(value, JsonStyle.Output));
    }

    private static ValueSet<string> Opt(params string[] words) => words.ToValueSet();

    internal static string UnknownSetting(string key) => $"no setting {key}{(Setting.Nearest(key) is { } near ? $"; did you mean {near}?" : "")} (pullping settings list)";
    internal static string ValueText(JsonNode? value) => Json.Write(value, JsonStyle.Value);

    internal static string ShortText(JsonNode? value)
    {
        var line = ValueText(value);
        var count = Text.Count(line);
        return count > 160 ? $"{Text.Prefix(line, 150)}… ({count} characters)" : line;
    }

    internal static JsonNode? Shown(Setting setting, ConfigState state)
    {
        var value = setting.Read(state);
        return setting.Key == "ntfyTopic" ? MaskedTopic(Json.AsText(value) ?? "") : value;
    }

    private static string Describe(Setting setting, ConfigState state)
    {
        var standard = setting.Type.Same(setting.Read(state), setting.DefaultValue);
        return $"{(standard ? " " : "*")} {setting.Key} = {ShortText(Shown(setting, state))}\n      {setting.Help}\n      "
            + (standard ? "" : $"default: {ShortText(setting.DefaultValue)} · ") + $"allowed: {setting.Type.Allowed}";
    }

    private static string SaidAfter(Setting setting, Changes changes)
    {
        var value = setting.Key == Setting.OpenAtLogin && changes.Queued is { } queued
            ? $"{(queued ? "true" : "false")} (queued: PullPing does it at once, or at its next launch)"
            : ValueText(Shown(setting, changes.State));
        return string.Join("\n", changes.Lines.Where(x => !x.StartsWith($"{setting.Key}: ", StringComparison.Ordinal)).Prepend($"{setting.Key} = {value}"));
    }

    private static JsonObject Merged(Setting setting, JsonNode? old, string raw, SettingContext context)
    {
        if (setting.Type is not SettingType.Map || setting.Type.Parse(raw) is not JsonObject given)
            throw new Usage("--merge needs an object setting and a JSON object");
        var add = Json.Object(setting.Checked(given, context));
        var result = Without(old as JsonObject ?? [], add.Select(x => x.Key));
        foreach (var (name, value) in add) result[name] = Json.Copy(value);
        return result;
    }

    private static bool SameSettingName(string one, string two) =>
        string.Equals(Text.Canonical(one), Text.Canonical(two), StringComparison.OrdinalIgnoreCase);

    private static JsonObject Without(JsonObject obj, IEnumerable<string> keys) =>
        new(obj.Where(e => !keys.Any(key => SameSettingName(key, e.Key))).Select(e => KeyValuePair.Create(e.Key, Json.Copy(e.Value))));

    private static JsonNode? Edited(Setting setting, JsonNode? old, string? add, string? remove, SettingContext context)
    {
        if (setting.Type is SettingType.Map map && add is null && remove is not null)
        {
            var obj = old as JsonObject ?? [];
            var names = List(remove);
            foreach (var name in names.Where(name => !obj.Any(e => SameSettingName(name, e.Key))))
                try { map.Key(name, context); }
                catch (Failure e) { throw new Failure($"{setting.Key}: {e.Message}"); }
            return Without(obj, names);
        }
        if (!setting.Type.IsList)
            throw new Usage(add is null ? "--remove needs a list or object setting" : "--add needs a list setting (an object setting takes --merge)");
        var result = old is JsonArray list ? Json.Texts(list).ToList() : [];
        if (setting.Type is SettingType.Names namesType && result is ["all"] && remove is not null)
            result = namesType.Options.Where(x => x != "all").ToList();
        foreach (var item in Items(remove))
            if (result.RemoveAll(x => SameSettingName(x, item)) == 0)
                setting.Naming(() => setting.Type.Check(new JsonArray(item), context));
        // Only new values need checking. A stored folder may have disappeared.
        var added = setting.Naming(() => Json.Texts(setting.Type.Check(Json.Array(Items(add)), context)));
        return setting.Naming(() => setting.Settled(Json.Array(result.Concat(added.Where(item => !result.Any(x => Text.Same(x, item)))))));

        IEnumerable<string> Items(string? raw) =>
            raw is not null && setting.Type.Parse(raw) is JsonArray parsed ? parsed.Select(x => Json.AsText(x) ?? ValueText(x)) : [];
    }

    internal sealed record Changes(ValueList<string> Lines, ConfigState State, bool? Queued = null);

    /// <summary>Read and validate a single change under settings.lock, then automations.lock.</summary>
    internal static Changes Change(Prefs prefs, AutomationStore store, SettingContext context, bool inFile, Action<ConfigState, SettingContext> body, bool dryRun = false)
    {
        string? request = null;
        AutomationFile? beforeFile = null;
        AutomationFile? savedFile = null;
        var automationPath = inFile ? store.File : null;
        IDisposable? automationLock = null;
        byte[]? beforeBytes = null;
        var automationSaved = false;
        try
        {
            var result = prefs.Locked(() =>
            {
                Changes changes;
                if (store.Failure is { } failure) throw new Failure(failure);
                if (automationPath is not null)
                {
                    // Keep the inner lock through the outer store's save, including any rollback.
                    automationLock = Files.Lock(Path.Combine(Path.GetDirectoryName(automationPath)!, "automations.lock"), store.LockWait);
                    beforeBytes = Files.Read(automationPath);
                    AutomationFile file;
                    try { file = beforeBytes is null ? new() : AutomationStore.Decode(beforeBytes); }
                    catch (DecodeException)
                    {
                        throw new Failure($"{automationPath} is unreadable; nothing was changed (fix the file or move it aside)");
                    }
                    changes = Prepare(file);
                    if (!dryRun && file != changes.State.File)
                    {
                        Files.Write(automationPath, AutomationStore.Encode(changes.State.File));
                        automationSaved = true;
                    }
                }
                else if (inFile)
                {
                    changes = store.Mutate(file =>
                    {
                        var change = Prepare(file);
                        if (!dryRun && file != change.State.File)
                        {
                            beforeFile = file with { };
                            savedFile = change.State.File;
                            CopySettings(change.State.File, file);
                        }
                        return change;
                    });
                    automationSaved = savedFile is not null;
                }
                else changes = Prepare(new());
                if (!dryRun)
                {
                    changes.State.Save(prefs);
                    if (changes.Queued is { } on)
                        request = new StateRequest(StateRequest.Actions.OpenAtLogin, on ? "on" : "off", context.Now, By: context.By)
                            .Enqueue(StateRequest.DirectoryOf(context.Env));
                }
                return changes;
            });
            if (request is not null || automationSaved) prefs.Changed = true;
            return result;
        }
        catch
        {
            if (automationSaved && automationPath is not null)
            {
                if (beforeBytes is not null) Files.Write(automationPath, beforeBytes);
                else if (!Files.Delete(automationPath)) throw new Failure("could not restore automations after a settings save failed");
            }
            else if (automationSaved)
            {
                store.Mutate(file =>
                {
                    if (file != savedFile) throw new Failure("could not restore automations after a settings save failed: automations changed again");
                    CopySettings(beforeFile!, file);
                });
            }
            if (request is not null && !Files.Delete(request))
                throw new Failure("could not withdraw the Open at Login request after a settings save failed");
            throw;
        }
        finally { automationLock?.Dispose(); }

        Changes Prepare(AutomationFile file)
        {
            var before = new ConfigState(prefs, file);
            var state = before.Copy();
            var used = file.Targets.Select(x => x.Launcher).ToHashSet();
            var ctx = context with { Installed = launcher => used.Contains(launcher) || context.Installed(launcher) };
            body(state, ctx);
            state.Settle(before);
            state.File.MirrorTargets();
            var login = state.Switches.Find(DefaultsKey.OpenAtLogin);
            var queued = login != before.Switches.Find(DefaultsKey.OpenAtLogin) ? login : null;
            if (!dryRun && queued is { } on)
            {
                var folder = StateRequest.DirectoryOf(ctx.Env);
                var target = on ? "on" : "off";
                if (StateRequest.Pending(folder).LastOrDefault(x => x.Request.Action == StateRequest.Actions.OpenAtLogin).Request?.Target == target)
                {
                    // Until the app reports the answer, the queued request still counts as this change.
                    before.Switches = before.Switches.SetItem(DefaultsKey.OpenAtLogin, on);
                    queued = null;
                }
            }
            return new(SettingsFile.Changes(before, state), state, queued);
        }

        static void CopySettings(AutomationFile from, AutomationFile to)
        {
            to.Enabled = from.Enabled;
            to.Automations = from.Automations;
            to.Handler = from.Handler;
            to.RepoFolders = from.RepoFolders;
            to.FindSessions = from.FindSessions;
            to.Targets = from.Targets;
            to.ScenarioPrompts = from.ScenarioPrompts;
            to.Background = from.Background;
            to.AutoFocus = from.AutoFocus;
            to.Limits = from.Limits;
        }
    }

    internal static string MaskedTopic(string topic)
    {
        var hyphen = Text.Prefix(topic, 10).IndexOf('-');
        if (topic.Length == 0) return topic;
        var prefix = hyphen >= 0 ? topic[..(hyphen + 1)] : Text.Prefix(topic, 3);
        return prefix.Length < topic.Length ? prefix + "…" : "…";
    }

    internal static string AccountsCommand(string command, IReadOnlyList<string> args, Prefs prefs)
    {
        var (_, flags, positional) = Parse(args, Opt(), Opt("json"));
        switch (command)
        {
            case "list":
                NoArguments(positional);
                var list = prefs.Accounts;
                if (flags.Contains("json"))
                    return JsonText(Json.Array(list.Select(a => Json.Object(("id", a.Id.Upper()), ("login", a.Login), ("name", a.Label),
                        ("kind", a.AuthKind.Raw()), ("enabled", a.Enabled)))));
                return list.Count == 0 ? "No accounts." : string.Join("\n", list.Select(a => Text.TrimSpaces($"{a.Login}  {a.AuthKind.Raw()}  {(a.Enabled ? "on" : "off")}  {a.Label}")));
            case "enable" or "disable":
                if (positional.Count != 1) throw new Usage($"{command} needs one login");
                var login = positional[0];
                var enabled = command == "enable";
                prefs.Locked(() =>
                {
                    var accounts = prefs.Accounts;
                    var lowered = login.ToLowerInvariant();
                    if (!accounts.Any(x => x.Login.ToLowerInvariant() == lowered))
                        throw new Failure($"no account {login} (pullping accounts list)");
                    var updated = accounts.Select(a => a.Login.ToLowerInvariant() == lowered ? a with { Enabled = enabled } : a);
                    prefs.Set(DefaultsKey.Accounts, Json.Array(updated.Select(a => a.ToJson())));
                });
                return $"{login}: {(enabled ? "on" : "off")}";
            case "help" or "--help": throw new HelpRequested();
            default: throw new Usage($"unknown accounts command '{command}'");
        }
    }

    private static string Watch(string raw, bool on, bool everything, Prefs prefs, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now)
    {
        var (patterns, rejected) = IssueWatch.Parse(raw);
        if (patterns.Count != 1 || rejected.Count != 0) throw new Usage($"expected owner/name or owner/*, got {raw}");
        var repo = patterns[0];
        var context = new SettingContext(env, now, "", _ => true);
        var changes = Change(prefs, store, context, false, (state, ctx) =>
        {
            foreach (var (key, add) in new[] { ("watchedIssueRepos", on), ("everythingRepos", on && everything) })
            {
                var setting = Setting.ByKey[key];
                setting.Put(Edited(setting, setting.Read(state), add ? repo : null, add ? null : repo, ctx), state, ctx);
            }
        });
        if (!on) return changes.Lines.Count == 0 ? $"{repo} was not watched." : $"No longer watching {repo}.";
        var settings = prefs.Settings;
        var kinds = new[] { ("issues", settings.TrackIssues, "trackIssues"), ("pull requests", settings.TrackPullRequests, "trackPullRequests"),
            ("discussions", settings.TrackDiscussions, "trackDiscussions") };
        var followed = string.Join(" and ", kinds.Where(x => x.Item2).Select(x => x.Item1));
        var lines = new List<string> { $"Watching {repo}: {(everything ? "every event ticked for it" : "what is new")}, on {(followed.Length == 0 ? "nothing yet" : followed)}." };
        lines.AddRange(kinds.Where(x => !x.Item2).Select(x => $"note: {x.Item1} are not followed (pullping settings set {x.Item3} true)"));
        if (settings.ExcludedIssueRepos.Contains(repo)) lines.Add($"note: {repo} is in Excluded Repositories, which wins (pullping repos include {repo})");
        return string.Join("\n", lines);
    }

    internal static string Queue(string group, string command, IReadOnlyList<string> args, Prefs prefs, AutomationStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now,
        Func<TrackedState> state, Func<bool> appRunning)
    {
        var (values, flags, positional) = Parse(args, Opt("by"), group == "repos" && command == "watch" ? Opt("everything") : Opt());
        if (command is "--help" or "help") throw new HelpRequested();
        if (group == "repos" && command is "watch" or "unwatch")
        {
            if (positional.Count != 1) throw new Usage($"{command} needs one owner/name or owner/*");
            return Watch(positional[0], command == "watch", flags.Contains("everything"), prefs, store, env, now);
        }
        if (positional.Count == 0) throw new Usage($"{command} needs {(group == "pr" ? "a pull request" : "a repository")}");
        var target = positional[0];
        StateRequest request;
        if (group == "repos")
        {
            if (!LaunchPlanner.IsValidRepo(target) || positional.Count != 1)
                throw new Usage($"expected one owner/name, got {string.Join(" ", positional)}");
            switch (command)
            {
                case "mute" or "unmute":
                    request = new(command == "mute" ? StateRequest.Actions.MuteRepo : StateRequest.Actions.UnmuteRepo, target.ToLowerInvariant(), now);
                    break;
                case "exclude" or "include":
                    return SettingsCommand("set", ["excludedIssueRepos", command == "exclude" ? "--add" : "--remove", target], prefs, store, env, now, _ => true).Output;
                default: throw new Usage($"unknown repos command '{command}'");
            }
        }
        else
        {
            var action = command switch
            {
                "mute" => StateRequest.Actions.Mute,
                "unmute" => StateRequest.Actions.Unmute,
                "snooze" => StateRequest.Actions.Snooze,
                "read" => StateRequest.Actions.Read,
                "dismiss" or "hide" => StateRequest.Actions.Dismiss,
                "undismiss" or "unhide" => StateRequest.Actions.Undismiss,
                _ => throw new Usage($"unknown pr command '{command}'"),
            };
            var item = ParseRef(target) ?? throw new Usage($"expected a pull request, issue or discussion URL or owner/repo#number, got {target}");
            var snooze = action == StateRequest.Actions.Snooze;
            var word = snooze && positional.Count > 1 ? positional[1] : null;
            if (positional.Count != (snooze ? 2 : 1) || (word is not null && !StateRequest.SnoozeWords.Contains(word)))
                throw new Usage(snooze ? "snooze needs <ref> 15m|1h|3h|tomorrow" : $"{command} takes one pull request");
            request = new(action, item.Text, now, word);
            if (request.Ids(state()).Count == 0) throw new Failure($"{request.Target} is not tracked");
        }
        request = request with { By = values.GetValueOrDefault("by") ?? env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID") ?? "" };
        request.Enqueue(StateRequest.DirectoryOf(env));
        prefs.Changed = true;
        var what = $"{group} {command} {request.Target}" + (request.Snooze is { } duration ? " " + duration : "");
        return appRunning() ? $"Queued: {what}. PullPing applies it within 30 seconds."
            : $"Queued: {what}. PullPing is not running: it applies this at its next launch.";
    }
}

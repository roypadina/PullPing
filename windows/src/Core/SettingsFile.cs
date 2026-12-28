using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PullPing;

internal sealed partial record Setting
{
    /// <summary>Writing an equal value would change provenance.</summary>
    internal void Put(JsonNode? value, ConfigState state, SettingContext context)
    {
        if (!Type.Same(Read(state), value)) Write(state, value, context);
    }

    internal void Reset(ConfigState state, SettingContext context) => Put(DefaultValue, state, context);
}

internal sealed partial class ConfigState
{
    internal void Settle(ConfigState old)
    {
        var watched = Json.Texts(App["watchedIssueRepos"]);
        var levels = Json.Texts(App["everythingRepos"]);
        var oldLevels = Json.Texts(old.App["everythingRepos"]);
        if (levels.FirstOrDefault(x => !watched.Contains(x) && !oldLevels.Contains(x)) is { } stray)
            throw new AutomationCLI.Failure($"everythingRepos: {stray} is not in watchedIssueRepos (pullping repos watch {stray} --everything does both); nothing changed");
        App["everythingRepos"] = Json.Array(levels.Where(watched.Contains));

        JsonObject kept;
        try { kept = AppSettings.FromJson(App).ToJson(); }
        catch (DecodeException) { throw new AutomationCLI.Failure("PullPing can't read that value; nothing changed"); }
        var keys = kept.Select(x => x.Key).Union(App.Select(x => x.Key)).Order(StringComparer.Ordinal);
        if (keys.FirstOrDefault(key => !JsonMerge.Same(kept[key], App[key])) is { } changed)
        {
            var value = changed is "ntfyServer" or "ntfyTopic" ? "a different value" : AutomationCLI.ShortText(kept[changed]);
            throw new AutomationCLI.Failure($"{changed}: PullPing would keep {value} instead; nothing changed");
        }
    }

    internal void Save(Prefs prefs)
    {
        if (!JsonMerge.Same(App, prefs.Settings.ToJson())) prefs.Set(DefaultsKey.Settings, AppSettings.FromJson(App).ToJson());
        if (Accounts != prefs.Accounts) prefs.Set(DefaultsKey.Accounts, Json.Array(Accounts.Select(x => x.ToJson())));
        foreach (var (key, on) in Switches)
            if (key != DefaultsKey.OpenAtLogin && on != prefs.Flag(key)) prefs.Set(key, on);
    }
}

/// <summary>Portable settings, rules, and account switches. Computer-specific values only travel on import where they work here.</summary>
internal sealed class SettingsFile
{
    internal const string Format = "pullping-settings";
    internal const int Version = 1;
    internal static readonly ValueSet<string> TopKeys = ["format", "version", "settings", "rules", "accounts", "leftOut"];
    internal static readonly ValueSet<string> NotInRules = ["pr", "expiresAt", "source", "by", "autoNoticeAt", "launcher", "customCommand", "defaults"];
    internal static readonly ValueSet<string> RuleKeys =
    [
        "id", "name", "enabled", "kinds", "scope", "appliesTo", "repos", "actors", "myReview", "mode", "agent", "agentCommand", "target", "prompt", "workingDirectory", "sessionID",
        "maxRunsPerPR", "limits", "createdAt", "background", "focus", "delayMinutes",
    ];

    private static readonly ValueSet<string> LocalSettings = ["automations.folders", "automations.fallback", "automations.repos", "targets", "handler.command", "handler.cwd"];
    private static readonly string[] OrderedRuleKeys = RuleKeys.Order(StringComparer.Ordinal).ToArray();

    internal ValueMap<string, JsonNode?> Settings { get; private init; } = [];
    internal ValueList<JsonObject>? Rules { get; private init; }
    internal ValueList<(string Login, bool Enabled)> Accounts { get; private init; } = [];

    internal static (string Content, string Note) Export(ConfigState state)
    {
        var settings = new JsonObject();
        var leftOut = new List<string>();
        foreach (var setting in Setting.All)
        {
            var value = setting.Read(state);
            if (LocalSettings.Contains(setting.Key))
                leftOut.Add($"{setting.Key}: specific to {Words.ThisComputer}");
            else if (setting.Key == "ntfyTopic")
            {
                if (Json.AsText(value) is { Length: > 0 })
                    leftOut.Add("ntfyTopic: on a public ntfy server the topic is the password. Set it yourself: pullping settings set ntfyTopic <topic>");
            }
            else if (setting.Key != Setting.OpenAtLogin || value is not null)
                settings[setting.Key] = value;
        }

        var rules = new JsonArray();
        foreach (var a in state.File.Automations.Where(x => !x.IsHook))
        {
            var rule = RuleJson(a);
            var title = $"rule {a.Id.Upper()}";
            if (a.Target is not null) leftOut.Add($"{title}, target: specific to {Words.ThisComputer}");
            if (a.AgentCommand.Length > 0) leftOut.Add($"{title}, agentCommand: specific to {Words.ThisComputer}");
            if (a.WorkingDirectory != Automation.DefaultDirectory) leftOut.Add($"{title}, workingDirectory: specific to {Words.ThisComputer}");
            if (a.Mode == RunMode.Auto) leftOut.Add($"{title}, mode: exported as Ask");
            rule["target"] = null;
            rule["agentCommand"] = "";
            rule["workingDirectory"] = Automation.DefaultDirectory;
            rule["mode"] = RunMode.Ask.Raw();
            rules.Add((JsonNode)rule);  // the generic Add is not safe in the trimmed command line
        }
        var accounts = Json.Array(state.Accounts.Select(x => Json.Object(("login", x.Login), ("enabled", x.Enabled))));
        var obj = Json.Object(("format", Format), ("version", Version), ("settings", settings), ("rules", rules), ("accounts", accounts),
            ("leftOut", leftOut.Count == 0 ? null : Json.Array(leftOut)));
        return (Json.Write(obj, JsonStyle.Export), string.Join("\n", leftOut.Select(x => $"Left out: {x}")));
    }

    /// <summary>A rule in the transfer format, with null for fields an import can clear.</summary>
    internal static JsonObject RuleJson(Automation a)
    {
        var stored = a.ToJson();
        var rule = new JsonObject(OrderedRuleKeys.Select(key => KeyValuePair.Create(key, Json.Copy(stored[key]))));
        if (!a.UsesLinkedSession) rule["sessionID"] = null;
        rule["delayMinutes"] = a.DelayMinutes;
        if (a.MaxRunsPerPR >= Limits.None) rule["maxRunsPerPR"] = "none";
        Order("kinds", AutomationCLI.Kinds.Select(x => x.Raw()));
        Order("appliesTo", RawValue.All<AutomationTarget>().Select(x => x.Raw()));
        return rule;

        void Order(string key, IEnumerable<string> order)
        {
            var known = order.ToHashSet(StringComparer.Ordinal);
            var entries = Json.Array(stored[key]);
            if (entries.Any(x => Json.AsText(x) is null))
            {
                rule[key] = new JsonArray();
                return;
            }
            var values = Json.Texts(entries);
            rule[key] = Json.Array(order.Where(values.Contains).Concat(values.Where(x => !known.Contains(x)).Order(StringComparer.Ordinal)));
        }
    }

    internal static SettingsFile Read(string text)
    {
        static AutomationCLI.Failure Refuse(string why) => new($"{why}; nothing changed");
        JsonObject obj;
        try { obj = Json.Object(Json.Parse(text)); }
        catch (DecodeException) { throw Refuse("the file is not a JSON object"); }
        var version = Json.AsInt(obj["version"]) ?? (Json.AsFlag(obj["version"]) is { } flag ? flag ? 1 : 0 : (int?)null);
        if (Json.AsText(obj["format"]) != Format || version is null)
            throw Refuse($"not a settings file: it needs \"format\": \"{Format}\" and \"version\": {Version}");
        if (version != Version) throw Refuse($"the file has format version {version}, this PullPing reads {Version}");
        var unknown = obj.Select(x => x.Key).Except(TopKeys).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0) throw Refuse($"unknown keys: {string.Join(", ", unknown)}");

        var settings = obj.ContainsKey("settings") ? obj["settings"] as JsonObject ?? throw Refuse("settings must be an object") : new JsonObject();
        var rules = obj.ContainsKey("rules") ? Objects(obj["rules"], "rules").ToValueList() : null;
        var accounts = obj.ContainsKey("accounts") ? Objects(obj["accounts"], "accounts").Select(entry =>
        {
            if (entry.Count != 2 || Json.AsText(entry["login"]) is not { } login || Json.AsFlag(entry["enabled"]) is not { } enabled)
                throw Refuse("an account is {\"login\": \"…\", \"enabled\": true}");
            return (login, enabled);
        }).ToValueList() : [];
        return new() { Settings = settings.ToValueMap(), Rules = rules, Accounts = accounts };

        static IEnumerable<JsonObject> Objects(JsonNode? value, string key) =>
            value is JsonArray list && list.All(x => x is JsonObject) ? list.Cast<JsonObject>() : throw Refuse($"{key} must be a list of objects");
    }

    internal ValueList<string> Apply(ConfigState state, bool replaceRules, SettingContext context)
    {
        // Work on a copy even for callers that only want to preview this file.
        var next = state.Copy();
        var settings = Settings;
        if (Rules is not null && settings.Count > Setting.All.Count / 2 && settings.ContainsKey("trackDiscussions") && !settings.ContainsKey("trackPullRequests"))
        {
            Tick("updateKinds", kinds => !kinds.Contains(EventKind.PullOpened.Raw()));
            Tick("handler.kinds", kinds => kinds.SetEquals(Automation.HandlerKinds3.Select(x => x.Raw())));
        }
        var problems = settings.Keys.Where(x => !Setting.ByKey.ContainsKey(x) && !Setting.MacOnly.Contains(x)).Order(StringComparer.Ordinal).Select(AutomationCLI.UnknownSetting).ToList();
        var notes = new List<string>();
        var macOnly = Setting.MacOnly.RemoveAll(x => !settings.ContainsKey(x));
        if (macOnly.Count > 0) notes.Add($"{string.Join(", ", macOnly)}: left out; only the Mac app has this");
        foreach (var setting in Setting.All)
        {
            if (!settings.TryGetValue(setting.Key, out var value)) continue;
            try { ApplySetting(setting, value, next, context, notes); }
            catch (AutomationCLI.Failure e) { problems.Add(e.Message.Replace("; nothing changed", "", StringComparison.Ordinal)); }
        }
        AskIfSteered(state, next, notes);
        var ids = new HashSet<Guid>();
        var rules = Rules ?? [];
        for (var i = 0; i < rules.Count; i++)
        {
            var raw = rules[i];
            var title = Json.AsText(raw["name"]) is { } name ? $"rule {name}" : $"rule {i + 1} in the file";
            try
            {
                var rule = ImportRule(raw, next.File, context, title, notes);
                if (!ids.Add(rule.Id)) throw new AutomationCLI.Failure($"two rules with the id {rule.Id.Upper()}");
                var at = next.File.Automations.FindIndex(a => a.Id == rule.Id);
                if (at >= 0 && rule == next.File.Automations[at]) continue;
                if (at == -1) next.File.Automations = next.File.Automations.Add(rule);
                else next.File.Automations = next.File.Automations.SetItem(at, rule);
            }
            catch (Exception e) when (e is AutomationCLI.Usage or AutomationCLI.Failure)
            {
                var why = e.Message.StartsWith("--", StringComparison.Ordinal) ? e.Message[2..] : e.Message;
                problems.Add($"{title}: {why}");
            }
        }
        if (problems.Count > 0) throw new AutomationCLI.Failure(string.Join("\n", problems.Append("Nothing changed.")));
        if (replaceRules) next.File.Automations = next.File.Automations.RemoveAll(a => !a.IsHook && !ids.Contains(a.Id));
        foreach (var group in Accounts.GroupBy(x => x.Login.ToLowerInvariant()).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var entries = group.ToArray();
            var n = 0;
            for (var i = 0; i < next.Accounts.Count; i++)
            {
                var account = next.Accounts[i];
                if (account.Login.ToLowerInvariant() != group.Key) continue;
                next.Accounts = next.Accounts.SetItem(i, account with { Enabled = entries[Math.Min(n++, entries.Length - 1)].Enabled });
            }
            if (n == 0) notes.Add($"account {entries[0].Login}: not signed in here, left out (Settings → Accounts)");
        }

        (state.App, state.File, state.Switches, state.Accounts) = (next.App, next.File, next.Switches, next.Accounts);
        return notes.ToValueList();

        void Tick(string key, Func<HashSet<string>, bool> isOld)
        {
            if (settings.TryGetValue(key, out var value) && value is JsonArray list && list.All(x => Json.AsText(x) is not null)
                && isOld(Json.Texts(list).ToHashSet(StringComparer.Ordinal)))
                settings = settings.SetItem(key, Json.Array(Json.Texts(list).Add(EventKind.PullOpened.Raw())));
        }
    }

    /// <summary>What decides which repositories an automatic rule can meet.</summary>
    private static readonly string[] Reach = ["watchedIssueRepos", "everythingRepos", "everythingInMine", "excludedIssueRepos", "trackIssues", "watchOwnedIssues", "trackPullRequests", "trackDiscussions"];
    /// <summary>
    /// Texts, folders, limits and the watched repositories decide what an automatic rule does, so new ones from a file make every one of them ask, like a change of
    /// the rule itself.
    /// </summary>
    private static void AskIfSteered(ConfigState before, ConfigState next, List<string> notes)
    {
        var old = before.File;
        var file = next.File;
        if (Equals(old.ScenarioPrompts, file.ScenarioPrompts) && Equals(old.RepoFolders, file.RepoFolders) && Equals(old.Limits, file.Limits) &&
            Reach.All(x => JsonMerge.Same(before.App[x], next.App[x]))) return;
        foreach (var rule in file.Automations.Where(x => !x.IsHook && x.Mode == RunMode.Auto).ToArray())
        {
            file.Automations = file.Automations.SetItem(file.Automations.IndexOf(rule), rule with { Mode = RunMode.Ask });
            notes.Add($"rule {rule.Name}: the file changes its texts, folders, limits or watched repositories, so it asks now");
        }
    }

    private static void ApplySetting(Setting setting, JsonNode? value, ConfigState state, SettingContext context, List<string> notes)
    {
        var old = setting.Read(state);
        if (setting.Key == "ntfyTopic")
        {
            setting.Checked(value, context);
            if (!setting.Type.Same(old, value))
                notes.Add($"ntfyTopic: left out; set it on {Words.ThisComputer}");
            return;
        }
        if (setting.Type.Same(old, value) && old?.GetValueKind() == value?.GetValueKind() &&
            (value is not null || setting.Key == "pausedUntil")) return;
        if (setting.Key == "ntfyServer")
        {
            // The access token goes there with every message, and it stays when the topic is emptied.
            setting.Checked(value, context);
            notes.Add($"ntfyServer: left out; set it on {Words.ThisComputer}");
            return;
        }
        // A file starts nothing: neither of these, no command (below), and no automatic rule that it changes (`ImportRule`).
        if (setting.Key is "background.enabled" or "automations.enabled" && Json.AsFlag(value) == true)
        {
            notes.Add($"{setting.Key}: left out; turn it on on {Words.ThisComputer}");
            return;
        }
        if (!LocalSettings.Contains(setting.Key) && setting.Key is not (Setting.OpenAtLogin or "app.menuBarIcon"))
        {
            setting.Put(setting.Checked(value, context), state, context);
            return;
        }

        switch (setting.Key)
        {
            case "automations.folders" when value is JsonArray folders:
                var roots = new JsonArray();
                var skipped = false;
                for (var i = 0; i < folders.Count; i++)
                {
                    var valid = TryLocal(new JsonArray(Json.Copy(folders[i])), out var one, $"entry {i + 1}");
                    if (!valid) skipped = true;
                    else AddRoot(roots, Json.Array(one)[0]);
                }
                if (skipped && old is JsonArray current)
                    foreach (var item in current) AddRoot(roots, item);
                setting.Put(roots, state, context);
                break;
            case "automations.repos" when value is JsonObject repos:
                var overrides = new JsonObject();
                var skippedRepo = false;
                foreach (var (repo, folder) in repos.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    if (!TryLocal(new JsonObject { [repo] = Json.Copy(folder) }, out var one, $"entry {repo}"))
                        skippedRepo = true;
                    else
                        foreach (var (key, path) in Json.Object(one)) overrides[key] = Json.Copy(path);
                }
                if (skippedRepo && old is JsonObject currentRepos)
                    foreach (var (repo, path) in currentRepos)
                        if (!overrides.ContainsKey(repo)) overrides[repo] = Json.Copy(path);
                setting.Put(overrides, state, context);
                break;
            case "targets" when value is JsonArray targets:
                ApplyTargets(setting, targets, state, context, notes);
                break;
            default:
                if (setting.Key == "handler.command" && Json.AsText(value) is { Length: > 0 })
                    notes.Add($"handler.command: left out; {SetCommandsHere}");
                else if (TryLocal(value, out var accepted))
                    setting.Put(accepted, state, context);
                break;
        }

        bool TryLocal(JsonNode? input, out JsonNode? accepted, string? entry = null)
        {
            try
            {
                if (HasNetworkPath(input)) throw new AutomationCLI.Failure("a network folder");
                accepted = setting.Checked(input, context);
                return true;
            }
            catch (AutomationCLI.Failure)
            {
                notes.Add($"{setting.Key}{(entry is null ? "" : $", {entry}")}: left out; the value cannot be used on {Words.ThisComputer}");
                accepted = null;
                return false;
            }
        }

        static void AddRoot(JsonArray roots, JsonNode? item)
        {
            if (!roots.Any(x => Paths.Same(Json.Text(x), Json.Text(item)))) roots.Add(Json.Copy(item));
        }
    }

    private static void ApplyTargets(Setting setting, JsonArray targets, ConfigState state, SettingContext context, List<string> notes)
    {
        if (targets.Count is < 1 or > LaunchTarget.MaxCount)
        {
            notes.Add($"targets: left out; needs 1 to {LaunchTarget.MaxCount} targets, got {targets.Count}");
            return;
        }
        var valid = new List<LaunchTarget>();
        var skipped = false;
        for (var i = 0; i < targets.Count; i++)
        {
            try
            {
                var target = LaunchTarget.FromJson(Json.Array(setting.Checked(new JsonArray(Json.Copy(targets[i])), context))[0]);
                if (valid.Any(x => x.Id == target.Id)) throw new AutomationCLI.Failure($"two targets with the id {target.Id}");
                if (target.Launcher == Launcher.Custom && !state.File.Targets.Contains(target)) throw new AutomationCLI.Failure(SetCommandsHere);
                valid.Add(target);
            }
            catch (AutomationCLI.Failure e)
            {
                skipped = true;
                notes.Add($"targets, entry {i + 1}: left out; {(e.Message == SetCommandsHere ? SetCommandsHere : $"the target cannot be used on {Words.ThisComputer}")}");
            }
        }
        if (skipped)
        {
            // An unavailable target must not make local targets disappear.
            var merged = state.File.Targets.ToList();
            foreach (var target in valid)
            {
                var at = merged.FindIndex(x => x.Id == target.Id);
                if (at >= 0) merged[at] = target;
                else if (merged.Count < LaunchTarget.MaxCount) merged.Add(target);
                else notes.Add($"targets, {target.Id}: left out; needs at most {LaunchTarget.MaxCount} targets");
            }
            valid = merged;
        }
        if (valid.Count > 0) setting.Put(Json.Array(valid.Select(SettingType.TargetJson)), state, context);
    }

    private static readonly string SetCommandsHere = $"set commands on {Words.ThisComputer}";

    /// <summary>
    /// A folder on another computer, however it is written. Asking whether it exists would sign the user in there, also in a dry run, so this comes
    /// before anything looks at the disk. One that the user types himself is allowed.
    /// </summary>
    private static bool HasNetworkPath(JsonNode? value) => value switch
    {
        JsonArray list => list.Any(HasNetworkPath),
        JsonObject map => map.Any(x => HasNetworkPath(x.Value)),
        _ => Json.AsText(value) is { } text && Paths.Key(Text.Trim(text)) is var key && (key.StartsWith("//", StringComparison.Ordinal) || key.StartsWith("/??/", StringComparison.Ordinal)),
    };

    /// <summary>The program of a custom terminal line, as `TerminalLauncher.Line` looks for it.</summary>
    private static bool CommandHere(string command, SettingContext context)
    {
        if (CommandLine.Split(Text.Trim(command)).FirstOrDefault() is not { Length: > 0 } program) return false;
        try { return program == "{script}" || (AgentProgram.Locate(program, context.Env) is { } found && AgentProgram.IsProgram(found)); }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    private static Automation ImportRule(JsonObject raw, AutomationFile file, SettingContext context, string title, List<string> notes)
    {
        var unknown = raw.Select(x => x.Key).Except(RuleKeys).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0) throw new AutomationCLI.Failure($"unknown keys: {string.Join(", ", unknown)}");
        if (!Guid.TryParseExact(Json.AsText(raw["id"]), "D", out var id)) throw new AutomationCLI.Failure("needs an id (a UUID)");
        if (id == Automation.HandlerID || id == Automation.HandlerResumeActionID || id == Automation.HandlerMenuActionID || id == Automation.BackgroundID)
            throw new AutomationCLI.Failure($"the id {id.Upper()} is PullPing's own");
        var old = file.Automations.FirstOrDefault(x => x.Id == id);
        if (old?.IsHook == true) throw new AutomationCLI.Failure($"the id {id.Upper()} is a hook here");
        if (old is null)
            foreach (var key in new[] { "kinds", "name" })
                if (!raw.ContainsKey(key)) throw new AutomationCLI.Failure($"needs {key}");

        var baseline = RuleJson(old ?? new("", [], Automation.DefaultDirectory, id: id, createdAt: context.Now));
        var wanted = (JsonObject)baseline.DeepClone();
        foreach (var (key, value) in raw) wanted[key] = Json.Copy(value);
        wanted["id"] = id.Upper();
        var otherMode = false;
        // What every export of Windows writes in place of what belongs to one computer says nothing about the one here.
        if (old is not null)
        {
            if (raw.ContainsKey("target") && raw["target"] is null) Keep("target", "the one here stays");
            if (Json.AsText(raw["workingDirectory"]) == Automation.DefaultDirectory) Keep("workingDirectory", "the one here stays");
            if (Json.AsText(raw["agentCommand"]) == "") Keep("agentCommand", "the one here stays");
            if (RawValue.Parse<RunMode>(Json.AsText(raw["mode"])) is { } theirs) (otherMode, wanted["mode"]) = (theirs != old.Mode, Json.Copy(baseline["mode"]));
        }
        void Keep(string key, string words)
        {
            if (!JsonMerge.Same(baseline[key], wanted[key])) notes.Add($"{title}, {key}: left out; {words}");
            wanted[key] = Json.Copy(baseline[key]);
        }
        if (wanted["limits"] is JsonObject { Count: 0 }) wanted["limits"] = null;
        if (wanted["enabled"] is not null && Json.AsFlag(wanted["enabled"]) is null)
            throw new AutomationCLI.Failure("a value has the wrong type");
        if (old is not null && JsonMerge.Same(baseline, wanted)) return Unchanged(old);
        Automation Unchanged(Automation rule)
        {
            if (otherMode) notes.Add($"{title}, mode: left out; it stays {(rule.Mode == RunMode.Auto ? "automatic" : "on Ask")} here");
            return rule;
        }

        var stored = (JsonObject)wanted.DeepClone();
        if (Json.AsText(wanted["maxRunsPerPR"]) == "none") stored["maxRunsPerPR"] = Limits.None;
        if (wanted["kinds"] is not JsonArray kinds || kinds.Any(x => Json.AsText(x) is null))
            throw new AutomationCLI.Failure("kinds must be a list of text");
        Automation decoded;
        try { decoded = Automation.FromJson(stored); }
        catch (DecodeException) { throw new AutomationCLI.Failure("a value has the wrong type"); }
        var kept = RuleJson(decoded);
        if (OrderedRuleKeys.FirstOrDefault(key => !JsonMerge.Same(kept[key], wanted[key])) is { } changed)
            throw new AutomationCLI.Failure($"{changed}: PullPing would keep {AutomationCLI.ShortText(kept[changed])} instead of {AutomationCLI.ShortText(wanted[changed])}");
        var unknownKey = decoded.UnknownAppliesTo.Count > 0 ? "appliesTo" : decoded.UnknownAgent is not null ? "agent" : null;
        if (unknownKey is not null)
            throw new AutomationCLI.Failure($"{unknownKey}: unknown value {AutomationCLI.ShortText(wanted[unknownKey])}");
        if (decoded.Limits?.Keys.Order(StringComparer.Ordinal).FirstOrDefault(key => !Limits.Own.Any(l => l != Limit.MaxRunsPerPR && l.Raw() == key)) is { } limitKey)
            throw new AutomationCLI.Failure($"limits: no limit {limitKey}");

        var cwd = decoded.WorkingDirectory;
        if (raw.ContainsKey("workingDirectory") && !Text.Same(cwd, old?.WorkingDirectory))
        {
            try { cwd = HasNetworkPath(cwd) ? throw new AutomationCLI.Failure("a network folder") : context.WorkingDirectory(cwd); }
            catch (AutomationCLI.Failure)
            {
                cwd = old?.WorkingDirectory ?? Automation.DefaultDirectory;
                notes.Add($"{title}, workingDirectory: left out; using {(old is null ? Automation.DefaultDirectory : "the existing folder")}");
            }
        }
        if (decoded.Target is { } target && target != old?.Target)
        {
            var local = file.Targets.FirstOrDefault(x => x.Id == target);
            if (local is null || !local.Launcher.IsHere || !context.Installed(local.Launcher) ||
                (local.Launcher == Launcher.Custom && !CommandHere(local.CustomCommand, context)))
            {
                decoded = decoded with { Target = old?.Target };
                notes.Add($"{title}, target: left out; using {(old?.Target is null ? "the default target" : "the existing target")}");
            }
        }
        if (decoded.AgentCommand != (old?.AgentCommand ?? ""))
        {
            // Empty in every export of Windows: that says nothing about the one here.
            if (decoded.AgentCommand.Length > 0) notes.Add($"{title}, agentCommand: left out; {SetCommandsHere}");
            decoded = decoded with { AgentCommand = old?.AgentCommand ?? "" };
        }

        var mode = old?.Mode ?? RunMode.Ask;
        if (old is null && decoded.Mode == RunMode.Auto)
            notes.Add($"{title}: imported as Ask");
        decoded = decoded with { WorkingDirectory = cwd, Mode = mode };
        if (old is not null && JsonMerge.Same(baseline, RuleJson(decoded))) return Unchanged(old);
        if (old is { Mode: RunMode.Ask }) Unchanged(old);  // only its note
        if (mode == RunMode.Auto)
        {
            mode = RunMode.Ask;
            decoded = decoded with { Mode = mode };
            notes.Add($"{title}: changed by the file, so it asks now");
        }
        var a = decoded with
        {
            Enabled = old?.Enabled ?? true,
            Source = old?.Source ?? "",
            AutoNoticeAt = old?.AutoNoticeAt,
        };
        var values = new Dictionary<string, string>
        {
            ["name"] = decoded.Name, ["on"] = string.Join(",", Json.Texts(kinds)), ["repos"] = string.Join(",", decoded.Repos),
            ["applies-to"] = string.Join(",", decoded.AppliesTo.Select(x => x.Raw()).Order(StringComparer.Ordinal)),
            ["session"] = decoded.SessionID ?? "", ["by"] = context.By,
        };
        // The local folder was checked above. A stored folder can disappear without making other edits invalid.
        foreach (var limit in Limits.Own)
        {
            var n = limit == Limit.MaxRunsPerPR ? decoded.MaxRunsPerPR : decoded.Limits?.Find(limit.Raw());
            values[limit.Option] = n is null ? "default" : limit == Limit.MaxRunsPerPR && n >= Limits.None ? "none" : n.Value.ToString(CultureInfo.InvariantCulture);
        }
        ValueSet<string> flags = [mode.Raw(), decoded.Enabled ? "enable" : "disable"];
        AutomationCLI.Apply(values, flags, ref a, hook: false, context.Env, context.Now);
        return old is not null && JsonMerge.Same(baseline, RuleJson(a)) ? old : a;
    }

    internal static ValueList<string> Changes(ConfigState old, ConfigState @new)
    {
        var lines = new List<string>();
        foreach (var setting in Setting.All)
            if (!setting.Type.Same(setting.Read(old), setting.Read(@new)))
                lines.Add($"{setting.Key}: {AutomationCLI.ShortText(AutomationCLI.Shown(setting, old))} → {AutomationCLI.ShortText(AutomationCLI.Shown(setting, @new))}"
                    + (setting.Key == Setting.OpenAtLogin ? " (PullPing does it at once, or at its next launch)" : ""));
        foreach (var a in old.File.Automations.Where(a => !@new.File.Automations.Any(x => x.Id == a.Id)))
            lines.Add($"{Title(a)}: removed");
        foreach (var a in @new.File.Automations)
        {
            var was = old.File.Automations.FirstOrDefault(x => x.Id == a.Id);
            if (was is null)
            {
                var kinds = string.Join(",", AutomationCLI.Kinds.Where(a.Kinds.Contains).Select(x => x.Raw()));
                lines.Add($"{Title(a)}: added, on {kinds}, {a.Mode.Raw()}{(a.Enabled ? "" : ", off")}");
                continue;
            }
            var before = RuleJson(was);
            var after = RuleJson(a);
            foreach (var key in OrderedRuleKeys.Where(key => !JsonMerge.Same(before[key], after[key])))
                lines.Add($"{Title(a)}, {key}: {AutomationCLI.ShortText(before[key])} → {AutomationCLI.ShortText(after[key])}");
        }
        foreach (var a in @new.Accounts)
            if (old.Accounts.FirstOrDefault(x => x.Id == a.Id) is { } was && was.Enabled != a.Enabled)
                lines.Add($"account {a.Login}: {(was.Enabled ? "on" : "off")} → {(a.Enabled ? "on" : "off")}");
        return lines.ToValueList();

        static string Title(Automation a) => $"{(a.IsHook ? "hook" : "rule")} {a.Id.Lower()[..8]} {a.Name}";
    }
}

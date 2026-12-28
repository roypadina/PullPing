using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PullPing;

/// <summary>Every setting the command line reads and writes, wherever it is stored. Null represents an unset value.</summary>
/// <param name="Covers">The stored properties behind the setting.</param>
/// <param name="Read">A tree of its own, never a part of the state.</param>
/// <param name="Write">Takes a value Type.Check returned.</param>
internal sealed partial record Setting(string Key, SettingType Type, string Help, ValueList<string> Covers, Func<ConfigState, JsonNode?> Read, Action<ConfigState, JsonNode?, SettingContext> Write)
{
    internal static ValueList<(string Title, ValueList<Setting> Settings)> Catalog { get; } = SettingsCatalog.Build();
    internal static ValueList<Setting> All { get; } = Catalog.SelectMany(x => x.Settings).ToValueList();
    internal static ValueMap<string, Setting> ByKey { get; } = All.ToValueMap(x => x.Key, x => x);
    internal static readonly ValueList<string> SwitchKeys = [DefaultsKey.ShowMenuBarIcon, DefaultsKey.OpenAtLogin];
    /// <summary>The Mac app's own: a file from there has them, and there is nothing here they could switch.</summary>
    internal static readonly ValueList<string> MacOnly = ["app.usageData", "app.updateChecks", "app.updateInstall"];
    internal const string OpenAtLogin = "app.openAtLogin";

    internal bool InFile => Covers.Any(x => !x.StartsWith("AppSettings.", StringComparison.Ordinal) && !x.StartsWith("defaults.", StringComparison.Ordinal));
    internal JsonNode? DefaultValue => Read(new ConfigState());

    internal static string NotHere { get; } = Words.Pc("""
        Not here:
          GitHub tokens and sign-in, the ntfy access token and fallback URL: secrets, kept in the keychain (Settings →
            Accounts, Settings → Phone). pullping accounts switches a signed-in account on or off.
          Rules and agent hooks: lists of their own. pullping rule (an export has the rules), pullping hook.
          Muted, snoozed and dismissed items, linked sessions, runs: state. pullping pr, pullping repos, pullping session.
          Window, list filter, pop-up and guide positions: the app remembers where you were.
        """);

    internal static string? Nearest(string key)
    {
        var wanted = Text.Canonical(key.ToLowerInvariant());
        var best = All.Select(s =>
        {
            var name = s.Key.ToLowerInvariant();
            return (s.Key, Distance: Math.Min(Distance(wanted, name), Distance(wanted, name[(name.LastIndexOf('.') + 1)..]) + 1));
        }).MinBy(x => x.Distance);
        return best.Distance <= Math.Max(2, Text.Count(wanted) / 3) ? best.Key : null;

        static int Distance(string a, string b)
        {
            var row = Enumerable.Range(0, b.Length + 1).ToArray();
            var characters = StringInfo.GetTextElementEnumerator(a);
            while (characters.MoveNext())
            {
                var last = row[0]++;
                var letter = characters.GetTextElement();
                for (var j = 0; j < b.Length; j++)
                    (last, row[j + 1]) = (row[j + 1], letter.Length == 1 && letter[0] == b[j] ? last : Math.Min(last, Math.Min(row[j], row[j + 1])) + 1);
            }
            return row[^1];
        }
    }

    internal JsonNode? Checked(JsonNode? value, SettingContext context) => Naming(() =>
    {
        if (Key is "ntfyTopic" or "ntfyServer" && Json.AsText(value) is null)
            throw new AutomationCLI.Failure("expected text");
        return Settled(Type.Check(value, context));
    });

    internal T Naming<T>(Func<T> body)
    {
        try { return body(); }
        catch (AutomationCLI.Failure e) { throw new AutomationCLI.Failure($"{Key}: {e.Message}; nothing changed"); }
    }

    internal JsonNode? Settled(JsonNode? value)
    {
        if (value is not JsonArray array || array.Any(x => Json.AsText(x) is null)) return value;
        var list = Json.Texts(array);
        if (Type is SettingType.Many many && list.Count > many.Max)
            throw new AutomationCLI.Failure($"at most {many.Max} entries, got {list.Count}");
        return Key switch
        {
            "handler.kinds" when list.Contains("all") => Json.Array(["all"]),
            "handler.kinds" when list.Count == 0 => throw new AutomationCLI.Failure("needs at least one kind, or all"),
            "handler.appliesTo" when list.Count == 0 => throw new AutomationCLI.Failure($"needs at least one of {string.Join(", ", RawValue.All<AutomationTarget>().Select(x => x.Raw()))}"),
            "badgeReasons" => Type.Sorted(Json.Array(list.Add(NeedReason.Reminder.Raw()))),
            _ => Type.Sorted(value),
        };
    }
}

/// <summary>All settings loaded under the locks, changed on this copy and written back only when everything holds.</summary>
internal sealed partial class ConfigState
{
    internal JsonObject App { get; set; } = new AppSettings().ToJson();
    internal AutomationFile File { get; set; } = new();
    internal ValueMap<string, bool> Switches { get; set; } = ValueMap.Of((DefaultsKey.OpenAtLogin, false));
    internal ValueList<Account> Accounts { get; set; } = [];

    internal ConfigState() { }

    internal ConfigState(Prefs prefs, AutomationFile file)
    {
        App = prefs.Settings.ToJson();
        File = file with { };
        Switches = Setting.SwitchKeys.Select(key => (Key: key, On: prefs.Flag(key))).Where(x => x.On.HasValue).ToValueMap(x => x.Key, x => x.On!.Value);
        Accounts = prefs.Accounts;
    }

    internal ConfigState Copy() => new() { App = (JsonObject)Json.Copy(App)!, File = File with { }, Switches = Switches, Accounts = Accounts };
}

/// <param name="By">Who writes, for automations' provenance.</param>
/// <param name="Installed">A launcher that can be used here, or that a target uses already.</param>
internal sealed record SettingContext(IReadOnlyDictionary<string, string> Env, DateTimeOffset Now, string By, Func<Launcher, bool> Installed)
{
    internal string Folder(string raw)
    {
        if (raw.Contains('{')) throw new AutomationCLI.Failure($"a folder can't hold placeholders: {raw}");
        try
        {
            if (raw.Length > 0)
            {
                var path = Paths.FromGitBash(raw);
                if (!Paths.IsAbsolute(path) && !raw.StartsWith('~')) path = AutomationCLI.PathOf(path, Env);
                if (LaunchPlanner.FindDirectory(path, Paths.Home(Env)) is not null) return path;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        throw new AutomationCLI.Failure($"not an existing folder: {raw}");
    }

    internal string WorkingDirectory(string raw) => raw.Contains('{') ? raw : Folder(raw);
}

/// <summary>What a setting holds, how it is read from the command line, and how it is checked and described.</summary>
internal abstract partial record SettingType
{
    internal delegate string Rule(string value, SettingContext context);

    internal sealed record Flag : SettingType;
    internal sealed record Number(ValueList<int> Options) : SettingType;
    internal sealed record Range(int Lowest, int Highest) : SettingType;
    internal sealed record Limited(int Lowest, int Highest, string Or) : SettingType;
    internal sealed record Choice(ValueList<string> Options) : SettingType;
    internal sealed record Date : SettingType;
    internal sealed record Free(string About, Rule Accepts) : SettingType;
    internal sealed record Names(ValueList<string> Options) : SettingType;
    internal sealed record Many(string About, int Max, bool Ordered, Rule Accepts) : SettingType;
    internal sealed record Map(string About, Rule Key, SettingType Value) : SettingType;
    internal sealed record Targets : SettingType;

    private static readonly string Launchers = string.Join(", ", LauncherText.Here.Select(x => x.Raw()));

    internal bool IsList => this is Names or Many;
    internal string Word => this switch
    {
        Flag => "switch",
        Number or Range or Limited => "number",
        Choice => "choice",
        Date => "date",
        Free => "text",
        Map => "object",
        _ => "list",
    };

    internal string Allowed => this switch
    {
        Flag => "true or false",
        Number number => string.Join(", ", number.Options.Select(x => x.ToString(CultureInfo.InvariantCulture))),
        Range range => $"{range.Lowest} to {range.Highest}",
        Limited limit => $"{limit.Lowest} to {limit.Highest}, or {limit.Or}",
        Choice choice => string.Join(", ", choice.Options),
        Date => "an ISO 8601 date such as 2026-12-11T18:00:00Z, or null",
        Free free => free.About,
        Names names => "a list of " + string.Join(", ", names.Options),
        Many many => "a list of " + many.About,
        Map map => $"an object: {map.About} → {map.Value.Allowed}",
        _ => $"a JSON list of 1 to {LaunchTarget.MaxCount} objects {{id, name, launcher, customCommand}}; launcher: {Launchers}",
    };

    internal JsonNode? AllowedJson => this switch
    {
        Flag => new JsonArray(true, false),
        Number number => Json.Array(number.Options.Select(x => (JsonNode?)x)),
        Range range => Json.Object(("min", range.Lowest), ("max", range.Highest)),
        Limited limit => Json.Object(("min", limit.Lowest), ("max", limit.Highest), ("or", limit.Or)),
        Choice choice => Json.Array(choice.Options),
        Names names => Json.Array(names.Options),
        _ => Allowed,
    };

    internal JsonNode? Parse(string raw)
    {
        JsonNode? value;
        try { value = Json.Parse(raw); }
        catch (DecodeException) { value = raw; }
        return this switch
        {
            Free or Choice => Json.AsText(value) ?? raw,
            Names or Many => value as JsonArray ?? Json.Array(AutomationCLI.List(raw)),
            _ => value,
        };
    }

    internal JsonNode? Check(JsonNode? value, SettingContext context)
    {
        string Got() => AutomationCLI.ValueText(value);
        int Integer()
        {
            if (Json.AsDouble(value) is { } n && Math.Truncate(n) == n && n >= int.MinValue && n <= int.MaxValue) return (int)n;
            if (Json.AsDouble(value) is { } large && Math.Truncate(large) == large && large >= long.MinValue && large < -(double)long.MinValue)
                throw new AutomationCLI.Failure(this is Number ? $"must be one of {Allowed}, got {(long)large}" : $"must be {Allowed}, got {(long)large}");
            throw new AutomationCLI.Failure($"expected a number, got {Got()}");
        }
        IEnumerable<string> Strings()
        {
            if (value is not JsonArray list) throw new AutomationCLI.Failure($"expected a list, got {Got()}");
            return list.Select(item => Json.AsText(item) ?? throw new AutomationCLI.Failure($"expected a list of text, got {AutomationCLI.ValueText(item)} in it")).ToArray();
        }

        switch (this)
        {
            case Flag:
                return Json.AsFlag(value) is { } on ? on : throw new AutomationCLI.Failure($"must be true or false, got {Got()}");
            case Number number:
                var n = Integer();
                return number.Options.Contains(n) ? n : throw new AutomationCLI.Failure($"must be one of {Allowed}, got {n}");
            case Range range:
                return Bounded(range.Lowest, range.Highest);
            case Limited limit:
                if (Json.AsText(value) is { } word)
                    return word == limit.Or ? word : throw new AutomationCLI.Failure($"must be {Allowed}, got {Got()}");
                return Bounded(limit.Lowest, limit.Highest);
            case Choice choice:
                return Json.AsText(value) is { } option && choice.Options.Contains(option) ? option : throw new AutomationCLI.Failure($"must be one of {Allowed}, got {Got()}");
            case Date:
                return value is null ? null : Dates.ParseIso(Json.AsText(value)) is { } date ? date.Iso() : throw new AutomationCLI.Failure($"expected an ISO 8601 date or null, got {Got()}");
            case Free free:
                return Json.AsText(value) is { } text ? free.Accepts(text, context) : throw new AutomationCLI.Failure($"expected text, got {Got()}");
            case Names names:
                var selected = Strings().ToHashSet(StringComparer.Ordinal);
                if (selected.Except(names.Options).Order(StringComparer.Ordinal).FirstOrDefault() is { } bad)
                    throw new AutomationCLI.Failure($"unknown value {bad}; allowed: {string.Join(", ", names.Options)}");
                return Json.Array(names.Options.Where(selected.Contains));
            case Many many:
                var result = new List<string>();
                foreach (var item in Strings())
                {
                    var clean = many.Accepts(item, context);
                    if (!result.Any(x => Text.Same(x, clean))) result.Add(clean);
                }
                return Json.Array(result);
            case Map map:
                if (value is not JsonObject obj) throw new AutomationCLI.Failure($"expected a JSON object, got {Got()}");
                var entries = new JsonObject();
                foreach (var (key, entry) in obj.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    var name = map.Key(key, context);
                    try { entries[name] = map.Value.Check(entry, context); }
                    catch (AutomationCLI.Failure e) { throw new AutomationCLI.Failure($"{key}: {e.Message}"); }
                }
                return entries;
            case Targets:
                if (value is not JsonArray targets || targets.Any(x => x is not JsonObject))
                    throw new AutomationCLI.Failure($"expected a JSON list of objects, got {Got()}");
                if (targets.Count is < 1 or > LaunchTarget.MaxCount)
                    throw new AutomationCLI.Failure($"needs 1 to {LaunchTarget.MaxCount} targets, got {targets.Count}");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                return Json.Array(targets.Cast<JsonObject>().Select(x => Target(x, ids, context)));
            default:
                throw new InvalidOperationException();
        }

        int Bounded(int lowest, int highest)
        {
            var number = Integer();
            return number >= lowest && number <= highest ? number : throw new AutomationCLI.Failure($"must be {Allowed}, got {number}");
        }
    }

    private static JsonObject Target(JsonObject obj, HashSet<string> ids, SettingContext context)
    {
        if (obj.Select(x => x.Key).Except(["id", "name", "launcher", "customCommand"]).Order(StringComparer.Ordinal).FirstOrDefault() is { } extra)
            throw new AutomationCLI.Failure($"a target has no {extra}");
        if (Json.AsText(obj["id"]) is not { } id || !LaunchTarget.IsValidID(id) || id == "default")
            throw new AutomationCLI.Failure("a target id is a-z, 0-9 and -, at most 32 characters, not default");
        if (!ids.Add(id)) throw new AutomationCLI.Failure($"two targets with the id {id}");
        if (RawValue.Parse<Launcher>(Json.AsText(obj["launcher"])) is not { IsHere: true } launcher)
            throw new AutomationCLI.Failure($"target {id}: launcher must be one of {Launchers}");
        if (!context.Installed(launcher))
            throw new AutomationCLI.Failure($"target {id}: {launcher.Title} is not installed (pullping launchers)");
        foreach (var key in new[] { "name", "customCommand" })
            if (obj.ContainsKey(key) && Json.AsText(obj[key]) is null) throw new AutomationCLI.Failure($"target {id}: {key} must be text");
        var command = Json.AsText(obj["customCommand"]) ?? "";
        if ((launcher == Launcher.Custom) == (Text.Trim(command).Length == 0))
            throw new AutomationCLI.Failure(launcher == Launcher.Custom ? $"target {id}: launcher custom needs a customCommand" : $"target {id}: customCommand is for launcher custom");
        var name = PromptTemplate.Clean(Json.AsText(obj["name"]) ?? "", 40);
        return TargetJson(new(id, name.Length == 0 ? launcher.Title : name, launcher, command));
    }

    internal static JsonObject TargetJson(LaunchTarget target) =>
        Json.Object(("id", target.Id), ("name", target.Name), ("launcher", target.Launcher.Raw()), ("customCommand", target.Launcher == Launcher.Custom ? target.CustomCommand : null));

    internal JsonNode? Sorted(JsonNode? value) => (this, value) switch
    {
        (Names names, JsonArray list) when list.All(x => Json.AsText(x) is not null) => Json.Array(names.Options.Where(Json.Texts(list).Contains)),
        (Map map, JsonObject obj) => new JsonObject(obj.Select(e => KeyValuePair.Create(e.Key, map.Value.Sorted(e.Value)))),
        _ => Json.Copy(value),
    };

    internal bool Same(JsonNode? a, JsonNode? b) =>
        this is Many { Ordered: true } or Targets
            ? a is JsonArray x && b is JsonArray y && x.Count == y.Count && x.Zip(y).All(pair => JsonMerge.Same(pair.First, pair.Second))
            : JsonMerge.Same(a, b);
}

internal sealed partial record Setting
{
    private sealed class SettingsCatalog
    {
        private readonly List<(string Title, List<Setting> Settings)> sections = [];

        internal static ValueList<(string Title, ValueList<Setting> Settings)> Build()
        {
            var catalog = new SettingsCatalog();
            catalog.AccountsAndRepositories();
            catalog.Notifications();
            catalog.MenuBarAndPhone();
            catalog.General();
            catalog.Automations();
            return catalog.sections.Select(x => (x.Title, x.Settings.ToValueList())).ToValueList();
        }

        private void Section(string title) => sections.Add((Words.Pc(title), []));
        private void Add(string key, SettingType type, string help, string covers, Func<ConfigState, JsonNode?> read, Action<ConfigState, JsonNode?, SettingContext> write) =>
            sections[^1].Settings.Add(new(key, type, Words.Pc(help), [covers], read, write));

        private void App(string key, SettingType type, string help)
        {
            Add(key, type, help, $"AppSettings.{key}", state =>
            {
                var value = state.App[key];
                if (type is SettingType.Date) return Json.AsDouble(value) is { } seconds ? Dates.From2001(seconds).Iso() : null;
                if (key == "ntfyServer") return SafeServer(Json.AsText(value) ?? "");
                return type.Sorted(value);
            }, (state, value, _) =>
            {
                if (type is not SettingType.Date) state.App[key] = Json.Copy(value);
                else if (Dates.ParseIso(Json.AsText(value)) is { } date) state.App[key] = date.Since2001();
                else state.App.Remove(key);
            });
        }

        private void File(string key, string property, SettingType type, string help, Func<AutomationFile, JsonNode?> read, Action<AutomationFile, JsonNode?, SettingContext> write) =>
            Add(key, type, help, property, state => read(state.File), (state, value, context) => write(state.File, value, context));

        private void Handler(string key, string property, SettingType type, string help, Func<Automation, JsonNode?> read, Func<Automation, JsonNode?, Automation> write) =>
            File($"handler.{key}", $"Automation.{property}", type, help, file => read(file.Handler),
                (file, value, context) => file.Handler = write(file.Handler, value) with { Source = "cli", By = context.By });

        private void Own(string key, string defaultsKey, bool? fallback, string help) =>
            Add(key, new SettingType.Flag(), help, $"defaults.{defaultsKey}",
                state => state.Switches.Find(defaultsKey) is { } on ? on : fallback is { } standard ? standard : null,
                (state, value, _) => state.Switches = Json.AsFlag(value) is { } on ? state.Switches.SetItem(defaultsKey, on) : state.Switches.Remove(defaultsKey));

        private static SettingType.Rule Repo(bool wildcards) => (raw, _) =>
        {
            var (patterns, rejected) = IssueWatch.Parse(raw, wildcards);
            if (rejected.Count != 0 || patterns.Count != 1)
                throw new AutomationCLI.Failure($"bad repository {(raw.Length == 0 ? "\"\"" : raw)}: expected owner/name{(wildcards ? " or owner/*" : "")}");
            return patterns[0];
        };

        private static SettingType.Rule OneOf(ValueList<string> options) => (raw, _) =>
            options.Contains(raw) ? raw : throw new AutomationCLI.Failure($"unknown entry {raw}; allowed: {string.Join(", ", options)}");

        private static SettingType.Rule NotBlank(int max = int.MaxValue) => (raw, _) =>
        {
            if (Text.Trim(raw).Length == 0) throw new AutomationCLI.Failure("the text is empty");
            var count = Text.Count(raw);
            if (count > max) throw new AutomationCLI.Failure($"at most {max} characters, got {count}");
            return raw;
        };

        private static ValueList<string> WordsOf<T>(IEnumerable<T> values) where T : struct, Enum => values.Select(x => x.Raw()).ToValueList();
        private static ValueList<string> WordsOf<T>() where T : struct, Enum => WordsOf(RawValue.All<T>());
        private static ValueSet<T> NamesOf<T>(JsonNode? value) where T : struct, Enum =>
            Json.Texts(value).Select(RawValue.Parse<T>).OfType<T>().ToValueSet();
        private static SettingType.Range RangeOf((int Lowest, int Highest) range) => new(range.Lowest, range.Highest);
        private static SettingType.Free ExistingFolder { get; } = new("an existing folder", (raw, context) => context.Folder(raw));
        private static ValueList<string> UpdateKinds { get; } = WordsOf(UpdateRules.Choices);
        private static ValueList<string> PhoneKinds { get; } = WordsOf(RawValue.All<EventKind>().Where(x => x != EventKind.ReviewReminder));

        private void AccountsAndRepositories()
        {
            Section("Repositories");
            App("trackIssues", new SettingType.Flag(), "Track open issues you opened, are assigned to, are mentioned in or comment on.");
            App("watchOwnedIssues", new SettingType.Flag(), "Watch the repositories your accounts own: every open issue (with trackIssues), pull request (trackPullRequests) and discussion (trackDiscussions) there.");
            App("watchedIssueRepos", new SettingType.Many($"owner/name or owner/*, at most {IssueWatch.MaxRepos}", IssueWatch.MaxRepos, false, Repo(true)),
                "More repositories to watch, for the same three. pullping repos watch and unwatch change one at a time.");
            App("everythingRepos", new SettingType.Many("entries of watchedIssueRepos", IssueWatch.MaxRepos, false, Repo(true)),
                "The watched repositories at level Everything: every event ticked in their Updates checklist (updateKinds, updateKindsByRepo) alerts, not only new issues, pull requests and discussions. owner/name wins over owner/*. Bots stay quiet.");
            App("everythingInMine", new SettingType.Flag(), "The same level for the repositories your accounts own, with watchOwnedIssues. A repository in watchedIssueRepos follows its own level.");
            App("excludedIssueRepos", new SettingType.Many($"owner/name, at most {IssueWatch.MaxRepos}", IssueWatch.MaxRepos, false, Repo(false)),
                "Repositories left out of the watched ones.");
            App("trackPullRequests", new SettingType.Flag(), "Track every open pull request in the watched repositories, not only those that involve you, also with trackIssues off. Rules and Handle with Agent leave the ones you have no part in alone, unless they apply to watched.");
            App("trackDiscussions", new SettingType.Flag(), "Track GitHub Discussions in the same repositories as the watched issues, also with trackIssues off.");
            App("countBotIssues", new SettingType.Flag(), "Waiting for My Reply also lists issues in your own repositories that a bot opened and nobody answered.");
        }

        private void Notifications()
        {
            Section("Notifications");
            App("notificationsEnabled", new SettingType.Flag(), "The master switch: pop-ups, phone notifications and review reminders.");
            App("pausedUntil", new SettingType.Date(), "Everything stays quiet until then; null resumes.");
            App("autoHideSeconds", new SettingType.Number(AppSettings.AutoHideOptions), "Seconds a banner stays on screen.");
            App("playSound", new SettingType.Flag(), "A sound with each pop-up.");
            var reasons = WordsOf(RawValue.All<NeedReason>().Where(AppSettings.DefaultNeedStyles.ContainsKey));
            App("needStyles", new SettingType.Map($"reason ({string.Join(", ", reasons)})", OneOf(reasons), new SettingType.Choice(WordsOf<NotificationStyle>())),
                "How each reason notifies: a banner hides by itself, an alert stays. A reminder you set always stays.");
            App("updateKinds", new SettingType.Names(UpdateKinds),
                "The Updates checklist: what alerts though nobody waits for you, everywhere but the repositories in updateKindsByRepo. comment and the review kinds are for repositories at level Everything (everythingRepos): on your own items New comments tells you.");
            App("updateKindsByRepo", new SettingType.Map("owner/name or owner/*", Repo(true), new SettingType.Names(UpdateKinds)),
                "A checklist of its own for one repository or owner, used instead of updateKinds, never added to it. owner/name wins over owner/*; an empty list = no updates from there.");
            App("ignoreBots", new SettingType.Flag(), "Comments, reviews, mentions, new issues and CI results by bots stay quiet and start nothing.");
            App("reminderMinutes", new SettingType.Number(AppSettings.ReminderOptions), "Remind me every that many minutes of a review I owe; 0 = off.");
            Section("Pop-ups");
            var cases = WordsOf<PopupCase>();
            App("alertStyles", new SettingType.Map($"case ({string.Join(", ", cases)})", OneOf(cases), new SettingType.Choice(WordsOf(AlertStyle.PerCase))),
                "The look of each kind of pop-up; one not listed is an island.");
            App("groupRows", new SettingType.Choice(WordsOf<GroupRows>()), "Two or more updates in one pop-up: open a row on a click, or show all open.");
        }

        private void MenuBarAndPhone()
        {
            Section("Menu Bar");
            Own("app.menuBarIcon", DefaultsKey.ShowMenuBarIcon, true, "Show PullPing in the menu bar. Off: opening the app again shows its window.");
            App("badgeMode", new SettingType.Choice(WordsOf<BadgeMode>()), "The number beside the icon: items that need me, all unread ones, or none.");
            App("badgeReasons", new SettingType.Names(WordsOf(RawValue.All<NeedReason>().Where(Attention.Counted.Contains))),
                $"With badgeMode needsMe: the reasons that count. \"{NeedReason.Reminder.Raw()}\" always counts.");
            App("menuBarDot", new SettingType.Flag(), "A dot on the icon while something is new.");
            Section("Phone");
            App("ntfyServer", new SettingType.Free("an http or https address without a user name or password", (raw, _) =>
            {
                if (TryServer(raw, out var uri) && !HasUserInfo(uri) && !raw.Contains('?') && !raw.Contains('#')) return raw;
                throw new AutomationCLI.Failure("not an http or https address, or one with a user name, password or query");
            }), "The ntfy server phone notifications go to.");
            App("ntfyTopic", new SettingType.Free("letters, digits, - and _, at most 64; empty = phone notifications off", (raw, _) =>
            {
                if (TopicForm.IsMatch(raw)) return raw;
                throw new AutomationCLI.Failure("only letters, digits, - and _, at most 64");
            }), "The ntfy topic. On a public server it is the password, so list shortens it and an export leaves it out.");
            App("phoneMine", new SettingType.Names(PhoneKinds), "Events sent to the phone for items you opened.");
            App("phoneOthers", new SettingType.Names(PhoneKinds), "Events sent to the phone for everyone else's items.");
        }

        private static readonly Regex TopicForm = new(@"\A[A-Za-z0-9_-]{0,64}\z", RegexOptions.CultureInvariant);

        private static bool TryServer(string raw, out Uri uri)
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" && parsed.Host.Length > 0 &&
                raw.StartsWith(parsed.Scheme + "://", StringComparison.OrdinalIgnoreCase) && !raw.Contains('\\'))
            {
                uri = parsed;
                return true;
            }
            uri = null!;
            return false;
        }

        private static bool HasUserInfo(Uri uri)
        {
            var address = uri.OriginalString[(uri.Scheme.Length + 3)..];
            var end = address.IndexOfAny(['/', '?', '#']);
            return (end == -1 ? address : address[..end]).Contains('@');
        }

        private static string SafeServer(string raw)
        {
            if (!TryServer(raw, out var uri)) return "";
            if (!HasUserInfo(uri) && !raw.Contains('?') && !raw.Contains('#')) return raw;
            return new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.GetLeftPart(UriPartial.Path);
        }

        private void General()
        {
            Section("General and Shortcuts");
            App("pollIntervalMinutes", new SettingType.Number(AppSettings.PollIntervalOptions), "Check GitHub every that many minutes.");
            Own(OpenAtLogin, DefaultsKey.OpenAtLogin, null, "Open PullPing when you log in. The app does it itself: at once when it runs, else at its next launch; null = it has not said yet.");
            App("inboxLayout", new SettingType.Choice(WordsOf<InboxLayout>()), "All accounts together and then each one, or each account on its own.");
            App("markReadSeconds", new SettingType.Number(AppSettings.MarkReadOptions), "Seconds a selected row stays unread; -1 = never marked by itself.");
            App("retentionDays", new SettingType.Number(AppSettings.RetentionOptions), "Days merged and closed items stay listed.");
            App("activityDays", new SettingType.Number(AppSettings.ActivityOptions), "Days the activity log keeps.");
            App("singleKeyShortcuts", new SettingType.Flag(), "O, U, M, D and R without Ctrl in a focused list.");
        }

        private void Automations()
        {
            Section("Automations");
            File("automations.enabled", "AutomationFile.enabled", new SettingType.Flag(), "Run Automations: off, no rule, hook or button starts an agent.",
                file => file.Enabled, (file, value, _) => file.Enabled = Json.Flag(value));
            File("automations.focus", "AutomationFile.autoFocus", new SettingType.Choice(WordsOf<OpenFocus>()),
                "Whether a run that starts on its own comes to the front (show) or opens behind (keep).", file => file.AutoFocus.Raw(),
                (file, value, _) => file.AutoFocus = Json.Word<OpenFocus>(value));
            File("automations.folders", "RepoFolders.roots", new SettingType.Many("existing folders, searched in this order", int.MaxValue, true, ExistingFolder.Accepts),
                "Where your clones are ({repo_dir}).", file => Json.Array(file.RepoFolders.Roots),
                (file, value, _) => file.RepoFolders = file.RepoFolders with { Roots = Json.Texts(value) });
            File("automations.fallback", "RepoFolders.fallback", ExistingFolder, "The folder for a repository that is not cloned.",
                file => file.RepoFolders.Fallback, (file, value, _) => file.RepoFolders = file.RepoFolders with { Fallback = Json.Text(value) });
            File("automations.repos", "RepoFolders.overrides", new SettingType.Map("owner/name", Repo(false), ExistingFolder),
                "One repository's folder, used instead of the lookup.", file => Json.Map(file.RepoFolders.Overrides, x => x),
                (file, value, _) => file.RepoFolders = file.RepoFolders with { Overrides = Json.Map(value, Json.Text) });
            File("targets", "AutomationFile.targets", new SettingType.Targets(), "Open With: where agent sessions open; the first is the default. pullping targets changes one at a time.",
                file => Json.Array(file.Targets.Select(SettingType.TargetJson)), WriteTargets);
            var prompts = WordsOf<Scenario>().AddRange(AutomationFile.PromptNotes.Select(x => x.Key)).Add("summarize");
            File("prompts", "AutomationFile.scenarioPrompts", new SettingType.Map($"scenario ({string.Join(", ", prompts)})", OneOf(prompts),
                new SettingType.Free($"text, at most {ScenarioText.MaxTaskLength} characters", NotBlank(ScenarioText.MaxTaskLength))),
                "Your own task texts; one not listed is the built-in (pullping prompts show <scenario>).",
                file => Json.Map(file.ScenarioPrompts, x => x), (file, value, _) => file.ScenarioPrompts = Json.Map(value, Json.Text));
            Section("Limits");
            foreach (var limit in RawValue.All<Limit>())
            {
                var range = limit.Range;
                var help = limit.Help + (limit.IsShared ? "" : $" The default: rule edit {(Limits.OfHook.Contains(limit) ? "and hook edit " : "")}--{limit.Option} gives one its own number.");
                File($"limits.{limit.Raw()}", "AutomationFile.limits",
                    limit == Limit.MaxRunsPerPR ? new SettingType.Limited(range.Lowest, range.Highest, "none") : RangeOf(range), help,
                    file => file.LimitOf(limit) is var n && n >= Limits.None ? (JsonNode?)"none" : n,
                    (file, value, _) => file.SetLimit(limit, Json.AsText(value) == "none" ? Limits.None : Json.AsInt(value)));
            }
            App("autoRunsPerPoll", RangeOf(AppSettings.AutoRunsPerPollRange), "Automatic runs started per check at most; the rest wait for the next ones. For all rules: they share one check.");
            Section("Handle with Agent");
            Handler("enabled", "enabled", new SettingType.Flag(), "The Handle with Agent button on notifications.",
                h => h.Enabled, (h, value) => h with { Enabled = Json.Flag(value) });
            var kinds = AutomationCLI.Kinds;
            Handler("kinds", "kinds", new SettingType.Names(["all", .. WordsOf(kinds)]), "The notifications that show it.",
                h => h.Kinds.Count == 0 ? new JsonArray("all") : Json.Array(WordsOf(kinds.Where(h.Kinds.Contains))),
                (h, value) => h with { Kinds = NamesOf<EventKind>(value) });
            var targets = RawValue.All<AutomationTarget>();
            Handler("appliesTo", "appliesTo", new SettingType.Names(WordsOf(targets)),
                "The items it is for: involved = pull requests that involve you; watched = the ones you only watch. watched and discussions are off until you add them.",
                h => Json.Array(WordsOf(targets.Where(h.AppliesTo.Contains))), (h, value) => h with { AppliesTo = NamesOf<AutomationTarget>(value) });
            Handler("agent", "agent", new SettingType.Choice(WordsOf<AgentKind>()), "The agent it starts.",
                h => h.Agent.Raw(), (h, value) => h with { Agent = Json.Word<AgentKind>(value) });
            Handler("command", "agentCommand", new SettingType.Free("a Windows program (.exe); empty = the agent's own name", (raw, _) => raw), "Runs instead of claude or codex.",
                h => h.AgentCommand, (h, value) => h with { AgentCommand = Json.Text(value) });
            Handler("cwd", "workingDirectory", new SettingType.Free("an existing folder, or a path with placeholders such as {repo_dir}", (raw, context) => context.WorkingDirectory(raw)),
                "Where it starts.", h => h.WorkingDirectory, (h, value) => h with { WorkingDirectory = Json.Text(value) });
            Handler("prompt", "prompt", new SettingType.Free("text; {task} is the scenario's task", NotBlank()), "The whole prompt (placeholders: pullping rule --help).",
                h => h.Prompt, (h, value) => h with { Prompt = Json.Text(value) });
            foreach (var limit in Limits.OfHandler)
            {
                var word = limit == Limit.MaxRunsPerPR ? "none" : "default";
                var range = limit.Range;
                Handler($"limits.{limit.Raw()}", "limits", new SettingType.Limited(range.Lowest, range.Highest, word),
                    limit == Limit.MaxRunsPerPR ? "Clicks on one pull request that may start or resume an agent; none = no limit." : limit.Help + $" default = limits.{limit.Raw()}.",
                    h => h.Own(limit) is { } n && n < Limits.None ? (JsonNode?)n : word, (h, value) => h.WithOwn(limit, Json.AsInt(value)));
            }
            File("handler.findSessions", "AutomationFile.findSessions", new SettingType.Flag(),
                "With no linked session, look through the agent transcripts on this Mac for an earlier one. Ask the user first.",
                file => file.FindSessions, (file, value, _) => file.FindSessions = Json.Flag(value));
            Section("Linked Sessions");
            App("sessionCleanup", new SettingType.Flag(), "Drop the session links of finished pull requests and issues once a day.");
            App("sessionCleanupDays", new SettingType.Number(AppSettings.SessionCleanupOptions), "That many days after the merge or close.");
            Section("Background Runs");
            File("background.enabled", "BackgroundSettings.enabled", new SettingType.Flag(),
                "Runs without a terminal that end in a draft. Ask the user first; the app shows a note when a command turns it on.",
                file => file.Background.Enabled, (file, value, context) =>
                {
                    var on = Json.Flag(value);
                    file.Background = file.Background with { Enabled = on, TurnedOnBy = on ? file.Background.Enabled ? file.Background.TurnedOnBy : context.By : null };
                });
            File("background.dailyCap", "BackgroundSettings.dailyCap", RangeOf(BackgroundSettings.DailyCapRange), "Background runs in 24 hours at most.",
                file => file.Background.DailyCap, (file, value, _) => file.Background = file.Background with { DailyCap = Json.Int(value) });
        }

        /// <summary>Keep provenance for unchanged targets and let rules fall back to the default if their target goes away.</summary>
        private static void WriteTargets(AutomationFile file, JsonNode? value, SettingContext context)
        {
            var old = file.Targets;
            file.Targets = Json.List(value, LaunchTarget.FromJson).Select(target =>
            {
                var was = old.FirstOrDefault(x => x.Id == target.Id);
                return was is not null && JsonMerge.Same(SettingType.TargetJson(was), SettingType.TargetJson(target))
                    ? was : target with { Source = "cli", By = context.By };
            }).ToValueList();
            var present = file.Targets.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
            var removed = old.Select(x => x.Id).Where(x => !present.Contains(x)).ToHashSet(StringComparer.Ordinal);
            file.Automations = file.Automations.Select(a => a.Target is { } id && removed.Contains(id) ? a with { Target = null } : a).ToValueList();
        }
    }
}

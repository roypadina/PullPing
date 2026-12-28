using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public abstract class SettingsCase : IDisposable
{
    private protected TestFolder Dir { get; } = new();
    private protected Prefs Prefs { get; set; } = Prefs.Memory();
    private protected AutomationStore Store { get; set; }
    private protected Dictionary<string, string> Env => Dir.Env(("PULLPING_REQUESTS", Dir["requests"]), ("PWD", Dir.Path));

    protected SettingsCase()
    {
        Dir.Folder("clones");
        Store = new(Dir["automations.json"], repair: false);
    }

    public void Dispose() => Dir.Dispose();

    private protected CliResult Run(params string[] line) => Run(line, _ => true);
    private protected CliResult Run(string[] line, Func<Launcher, bool> installed) =>
        AutomationCLI.Run(["settings", ..line], Store, Env, T0, installed: installed, prefs: Prefs);
    private protected AppSettings Saved => Prefs.Settings;
    private protected JsonObject Flat => Json.TryParse(System.Text.Encoding.UTF8.GetBytes(Run("list", "--json").Output)) as JsonObject ?? [];

    private protected Dictionary<string, string> Samples
    {
        get
        {
            var samples = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["trackIssues"] = "false", ["watchOwnedIssues"] = "false", ["watchedIssueRepos"] = "octo-org/widgets,octo-org/*",
                ["excludedIssueRepos"] = "octo-org/legacy", ["everythingRepos"] = "octo-org/widgets", ["everythingInMine"] = "true",
                ["trackDiscussions"] = "true", ["trackPullRequests"] = "true", ["countBotIssues"] = "true", ["notificationsEnabled"] = "false",
                ["pausedUntil"] = Iso(T0), ["autoHideSeconds"] = "12", ["playSound"] = "false", ["needStyles"] = """{"mentioned":"off"}""",
                ["updateKinds"] = "merged,closed", ["updateKindsByRepo"] = """{"octo-org/widgets":["merged"],"octo-org/*":[]}""",
                ["ignoreBots"] = "true", ["reminderMinutes"] = "0", ["alertStyles"] = """{"review":"capsule"}""", ["groupRows"] = "alwaysExpanded",
                ["app.menuBarIcon"] = "false", ["badgeMode"] = "allUnread", ["badgeReasons"] = "to review", ["menuBarDot"] = "false",
                ["ntfyServer"] = "https://ntfy.example.org", ["ntfyTopic"] = "team-prs", ["phoneMine"] = "merged", ["phoneOthers"] = "reviewRequested,mentioned",
                ["pollIntervalMinutes"] = "5", ["app.openAtLogin"] = "true", ["inboxLayout"] = "perAccount", ["markReadSeconds"] = "-1",
                ["retentionDays"] = "7", ["activityDays"] = "90", ["singleKeyShortcuts"] = "false",
                ["automations.enabled"] = "false", ["automations.focus"] = "show",
                ["autoRunsPerPoll"] = "5", ["automations.folders"] = $"~/clones,{Dir.Path}", ["automations.fallback"] = "~/clones",
                ["automations.repos"] = """{"octo-org/widgets":"~/clones"}""",
                ["targets"] = """[{"id":"mine","name":"Mine","launcher":"custom","customCommand":"wt.exe {script}"},{"id":"console","launcher":"console"}]""",
                ["prompts"] = """{"review":"Be brief."}""", ["handler.enabled"] = "true", ["handler.kinds"] = "ciFailed,comment",
                ["handler.appliesTo"] = "discussions,issues", ["handler.agent"] = "codex", ["handler.command"] = "my-codex", ["handler.cwd"] = "{main_dir}",
                ["handler.prompt"] = "Look at {pr_url}.\n{task}", ["handler.findSessions"] = "true", ["sessionCleanup"] = "false",
                ["sessionCleanupDays"] = "30", ["background.enabled"] = "true", ["background.dailyCap"] = "7", ["handler.limits.maxRunsPerPR"] = "6",
                ["handler.limits.hoursWaiting"] = "5", ["handler.limits.backgroundMinutes"] = "4",
            };
            foreach (var limit in RawValue.All<Limit>())
                samples[$"limits.{limit.Raw()}"] = limit == Limit.MaxRunsPerPR ? "none" : "7";
            return samples;
        }
    }

    private protected void SetEverything()
    {
        var samples = Samples;
        foreach (var setting in Setting.All)
        {
            var result = Run("set", setting.Key, samples.GetValueOrDefault(setting.Key, ""));
            Assert.True(result.Status == 0, $"{setting.Key}: {result.Error}");
        }
        Prefs.Set(DefaultsKey.OpenAtLogin, true);
    }
}

public sealed class SettingsCatalogTests : SettingsCase
{
    private void Refused(string[] line, string says, int status = 1)
    {
        var before = Flat;
        var bytes = Files.Read(Store.File!);
        var result = Run(line);
        Assert.True(result.Status == status, $"{result.Status}: {result.Output}\n{result.Error}");
        Assert.Contains(says, result.Error);
        Assert.True(JsonMerge.Same(before, Flat));
        Assert.Equal(bytes, Files.Read(Store.File!));
    }

    [Fact]
    public void TestEveryKeyRoundTripsThroughGetExportResetAndImport()
    {
        Assert.Equal(Setting.All.Select(s => s.Key).ToValueSet(), Samples.Keys.ToValueSet());
        var defaults = Flat;
        foreach (var setting in Setting.All)
        {
            Assert.True(defaults.ContainsKey(setting.Key), setting.Key);
            Assert.True(setting.Type.Same(setting.DefaultValue, defaults[setting.Key]) || setting.Key == "app.openAtLogin", setting.Key);
        }
        SetEverything();
        var set = Flat;
        foreach (var setting in Setting.All)
        {
            Assert.True(set.ContainsKey(setting.Key), setting.Key);
            Assert.False(setting.Type.Same(set[setting.Key], setting.DefaultValue), setting.Key);
            var got = Run("get", setting.Key, "--json");
            Assert.Equal(0, got.Status);
            if (setting.Key == "ntfyTopic")
            {
                Assert.Equal("\"team-…\"", got.Output);  // never shown whole, so there is nothing to put back
                continue;
            }
            var put = Run("set", setting.Key, got.Output);
            Assert.True(put.Status == 0, $"{setting.Key}: {put.Error}");
            Assert.True(JsonMerge.Same(set, Flat), setting.Key);
        }
        var file = Dir["copy.json"];
        Assert.Equal(0, Run("export", file).Status);
        Assert.Equal("no changes", Run("import", file).Output);
        Assert.Equal(0, Run("reset", "--all", "--yes").Status);
        Prefs.Set(DefaultsKey.OpenAtLogin, false);
        var reset = Flat;
        foreach (var setting in Setting.All)
        {
            Assert.True(reset.ContainsKey(setting.Key), setting.Key);
            Assert.True(setting.Type.Same(setting.DefaultValue, reset[setting.Key]), $"{setting.Key}: {reset[setting.Key]}");
        }
        Assert.Equal("no changes", Run("reset", "--all", "--yes").Output);

        var back = Run("import", file);
        Assert.True(back.Status == 0, back.Error);
        Prefs.Set(DefaultsKey.OpenAtLogin, true);
        var expected = Json.Object(Json.Copy(set));
        // What a file does not carry to another computer, and what it does not switch on.
        foreach (var key in SettingsImportTests.NotTaken) expected[key] = Json.Copy(Setting.ByKey[key].DefaultValue);
        Assert.True(JsonMerge.Same(expected, Flat));
        Assert.Equal(Setting.All.Count - SettingsImportTests.NotTaken.Length, back.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal("no changes", Run("import", file).Output);
    }

    [Fact]
    public void TestListsAreReadableAndTheFlatJSONKeepsItsShape()
    {
        Run("set", "updateKinds", "merged");
        var list = Run("list").Output;
        foreach (var setting in Setting.All)
            Assert.Contains($" {setting.Key} = ", list);
        Assert.Contains($"""
            * updateKinds = ["merged"]
                  {Setting.ByKey["updateKinds"].Help}
                  default: ["discussionOpened"
            """, list);
        Assert.Contains("Not here:", list);
        Assert.Contains("  ignoreBots = false\n", list);
        var flat = Flat;
        Assert.Equal(3, Json.Int(flat["pollIntervalMinutes"]));
        Assert.Equal((ValueList<string>)["merged"], Json.Texts(flat["updateKinds"]));
        Assert.True(flat.ContainsKey("pausedUntil"));
        Assert.Null(flat["pausedUntil"]);

        var all = Json.Object(Json.Parse(Run("describe", "--json").Output));
        Assert.Equal(Setting.All.Select(s => s.Key).ToValueSet(), all.Select(x => x.Key).ToValueSet());
        Assert.All(all.Select(pair => pair.Value), value =>
        {
            var obj = Json.Object(value);
            Assert.Equal((ValueSet<string>)["value", "default", "allowed", "type", "help"], obj.Select(x => x.Key).ToValueSet());
            Assert.NotEmpty(Json.Text(obj["help"]));
        });
        Assert.Equal(UpdateRules.Choices.Select(k => k.Raw()), Json.Texts(all["updateKinds"]?["allowed"]));
        Assert.Equal(AppSettings.ReminderOptions, Json.List(all["reminderMinutes"]?["allowed"], Json.Int));
        Assert.True(JsonMerge.Same(Json.Object(("min", 1), ("max", 1000)), all["background.dailyCap"]?["allowed"]));
        Assert.Equal($"  ignoreBots = false\n      {Setting.ByKey["ignoreBots"].Help}\n      allowed: true or false", Run("describe", "ignoreBots").Output);
        foreach (var setting in Setting.All)
            Assert.True(Text.Count(setting.Help) < 260, setting.Key);
    }

    [Fact]
    public void TestRefusalsSayWhyAndChangeNothing()
    {
        SetEverything();
        Refused(["set", "ignorBots", "true"], "no setting ignorBots; did you mean ignoreBots?");
        Refused(["get", "menuBarIcon"], "did you mean app.menuBarIcon?");
        Refused(["set", "zzzzzzzzzzzz", "1"], "no setting zzzzzzzzzzzz (pullping settings list)");
        Refused(["set", "ignoreBots", "1"], "ignoreBots: must be true or false, got 1; nothing changed");
        Refused(["set", "pollIntervalMinutes", "true"], "expected a number");
        Refused(["set", "pollIntervalMinutes", "4"], "must be one of 1, 2, 3, 5, 10, 15");
        Refused(["set", "background.dailyCap", "1001"], "must be 1 to 1000, got 1001");
        Refused(["set", "badgeMode", "some"], "must be one of needsMe, allUnread, off");
        Refused(["set", "updateKinds", "merged,mentioned"], "unknown value mentioned; allowed: discussionOpened, pullOpened, comment");
        Refused(["set", "updateKinds", "[1]"], "expected a list of text");
        Refused(["set", "updateKinds", "--add", "merge"], "unknown value merge");
        Refused(["set", "updateKinds", "--remove", "merge"], "unknown value merge");
        Refused(["set", "watchedIssueRepos", "octo-org"], "bad repository octo-org: expected owner/name or owner/*");
        Refused(["set", "excludedIssueRepos", "octo-org/*"], "bad repository octo-org/*: expected owner/name");
        Refused(["set", "watchedIssueRepos", string.Join(",", Enumerable.Range(0, 21).Select(i => $"octo-org/r{i}"))], "at most 20 entries, got 21");
        Refused(["set", "watchedIssueRepos", "--add", string.Join(",", Enumerable.Range(0, 19).Select(i => $"octo-org/r{i}"))], "at most 20 entries, got 21");
        Refused(["set", "updateKindsByRepo", """{"octo-org":["merged"]}"""], "bad repository octo-org");
        Refused(["set", "updateKindsByRepo", """{"octo-org/widgets":["mentioned"]}""", "--merge"], "octo-org/widgets: unknown value mentioned");
        Refused(["set", "updateKindsByRepo", "merged"], "expected a JSON object");
        Refused(["set", "needStyles", """{"mentioned":"loud"}""", "--merge"], "mentioned: must be one of off, banner, alert");
        Refused(["set", "needStyles", """{"waiting for your reply":"alert"}""", "--merge"], "unknown entry waiting for your reply");
        Refused(["set", "alertStyles", """{"review":"digest"}"""], "must be one of hairline, capsule, island");
        foreach (var bad in new[] { "ntfy.sh", "ftp://ntfy.sh", "https://", "https://me:secret@ntfy.example.org" })
            Refused(["set", "ntfyServer", bad], "not an http or https address");
        Refused(["set", "ntfyTopic", "two words"], "only letters, digits");
        Refused(["set", "pausedUntil", "soon"], "ISO 8601");
        Refused(["set", "automations.folders", "--add", Dir["nowhere", "at", "all"]], "not an existing folder");
        Refused(["set", "handler.kinds", "[]"], "needs at least one kind, or all");
        Refused(["set", "handler.appliesTo", "[]"], "needs at least one of involved, watched, issues, discussions");
        Refused(["set", "handler.prompt", " "], "the text is empty");
        Refused(["set", "prompts", """{"review":""}""", "--merge"], "review: the text is empty");
        Refused(["set", "prompts", "--remove", "reviews"], "unknown entry reviews");
        Refused(["set", "targets", "[]"], "needs 1 to 5 targets");
        Refused(["set", "targets", """[{"id":"a","launcher":"console"},{"id":"a","launcher":"console"}]"""], "two targets with the id a");
        Refused(["set", "targets", """[{"id":"a","launcher":"custom"}]"""], "needs a customCommand");
        Refused(["set", "targets", """[{"id":"a","launcher":"console","reuse":true}]"""], "a target has no reuse");
        Refused(["reset", "--all"], "add --yes", status: 2);
        Refused(["set", "ignoreBots", "--add", "x"], "--add needs a list setting", status: 2);
        Refused(["set", "updateKinds", "merged", "--add", "closed"], "not both", status: 2);
        Assert.Contains("Windows Terminal is not installed", Run(["set", "targets", """[{"id":"g","launcher":"windowsTerminal"}]"""],
            installed: launcher => launcher != Launcher.WindowsTerminal).Error);
    }

    [Fact]
    public void TestALevelNeedsItsRepository()
    {
        Refused(["set", "everythingRepos", "octo-org/widgets"],
            "octo-org/widgets is not in watchedIssueRepos (pullping repos watch octo-org/widgets --everything does both)");
        Run("set", "watchedIssueRepos", "octo-org/widgets,octo-org/*");
        Assert.Equal("""everythingRepos = ["octo-org/widgets"]""", Run("set", "everythingRepos", "Octo-Org/Widgets").Output);
        Assert.Equal("""
            watchedIssueRepos = ["octo-org/*"]
            everythingRepos: ["octo-org/widgets"] → []
            """, Run("set", "watchedIssueRepos", "--remove", "octo-org/widgets").Output);
        Run("set", "watchedIssueRepos", "--add", "octo-org/widgets");
        Assert.Empty(Saved.EverythingRepos);
    }

    [Fact]
    public void TestListsAndObjectsChangeInPart()
    {
        Assert.Equal("""updateKinds = ["merged","closed"]""", Run("set", "updateKinds", "closed, merged").Output);
        Assert.Equal("""updateKinds = ["comment","merged"]""", Run("set", "updateKinds", "--add", "comment,merged", "--remove", "closed").Output);
        Assert.Equal(0, Run("set", "updateKinds", "--remove", "answered").Status);
        Assert.Equal("updateKinds = []", Run("set", "updateKinds", "").Output);
        Assert.Equal(0, Run("set", "updateKindsByRepo", """{"Octo-Org/Widgets":["merged"],"octo-org/*":[]}""", "--merge").Status);
        Assert.Equal(0, Run("set", "updateKindsByRepo", """{"octo-org/WIDGETS":["closed"]}""", "--merge").Status);
        Assert.Equal(ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/widgets", [EventKind.Closed]), ("octo-org/*", [])), Saved.UpdateKindsByRepo);
        Assert.Equal(0, Run("set", "updateKindsByRepo", "--remove", "Octo-Org/Widgets").Status);
        Assert.Equal(ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/*", [])), Saved.UpdateKindsByRepo);
        Run("set", "watchedIssueRepos", "Octo-Org/Widgets");
        Assert.Equal("""watchedIssueRepos = ["octo-org/widgets","octo-org/api"]""", Run("set", "watchedIssueRepos", "--add", "octo-org/widgets,octo-org/api").Output);
        Assert.Equal("""handler.kinds = ["all"]""", Run("set", "handler.kinds", "all").Output);
        Assert.Empty(Store.Load().Handler.Kinds);
        Run("set", "handler.kinds", "--remove", "merged");
        Assert.Equal(AutomationCLI.Kinds.Where(k => k != EventKind.Merged).ToValueSet(), Store.Load().Handler.Kinds);
        Assert.Equal("""badgeReasons = ["to review","reminder due"]""", Run("set", "badgeReasons", "to review").Output);
        Run("set", "automations.folders", $"{Dir.Path},~/clones");
        Assert.Equal(0, Run("set", "automations.folders", $"~/clones,{Dir.Path}").Status);
        Assert.Equal((ValueList<string>)["~/clones", Dir.Path], Store.Load().RepoFolders.Roots);
        Run("set", "handler.command", "42");
        Assert.Equal("42", Store.Load().Handler.AgentCommand);
    }

    [Fact]
    public void TestTheOtherCommandsAndSettingsAgree()
    {
        void Other(params string[] line)
        {
            var result = AutomationCLI.Run(line, Store, Env, T0, prefs: Prefs);
            Assert.True(result.Status == 0, $"{string.Join(" ", line)}: {result.Error}");
        }
        Other("automations", "off");
        Other("automations", "focus", "show");
        Other("automations", "folders", "add", Dir.Path);
        Other("handler", "set", "--on", "comment", "--find-sessions", "on");
        Other("background", "set", "--daily-cap", "9");
        Other("prompts", "set", "review", "--text", "Short.");
        Other("repos", "exclude", "Octo-Org/Legacy");
        var flat = Flat;
        Assert.False(Json.Flag(flat["automations.enabled"]));
        Assert.Equal("show", Json.Text(flat["automations.focus"]));
        Assert.Equal((ValueList<string>)["~/Code", Dir.Path], Json.Texts(flat["automations.folders"]));
        Assert.Equal((ValueList<string>)["comment"], Json.Texts(flat["handler.kinds"]));
        Assert.True(Json.Flag(flat["handler.findSessions"]));
        Assert.Equal(9, Json.Int(flat["background.dailyCap"]));
        Assert.True(JsonMerge.Same(Json.Object(("review", "Short.")), flat["prompts"]));
        Assert.Equal((ValueList<string>)["octo-org/legacy"], Json.Texts(flat["excludedIssueRepos"]));
    }

    [Fact]
    public void TestProvenanceAndTheAppsNotices()
    {
        Run("set", "handler.enabled", "true", "--by", "an agent");
        Assert.Equal(["cli", "an agent"], new[] { Store.Load().Handler.Source, Store.Load().Handler.By });
        Run("set", "background.enabled", "true", "--by", "an agent");
        Assert.Equal("an agent", Store.Load().Background.TurnedOnBy);
        Run("set", "background.enabled", "false");
        Assert.Null(Store.Load().Background.TurnedOnBy);
        Assert.Equal("app.openAtLogin = true (queued: PullPing does it at once, or at its next launch)", Run("set", "app.openAtLogin", "true").Output);
        Assert.Null(Prefs.Flag(DefaultsKey.OpenAtLogin));
        var queued = StateRequest.Pending(Dir["requests"]);
        Assert.Equal([StateRequest.Actions.OpenAtLogin], queued.Select(x => x.Request.Action));
        Assert.Equal(["on"], queued.Select(x => x.Request.Target));
        Assert.True(Prefs.Changed);
    }

    [Fact]
    public void TestRulesOfAGoneTargetUseTheDefault()
    {
        Run("set", "targets", Samples["targets"]);
        var rule = new Automation("CI", [EventKind.CiFailed], "{repo_dir}", createdAt: T0) { Target = "mine" };
        Store.Mutate(f => f.Automations = [rule]);
        var output = Run("set", "targets", """[{"id":"console","launcher":"console"}]""").Output;
        Assert.Null(Store.Load().Automations[0].Target);
        Assert.Contains("CI, target: \"mine\" → null", output);
    }

    [Fact]
    public void TestNoSecretInAnyOutput()
    {
        const string token = "ghp_FAKEtoken0123456789", topic = "private-topic-name";
        var account = new Account("alice") { TokenService = token };
        var settings = new AppSettings { NtfyTopic = topic, NtfyServer = $"https://me:{token}@ntfy.example.org" };
        Prefs = Prefs.Memory((DefaultsKey.Accounts, Json.Array([account.ToJson()])), (DefaultsKey.Settings, settings.ToJson()),
            ("ntfyToken", token), (Keychain.NtfyTokenService, token));
        Store.Mutate(f =>
        {
            var pr = new PRRef("octo-org/widgets", 1);
            f.Sessions = [new(pr, AgentKind.Claude, token, Dir.Path, T0, "cli", token)];
            f.Automations =
            [
                new Automation(token, [EventKind.Comment], Dir.Path, createdAt: T0) { Pr = pr },
                new Automation("R", [EventKind.Comment], Dir.Path, createdAt: T0) { By = token, SessionID = token },
            ];
            f.Handler = f.Handler with { By = token };
        });
        var file = Dir["copy.json"];
        CliResult[] outputs =
        [
            Run("list"), Run("list", "--json"), Run("describe"), Run("describe", "--json"), Run("export"),
            Run("export", file), Run("import", file, "--dry-run"), Run("get", "ntfyServer"), Run("reset", "--all", "--yes"), Run("path"),
            AutomationCLI.Run(["accounts", "list", "--json"], Store, Env, T0, prefs: Prefs),
        ];
        foreach (var output in outputs)
        {
            Assert.True(output.Status == 0, output.Error);
            foreach (var text in new[] { output.Output, output.Error })
            {
                Assert.DoesNotContain(token, text);
                Assert.DoesNotContain(topic, text);
            }
        }
        var exported = File.ReadAllText(file);
        Assert.DoesNotContain(token, exported);
        Assert.DoesNotContain(topic, exported);
        Assert.Contains("Left out: ntfyTopic", outputs[4].Error);
        Assert.Contains("leftOut", exported);
    }

    [Fact]
    public void TestAnAppSaveKeepsAnOutsideChangeOfEveryKey()
    {
        var keys = Setting.All.Where(s => s.Covers[0].StartsWith("AppSettings.", StringComparison.Ordinal)).Select(s => s.Key).ToArray();
        var samples = Samples;
        AppSettings With(string key, AppSettings settings)
        {
            var prefs = Prefs.Memory((DefaultsKey.Settings, settings.ToJson()));
            var result = AutomationCLI.Run(["settings", "set", key, samples[key]], Store, Env, T0, prefs: prefs);
            Assert.True(result.Status == 0, result.Error);
            return prefs.Settings;
        }
        foreach (var (mine, theirs) in keys.Zip(keys.Skip(1).Concat(keys.Take(1))))
        {
            var old = new AppSettings();
            if (mine == "everythingRepos" || theirs == "everythingRepos")
                old = old with { WatchedIssueRepos = ["octo-org/widgets"] };
            var app = With(mine, old);
            var disk = With(theirs, old);
            Prefs.Set(DefaultsKey.Settings, disk.ToJson());
            Prefs.Save(app, old);
            Assert.Equal(With(theirs, app), Prefs.Settings);
        }
    }

    [Fact]
    public void TestObjectsAndListsMergeByEntry()
    {
        var old = new AppSettings
        {
            UpdateKindsByRepo = ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/api", [EventKind.Merged]), ("octo-org/old", [EventKind.Merged])),
            WatchedIssueRepos = ["octo-org/a", "octo-org/b"],
        };
        var disk = old with
        {
            NeedStyles = old.NeedStyles.SetItem(NeedReason.Mentioned, NotificationStyle.Off).SetItem(NeedReason.Assigned, NotificationStyle.Off),
            UpdateKindsByRepo = old.UpdateKindsByRepo.SetItem("octo-org/widgets", [EventKind.Closed]).SetItem("octo-org/api", [EventKind.Merged, EventKind.Closed]),
            AlertStyles = ValueMap.Of((PopupCase.Review, AlertStyle.Capsule)),
            UpdateKinds = old.UpdateKinds.Add(EventKind.Labeled),
            WatchedIssueRepos = ["octo-org/b", "octo-org/c"],
        };
        var app = old with
        {
            NeedStyles = old.NeedStyles.SetItem(NeedReason.ToReview, NotificationStyle.Banner).SetItem(NeedReason.Assigned, NotificationStyle.Banner),
            UpdateKindsByRepo = old.UpdateKindsByRepo.SetItem("octo-org/api", [EventKind.Merged, EventKind.Reopened]).Remove("octo-org/old"),
            AlertStyles = ValueMap.Of((PopupCase.Fix, AlertStyle.Hairline)),
            UpdateKinds = old.UpdateKinds.Remove(EventKind.Merged),
            WatchedIssueRepos = ["octo-org/a", "octo-org/b", "octo-org/d"],
        };
        Prefs.Set(DefaultsKey.Settings, disk.ToJson());
        Prefs.Save(app, old);
        var result = Prefs.Settings;
        Assert.Equal([NotificationStyle.Off, NotificationStyle.Banner, NotificationStyle.Banner],
            new[] { result.NeedStyle(NeedReason.Mentioned), result.NeedStyle(NeedReason.ToReview), result.NeedStyle(NeedReason.Assigned) });
        Assert.Equal(ValueMap.Of<string, ValueSet<EventKind>>(("octo-org/widgets", [EventKind.Closed]),
            ("octo-org/api", [EventKind.Merged, EventKind.Closed, EventKind.Reopened])), result.UpdateKindsByRepo);
        Assert.Equal(ValueMap.Of((PopupCase.Review, AlertStyle.Capsule), (PopupCase.Fix, AlertStyle.Hairline)), result.AlertStyles);
        Assert.Equal(UpdateRules.Defaults.Add(EventKind.Labeled).Remove(EventKind.Merged), result.UpdateKinds);
        Assert.Equal((ValueList<string>)["octo-org/b", "octo-org/c", "octo-org/d"], result.WatchedIssueRepos);
        var account = new Account("alice");
        var off = account with { Enabled = false };
        var named = account with { Label = "Work" };
        Prefs.Set(DefaultsKey.Accounts, Json.Array([off.ToJson()]));
        Prefs.Save([named], [account]);
        Assert.Equal([false], Prefs.Accounts.Select(a => a.Enabled));
        Assert.Equal(["Work"], Prefs.Accounts.Select(a => a.Label));
    }

    [Fact]
    public void TestConcurrentWritersLoseNothing()
    {
        var settings = Dir["settings.json"];
        const int n = 12;
        Parallel.For(0, n * 3, i =>
        {
            var prefs = Prefs.File(settings);
            void Command(params string[] line)
            {
                var result = AutomationCLI.Run(line, new AutomationStore(Store.File, repair: false), Env, T0, prefs: prefs);
                Assert.True(result.Status == 0, result.Error);
            }
            switch (i % 3)
            {
                case 0:
                    Command("settings", "set", "updateKindsByRepo", $$"""{"octo-org/r{{i}}":["merged"]}""", "--merge");
                    break;
                case 1:
                    Command("settings", "set", "automations.repos", $$"""{"octo-org/r{{i}}":"~/clones"}""", "--merge");
                    break;
                default:
                    var old = new AppSettings();
                    prefs.Save(old with { UpdateKindsByRepo = old.UpdateKindsByRepo.SetItem($"octo-org/r{i}", [EventKind.Closed]) }, old);
                    break;
            }
        });
        Assert.Equal(n * 2, Prefs.File(settings).Settings.UpdateKindsByRepo.Count);
        Assert.Equal(n, Store.Load().RepoFolders.Overrides.Count);
    }

    private static readonly Dictionary<string, string> NotSettings = new(StringComparer.Ordinal)
    {
        ["AppSettings.showMenuBarIcon"] = "saved for a downgrade only: the live switch is app.menuBarIcon",
        ["AppSettings.styles"] = "saved for a downgrade only",
        ["AppSettings.otherStyles"] = "saved for a downgrade only",
        ["AutomationFile.version"] = "the file's format",
        ["AutomationFile.automations"] = "the rules (exported) and hooks: commands of their own",
        ["AutomationFile.runs"] = "history",
        ["AutomationFile.handler"] = "its fields: handler.*",
        ["AutomationFile.sessions"] = "links: pullping session",
        ["AutomationFile.repoFolders"] = "its fields: automations.folders, fallback, repos",
        ["AutomationFile.background"] = "its fields: background.*",
        ["AutomationFile.queuedRuns"] = "state",
        ["AutomationFile.waitingRuns"] = "state",
        ["AutomationFile.stackRuns"] = "state",
        ["AutomationFile.deliveries"] = "state",
        ["AutomationFile.limitNotices"] = "state",
        ["AutomationFile.failureNotices"] = "state",
        ["AutomationFile.heads"] = "state",
        ["Automation.id"] = "fixed on the handler",
        ["Automation.name"] = "fixed on the handler",
        ["Automation.createdAt"] = "fixed on the handler",
        ["Automation.scope"] = "the handler's button is on every item",
        ["Automation.repos"] = "the handler's button is on every item",
        ["Automation.actors"] = "the handler's button is on every item",
        ["Automation.myReview"] = "rules only",
        ["Automation.mode"] = "the handler never runs by itself",
        ["Automation.target"] = "the handler opens with the default target",
        ["Automation.launcher"] = "mirrors the target",
        ["Automation.customCommand"] = "mirrors the target",
        ["Automation.pr"] = "hooks only",
        ["Automation.sessionID"] = "a click picks the session",
        ["Automation.maxRunsPerPR"] = "rules and hooks only: a click's own is in handler.limits.*",
        ["Automation.defaults"] = "a copy of AutomationFile.limits in memory",
        ["Automation.expiresAt"] = "hooks only",
        ["Automation.source"] = "provenance",
        ["Automation.by"] = "provenance",
        ["Automation.autoNoticeAt"] = "state",
        ["Automation.background"] = "rules only",
        ["Automation.delayMinutes"] = "rules only: a click starts at once",
        ["Automation.focus"] = "a click picks it on the button",
        ["BackgroundSettings.turnedOnBy"] = "the app's notice",
        ["LaunchTarget.id"] = "in targets",
        ["LaunchTarget.name"] = "in targets",
        ["LaunchTarget.launcher"] = "in targets",
        ["LaunchTarget.customCommand"] = "in targets",
        ["LaunchTarget.source"] = "provenance",
        ["LaunchTarget.by"] = "provenance",
        ["defaults.settings"] = "the AppSettings themselves",
        ["defaults.accounts"] = "sign-in; pullping accounts switches them",
        ["defaults.didShowWelcome"] = "shown once",
        ["defaults.didShowWhatsNew070"] = "shown once",
        ["defaults.settingsTab"] = "where the user was",
        ["defaults.panelFilter"] = "where the user was",
        ["defaults.panelAccount"] = "where the user was",
        ["defaults.activitySeenAt"] = "what the user has seen",
        ["defaults.postConfirmedLogins"] = "the user's own confirmation, in the app only",
        ["defaults.guide.tourDue"] = "guide state",
        ["defaults.guide.tourSeenVersion"] = "guide state",
        ["defaults.guide.newsSeenVersion"] = "guide state",
        ["defaults.guide.newsFrom"] = "guide state",
        ["defaults.guide.autoOpenedAt"] = "guide state",
        ["defaults.usageDataEnabled"] = "the Mac app only",
        ["defaults.SUEnableAutomaticChecks"] = "the Mac app only",
        ["defaults.SUAutomaticallyUpdate"] = "the Mac app only",
        ["defaults.usageDataInstallID"] = "the report's random id",
        ["defaults.usageDataCounts"] = "counters",
        ["defaults.usageDataSentDay"] = "state",
        ["defaults.usageDataFirstSeen"] = "state",
        ["defaults.usageDataLastReport"] = "a copy of the last report",
        ["defaults.usageDataRunning"] = "state",
        ["defaults.supportInstallDate"] = "card state",
        ["defaults.supportUpdatesPinged"] = "card state",
        ["defaults.supportUpdatesQuiet"] = "card state",
        ["defaults.supportPRsMerged"] = "card state",
        ["defaults.supportAgentRuns"] = "card state",
        ["defaults.supportPrompt"] = "card state",
        ["defaults.feedbackPrompt"] = "card state",
        ["defaults.feedbackEndpoint"] = "a developer's override",
        ["defaults.SUSkippedVersion"] = "Sparkle's state",
        ["defaults.SUSkippedMajorVersion"] = "Sparkle's state",
        ["Automation.unknownKinds"] = "preserves stored values this version cannot read",
        ["Automation.unknownAppliesTo"] = "preserves stored values this version cannot read",
        ["Automation.unknownAgent"] = "preserves stored values this version cannot read",
        ["AutomationFile.unknownSessions"] = "preserves stored values this version cannot read",
        ["AutomationFile.unknownQueuedRuns"] = "preserves stored values this version cannot read",
        ["AutomationFile.unknownWaitingRuns"] = "preserves stored values this version cannot read",
        ["AutomationFile.unknownStackRuns"] = "preserves stored values this version cannot read",
        ["AutomationFile.unknownDeliveries"] = "preserves stored values this version cannot read",
    };

    private static string[] Missing(IEnumerable<string> names) => names.Except(Setting.All.SelectMany(s => s.Covers))
        .Except(NotSettings.Keys).Order(StringComparer.Ordinal).ToArray();

    // Read the declarations so the coverage test can find new fields without reflecting over the application.
    private static IEnumerable<string> Properties(string source, string type)
    {
        var declaration = Regex.Match(source, $@"^internal sealed (?:partial )?record {type}\b(?<parameters>[^\n]*)\n\{{(?<body>.*?)^\}}",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(declaration.Success, type);
        var properties = Regex.Matches(declaration.Groups["body"].Value, @"^    internal [^\n(]+? (\w+) \{ get\b[^\n]*\b(?:set|init)\b",
            RegexOptions.Multiline | RegexOptions.CultureInvariant).Select(m => m.Groups[1].Value);
        var parameters = Regex.Matches(declaration.Groups["parameters"].Value, @"\b\w+ (\w+)(?=\s*(?:,|=|\)))", RegexOptions.CultureInvariant)
            .Select(m => m.Groups[1].Value);
        return properties.Concat(parameters).Select(name => $"{type}.{char.ToLowerInvariant(name[0])}{name[1..]}");
    }

    private static IEnumerable<string> DefaultsKeys(string source)
    {
        string[] patterns = ["forKey: \"([^\"\\\\]+)\"", "@AppStorage\\(\"([^\"]+)\"",
            "static let \\w*[kK]ey = \"([^\"]+)\"", "\"(SU[A-Z]\\w+)\""];
        return patterns.SelectMany(pattern => Regex.Matches(source, pattern, RegexOptions.CultureInvariant))
            .Select(match => match.Groups[1].Value).Where(key => key != "supportPulse");
    }

    private static string Root([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", ".."));

    [Fact]
    public void TestEveryStoredPropertyAndDefaultsKeyIsASettingOrSaysWhyNot()
    {
        var root = Root();
        var windows = Path.Combine(root, "windows", "src", "Core");
        Assert.SkipUnless(Directory.Exists(windows), "The coverage check reads source declarations.");
        var types = new[]
        {
            ("Settings.cs", "AppSettings"), ("Automation.cs", "AutomationFile"), ("Automation.cs", "Automation"),
            ("Background.cs", "BackgroundSettings"), ("Automation.cs", "RepoFolders"), ("Automation.cs", "LaunchTarget"),
        };
        var names = types.SelectMany(entry => Properties(File.ReadAllText(Path.Combine(windows, entry.Item1)), entry.Item2))
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(names.Count > 90);

        var swift = Path.Combine(root, "Sources");
        foreach (var file in Directory.EnumerateFiles(Path.Combine(swift, "PullPing"), "*.swift"))
            names.UnionWith(DefaultsKeys(File.ReadAllText(file)).Select(key => $"defaults.{key}"));
        var core = File.ReadAllText(Path.Combine(windows, "Settings.cs"));
        var start = core.IndexOf("internal static class DefaultsKey", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var keys = Regex.Matches(core[start..], "internal const string \\w+ = \"([^\"]+)\"", RegexOptions.CultureInvariant);
        Assert.True(keys.Count > 8);
        names.UnionWith(keys.Select(match => $"defaults.{match.Groups[1].Value}"));
        var covered = Setting.All.SelectMany(s => s.Covers).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(Missing(names));
        Assert.Empty(covered.Union(NotSettings.Keys).Except(names));
        Assert.Empty(covered.Intersect(NotSettings.Keys));
        Assert.Equal(Setting.SwitchKeys.Select(key => $"defaults.{key}").ToValueSet(),
            covered.Where(key => key.StartsWith("defaults.", StringComparison.Ordinal)).ToValueSet());
    }

    [Fact]
    public void TestTheCheckCatchesAForgottenOne()
    {
        const string type = """
            internal sealed record AppSettings
            {
                internal bool IgnoreBots { get; init; }
                internal int BrandNew { get; init; }
            }
            """;
        Assert.Equal(["AppSettings.brandNew"], Missing(Properties(type, "AppSettings")));
        const string defaults = """@AppStorage("newSwitch") var a = true; UserDefaults.standard.bool(forKey: "otherSwitch"); private static let thirdKey = "third"; flag("SUNewThing")""";
        Assert.Equal(["defaults.SUNewThing", "defaults.newSwitch", "defaults.otherSwitch", "defaults.third"],
            Missing(DefaultsKeys(defaults).Select(key => $"defaults.{key}")));
    }
}

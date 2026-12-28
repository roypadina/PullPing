using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>Upgrade from 0.14.1 using settings, automation and state fixtures from that version's format.</summary>
public sealed class UpgradeQATests(ITestOutputHelper output) : SettingsCase
{
    private static readonly Account Account = new(Me, id: Guid.Parse("11111111-2222-3333-4444-555555555555"));
    private const string Token = "ghp_FAKEtoken0123456789", Topic = "qa-private-topic";

    private void Evidence(string name, string body) => output.WriteLine($"{name}\n{body}");

    private static readonly ValueSet<string> Keys014 =
    [
        "pollIntervalMinutes", "retentionDays", "reminderMinutes", "autoHideSeconds", "playSound", "notificationsEnabled", "showMenuBarIcon",
        "needStyles", "styles", "otherStyles", "inboxLayout", "badgeMode", "badgeReasons", "menuBarDot", "pausedUntil", "ntfyServer", "ntfyTopic",
        "phoneMine", "phoneOthers", "trackIssues", "watchOwnedIssues", "watchedIssueRepos", "excludedIssueRepos", "activityDays", "markReadSeconds",
        "singleKeyShortcuts", "alertStyles", "groupRows", "ignoreBots", "sessionCleanup", "sessionCleanupDays", "autoRunsPerPoll",
    ];

    [Fact]
    public void Test_V01_Every014SettingKeepsItsValueAndTheCountGainsOnlyWaitingForMyReply()
    {
        var data = Fixture.Read("v0141-settings");
        var old = Json.Object(Json.Parse(data));
        Assert.Equal(Keys014, old.Select(pair => pair.Key).ToValueSet());
        var defaults = new AppSettings().ToJson();
        foreach (var key in Keys014)
            Assert.False(JsonMerge.Same(old[key], defaults[key]), $"{key} is the default in the fixture");
        var first = AppSettings.FromJson(Json.Parse(data));
        var again = AppSettings.FromJson(Json.Parse(Json.Bytes(first.ToJson(), JsonStyle.Pretties)));
        Assert.Equal(first, again);
        var saved = again.ToJson();
        Evidence("given-v0141-settings.json", Encoding.UTF8.GetString(data));
        Evidence("then-decoded.json", Json.Write(saved, JsonStyle.Pretties));
        foreach (var key in Keys014.Where(key => key != "badgeReasons"))
            Assert.True(JsonMerge.Same(saved[key], old[key]), $"{key}: {saved[key]}");
        var oldReasons = Json.Texts(old["badgeReasons"]);
        Assert.Equal(oldReasons.Append(NeedReason.WaitingReply.Raw()).Order(StringComparer.Ordinal),
            again.BadgeReasons.Select(r => r.Raw()).Order(StringComparer.Ordinal));
        Assert.False(again.TrackDiscussions);
        Assert.False(again.CountBotIssues);
        Assert.Equal(new AppSettings().UpdateKinds, again.UpdateKinds);
        Assert.Empty(again.UpdateKindsByRepo);
        var off = again with { BadgeReasons = again.BadgeReasons.Remove(NeedReason.WaitingReply) };
        Assert.DoesNotContain(NeedReason.WaitingReply, AppSettings.FromJson(Json.Parse(Json.Bytes(off.ToJson(), JsonStyle.Pretties))).BadgeReasons);
    }

    private static Poller UpgradedPoll(StateStore state, FakeGitHub github, AppSettings settings, Dictionary<string, string> lastWords)
    {
        var transport = new FakeTransport(request =>
        {
            var (name, variables) = FakeTransport.Operation(request);
            if (name != "LastWords") return github.Reply(request);
            var ids = Json.Texts(variables["ids"]);
            var nodes = ids.Select(id => $$"""
                { "id": "{{id}}", "createdAt": "{{Iso(T0.Plus(-7200))}}", "author": { "__typename": "User", "login": "bob" }, "comments": { "totalCount": 1, "nodes": [ { "createdAt": "{{Iso(T0.Plus(-3600))}}", "author": { "__typename": "User", "login": "{{lastWords.GetValueOrDefault(id, "?")}}" } } ] } }
                """);
            var rate = $$""" "rateLimit": { "cost": 1, "remaining": 4000, "resetAt": "{{Iso(T0.Plus(3600))}}" } """;
            return FakeTransport.Reply(200, $$"""{ "data": { "nodes": [{{string.Join(",", nodes)}}], {{rate}} } }""");
        });
        return new Poller(transport, _ => "test-token", state, () => settings, clock: new Clock { Now = T0.Plus(180) });
    }

    private static FakeGitHub GitHub()
    {
        var github = new FakeGitHub();
        var comment = $$"""
            { "__typename": "IssueComment", "id": "IC_1", "createdAt": "{{Iso(T0.Plus(-600))}}", "url": null, "body": "Ready?", "author": { "login": "bob" } }
            """;
        github.Prs["PR_2"] = new(T0, PrNode("PR_2", 2, T0, author: "bob", requested: [Me], timeline: comment));
        foreach (var (id, number) in new[] { ("I_theirs", 3), ("I_mine", 4) })
            github.Prs[id] = new(T0, IssueNode(id, number, T0, author: "bob", repo: $"{Me}/tools"), Issue: true);
        github.Involved = ["PR_2"];
        github.Requested = ["PR_2"];
        github.Issues = ["I_theirs", "I_mine"];
        return github;
    }

    [Fact]
    public async Task Test_V03_A014StateFileReplaysNoEventAndWaitingForMyReplyRaisesTheCountOnceWithoutAlerting()
    {
        var state = new StateStore(Dir.Write(Fixture.Read("v0141-state"), "state.json"));
        Assert.NotEmpty(state.State.Prs);
        var reasons = Attention.Counted.Where(r => r != NeedReason.WaitingReply).Select(r => r.Raw());
        var settings = AppSettings.FromJson(Json.Object(("badgeReasons", Json.Array(reasons)),
            ("needStyles", Json.Object(("to review", "alert"))), ("trackIssues", true), ("watchOwnedIssues", true)));
        int Count() => Attention.BadgeCount(state.State.Prs.Values.ToArray(), (ValueSet<Guid>)[Account.Id], BadgeMode.NeedsMe, settings.BadgeReasons);
        var old = Count();
        var beforePoll = state.State.Prs.Values.Select(pr =>
            $"{pr.Id} (account {pr.AccountID.Upper()}, {Attention.BucketOf(pr)}, {Attention.NeedReasonOf(pr, settings.BadgeReasons)?.Raw() ?? "no need"})");
        Assert.True(old == 1, $"Only the requested review should count before polling. Count: {old}. Items: {string.Join(", ", beforePoll)}");
        var poller = UpgradedPoll(state, GitHub(), settings, new() { ["I_theirs"] = "carol", ["I_mine"] = Me });
        var first = await poller.PollAll([Account], PollReason.Timer);
        Assert.Equal(AccountStatus.Ok, first.Results.Find(Account.Id)?.Status);
        Assert.Equal(2, first.Results.Find(Account.Id)?.Stats.LastWords);
        var afterFirst = Count();
        var second = await poller.PollAll([Account], PollReason.Timer);
        var afterSecond = Count();
        NeedReason? Reason(string id) => state.State.Prs.Find(id) is { } pr ? Attention.NeedReasonOf(pr, settings.BadgeReasons) : null;
        var why = new[] { "I_theirs", "I_mine" }.Select(id => $"{id}={Reason(id)?.Raw() ?? "nil"}");
        Evidence("given-v0141-state.json", Fixture.Text("v0141-state"));
        Evidence("then-counts.txt", $"old={old} first={afterFirst} second={afterSecond}; events [{string.Join(", ", first.Events.Select(e => e.Id))}] [{string.Join(", ", second.Events.Select(e => e.Id))}]; {string.Join(", ", why)}");
        Assert.Empty(first.Events);
        Assert.Empty(second.Events);
        Assert.Equal(old + 1, afterFirst);
        Assert.Equal(afterFirst, afterSecond);
        Assert.Equal(NeedReason.WaitingReply, Reason("I_theirs"));
        Assert.Null(Reason("I_mine"));
        Assert.Equal(NotificationStyle.Off, settings.NeedStyle(NeedReason.WaitingReply));
        state.Save();
        Assert.False(Dir.Has("state.broken.json"));
    }

    [Fact]
    public void Test_V04_TheFirstSavesOverA014BlobKeepWhatTheAppAndTheCommandLineEachChanged()
    {
        var data = Fixture.Read("v0141-settings");
        var prefs = Prefs.Memory((DefaultsKey.Settings, Json.Parse(data)));
        var app = prefs.Settings;
        var cli = Run(["settings", "set", "trackDiscussions", "true"], prefs, Store);
        Assert.True(cli.Status == 0, cli.Error);
        Assert.True(prefs.Settings.TrackDiscussions);
        prefs.Save(app with { PollIntervalMinutes = 15 }, app);
        var stored = Json.Object(prefs.Get(DefaultsKey.Settings));
        var old = Json.Object(Json.Parse(data));
        Evidence("given-v0141-settings.json", Encoding.UTF8.GetString(data));
        Evidence("when-changes.txt", $"command line: trackDiscussions true; then the app, from its old copy: pollIntervalMinutes {app.PollIntervalMinutes} -> 15");
        Evidence("then-stored.json", Json.Write(stored, JsonStyle.Pretties));
        Assert.True(Json.Flag(stored["trackDiscussions"]));
        Assert.Equal(15, Json.Int(stored["pollIntervalMinutes"]));
        foreach (var key in Keys014.Where(key => key is not ("badgeReasons" or "pollIntervalMinutes")))
            Assert.True(JsonMerge.Same(old[key], stored[key]), $"{key}: {stored[key]}");
        Assert.Equal(app.BadgeReasons, prefs.Settings.BadgeReasons);
    }

    private (Prefs Prefs, AutomationStore Store) UpgradedSetup()
    {
        var account = new Account("alice") { TokenService = Token };
        var settings = AppSettings.FromJson(Fixture.Json("v0141-settings"));
        Assert.Equal(Topic, settings.NtfyTopic);
        settings = settings with { NtfyServer = $"https://me:{Token}@ntfy.example.org" };
        var prefs = Prefs.Memory((DefaultsKey.Accounts, Json.Array([account.ToJson()])), (DefaultsKey.Settings, settings.ToJson()),
            (Keychain.NtfyTokenService, Token), (Keychain.NtfyFallbackService, $"https://ntfy.example.org/{Token}"));
        var store = new AutomationStore(Dir.Write(Fixture.Read("v0141-automations"), "upgraded-automations.json"), repair: false);
        Assert.True(store.Load().Automations.Count > 1, "The fixture rules did not load.");
        store.Mutate(file =>
        {
            var pr = new PRRef("octo-org/widgets", 1);
            file.Sessions = file.Sessions.Add(new(pr, AgentKind.Claude, Token, Dir.Path, T0, "cli", Token));
            file.Automations = file.Automations.Add(new("Hook", [EventKind.Comment], Dir.Path, createdAt: T0) { Name = Token, Pr = pr });
            var rules = Enumerable.Range(0, file.Automations.Count).Where(i => !file.Automations[i].IsHook).ToArray();
            foreach (var index in rules)
            {
                var automation = file.Automations[index];
                file.Automations = file.Automations.SetItem(index, automation with { Kinds = automation.Kinds.Remove(EventKind.Reminder).Remove(EventKind.ReviewReminder) });
            }
            file.Automations = file.Automations.SetItem(rules[0], file.Automations[rules[0]] with { AppliesTo = RawValue.All<AutomationTarget>().ToValueSet() });
            file.Automations = file.Automations.SetItem(rules[1], file.Automations[rules[1]] with { AppliesTo = [AutomationTarget.Issues, AutomationTarget.Discussions] });
        });
        var samples = Samples;
        foreach (var setting in Setting.All)
        {
            if (setting.Key is "ntfyTopic" or "ntfyServer" or Setting.OpenAtLogin ||
                !setting.Type.Same(setting.Read(new ConfigState(prefs, store.Load())), setting.DefaultValue)) continue;
            var result = Run(["settings", "set", setting.Key, samples[setting.Key]], prefs, store);
            Assert.True(result.Status == 0, $"{setting.Key}: {result.Error}");
        }
        return (prefs, store);
    }

    private CliResult Run(string[] args, Prefs prefs, AutomationStore store) =>
        AutomationCLI.Run(args, store, Env, T0, prefs: prefs);

    [Fact]
    public void Test_V05_AnExportHoldsNoTokenAndTwoExportsOfTheSameSettingsAreIdentical()
    {
        var (prefs, store) = UpgradedSetup();
        var file = Dir["copy.json"];
        var a = Run(["settings", "export"], prefs, store);
        var b = Run(["settings", "export"], prefs, store);
        Assert.True(a.Status == 0, a.Error);
        Assert.Equal(0, Run(["settings", "export", file], prefs, store).Status);
        var written = File.ReadAllText(file);
        Evidence("when-export.json", a.Output);
        Evidence("then-second-export.json", b.Output);
        foreach (var text in new[] { a.Output, a.Error, b.Output, written })
        {
            Assert.DoesNotContain(Token, text);
            Assert.DoesNotContain(Topic, text);
        }
        var rules = Json.Array(Json.Object(Json.Parse(a.Output))["rules"]);
        Assert.Contains(rules, r => Json.Texts(r?["kinds"]).Count > 20);
        var targetOrder = RawValue.All<AutomationTarget>().Select(x => x.Raw()).ToArray();
        Assert.Contains(rules, r => Json.Texts(r?["appliesTo"]).Count == targetOrder.Length);
        var order = AutomationCLI.Kinds.Select(x => x.Raw()).ToArray();
        foreach (var rule in rules)
        {
            var kinds = Json.Texts(rule?["kinds"]).Where(order.Contains).ToArray();
            Assert.Equal(order.Where(kinds.Contains), kinds);
            var targets = Json.Texts(rule?["appliesTo"]);
            Assert.Equal(targetOrder.Where(targets.Contains), targets);
        }
        Assert.Equal(a.Output, b.Output);
    }

    [Fact]
    public void Test_V06_AnExportOfAnUpgradedSetupImportedIntoANewOneGivesTheSameValues()
    {
        var (prefs, store) = UpgradedSetup();
        var file = Dir["copy.json"];
        Assert.Equal(0, Run(["settings", "export", file], prefs, store).Status);
        var fresh = Prefs.Memory();
        var empty = new AutomationStore(Dir["new", "automations.json"], repair: false);
        JsonObject List(Prefs p, AutomationStore s) => Json.Object(Json.Parse(Run(["settings", "list", "--json"], p, s).Output));
        var before = List(fresh, empty);
        var from = List(prefs, store);
        var keys = from.Select(pair => pair.Key).ToValueSet();
        var compared = keys.Where(key => key is not ("ntfyTopic" or Setting.OpenAtLogin)).Order(StringComparer.Ordinal).ToArray();
        foreach (var key in compared)
            Assert.False(JsonMerge.Same(from[key], before[key]), $"{key} is the default");
        var result = Run(["settings", "import", file], fresh, empty);
        Evidence("when-import.txt", result.Output + "\n" + result.Error);
        Assert.True(result.Status == 0, result.Error);
        var to = List(fresh, empty);
        Evidence("given-list-upgraded.json", Json.Write(from, JsonStyle.Pretties));
        Evidence("then-list-imported.json", Json.Write(to, JsonStyle.Pretties));
        Assert.Equal(keys, to.Select(pair => pair.Key).ToValueSet());
        foreach (var key in compared)
        {
            var expected = SettingsImportTests.NotTaken.Contains(key) ? before[key] : from[key];
            Assert.True(JsonMerge.Same(to[key], expected), $"{key}: {to[key]} != {expected}");
        }
        static Dictionary<Guid, JsonObject> Rules(AutomationStore s) =>
            s.Load().Automations.Where(a => !a.IsHook).ToDictionary(a => a.Id, SettingsFile.RuleJson);
        var old = Rules(store);
        var updated = Rules(empty);
        Assert.Equal(old.Keys.ToValueSet(), updated.Keys.ToValueSet());
        foreach (var (id, rule) in old)
        {
            foreach (var (key, value) in SettingsImportTests.LeftOutOfRules) rule[key] = Json.Copy(value);
            foreach (var key in SettingsFile.RuleKeys.Order(StringComparer.Ordinal))
                Assert.True(JsonMerge.Same(updated[id][key], rule[key]), $"{rule["name"]}, {key}: {updated[id][key]} != {rule[key]}");
        }
        Assert.Equal(["Linked", "Re-review"], empty.Load().Automations.Where(a => a.UsesLinkedSession).Select(a => a.Name).Order(StringComparer.Ordinal));
    }
}

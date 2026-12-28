using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class SettingsImportTests : SettingsCase
{
    private const string Id = "11111111-2222-4333-8444-555555555555";

    /// <summary>Different from the Mac: an export leaves out what only fits this computer, and an import takes no phone topic or server and switches nothing on that starts an agent.</summary>
    internal static readonly string[] NotTaken =
        ["ntfyTopic", "ntfyServer", "background.enabled", "automations.folders", "automations.fallback", "automations.repos", "targets", "handler.command", "handler.cwd"];
    /// <summary>The same for a rule: what stands in the file in their place.</summary>
    internal static readonly (string Key, System.Text.Json.Nodes.JsonNode? Value)[] LeftOutOfRules =
        [("mode", "ask"), ("target", null), ("agentCommand", ""), ("workingDirectory", Automation.DefaultDirectory)];

    /// <summary>Imports the file body after its first two keys.</summary>
    private CliResult Load(string body, params string[] flags)
    {
        var file = Dir.Write("{\"format\":\"pullping-settings\",\"version\":1," + body + "}", "in.json");
        return AutomationCLI.Run(["settings", "import", file, "--by", "an agent", ..flags], Store, Env, T0, prefs: Prefs);
    }

    [Fact]
    public void TestAPartOfAFileChangesOnlyThatAndADryRunNothing()
    {
        const string body = """
            "settings":{"ignoreBots":true,"updateKinds":["merged"],"handler.enabled":true,"playSound":true}
            """;
        var dry = Load(body, "--dry-run");
        Assert.Equal($"""
            updateKinds: {AutomationCLI.ValueText(Setting.ByKey["updateKinds"].DefaultValue)} → ["merged"]
            ignoreBots: false → true
            handler.enabled: false → true
            Dry run: nothing changed.
            """, dry.Output);
        Assert.False(Prefs.Changed || Store.Saved);
        Assert.Equal(new AppSettings(), Saved);
        var real = Load(body);
        Assert.Equal(dry.Output, real.Output + "\nDry run: nothing changed.");
        Assert.True(Saved.IgnoreBots && Saved.PlaySound && Store.Load().Handler.Enabled);
        Assert.Equal("an agent", Store.Load().Handler.By);
        Assert.Equal("no changes", Load(body).Output);
    }

    [Fact]
    public void TestAllOrNothingWithEveryProblemNamed()
    {
        var result = Load($$"""
            "settings":{"ignoreBots":true,"ignorBots":true,"updateKinds":["nope"],"automations.enabled":false},"rules":[{"id":"{{Id}}","name":"CI","kinds":["ciFail"]}]
            """);
        Assert.Equal(1, result.Status);
        string[] errors =
        [
            "pullping: no setting ignorBots; did you mean ignoreBots? (pullping settings list)",
            "updateKinds: unknown value nope; allowed: discussionOpened",
            "rule CI: unknown event kind ciFail (see pullping kinds)", "Nothing changed.",
        ];
        Assert.Equal(errors.Select(s => Text.Prefix(s, 46)),
            result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => Text.Prefix(s, 46)));
        Assert.Equal(new AppSettings(), Saved);
        Assert.Equal(new AutomationFile(), Store.Load());
        Assert.Contains("unknown keys: setings", Load("""
            "setings":{}
            """).Error);
        string BadFile(string content) => Run("import", Dir.Write(content, "bad.json")).Error;
        Assert.Contains("not a JSON object", BadFile("nope"));
        Assert.Contains("not a settings file", BadFile("""{"settings":{}}"""));
        Assert.Contains("format version 2, this PullPing reads 1", BadFile("""{"format":"pullping-settings","version":2,"new":1}"""));
        Assert.Equal(2, Run("import", Dir["none.json"]).Status);
        Dir.Write("{", "automations.json");
        Store = new AutomationStore(Store.File, repair: false);
        Assert.Equal(1, Load("""
            "settings":{"ignoreBots":true,"app.openAtLogin":true}
            """).Status);
        Assert.False(Saved.IgnoreBots);
        Assert.Empty(StateRequest.Pending(Dir["requests"]));
    }

    [Fact]
    public void TestRulesAreMatchedByIdAndMarkedLikeTheCommandLines()
    {
        var kept = new Automation("Kept", [EventKind.Comment], "{repo_dir}", createdAt: T0) { Source = "ui" };
        var hook = kept with { Id = Guid.NewGuid(), Name = "Hook", Pr = new("octo-org/widgets", 1) };
        Store.Mutate(f => f.Automations = [kept, hook]);
        var added = Load($$"""
            "rules":[{"id":"{{Id}}","name":"Fix CI","kinds":["ciFailed"],"mode":"auto","scope":"mine","repos":["octo-org/*"]}]
            """);
        Assert.True(added.Status == 0, added.Error);
        Assert.Equal("rule 11111111 Fix CI: added, on ciFailed, ask", added.Output);  // the Mac takes Auto
        Assert.Equal("rule Fix CI: imported as Ask", added.Error);
        var rule = Assert.IsType<Automation>(Store.Load().Automations.FirstOrDefault(r => r.Name == "Fix CI"));
        Assert.Equal(["cli", "an agent", Automation.DefaultPrompt, Automation.DefaultDirectory],
            new[] { rule.Source, rule.By, rule.Prompt, rule.WorkingDirectory });
        Assert.Null(rule.AutoNoticeAt);
        Assert.Equal(AutomationScope.Mine, rule.Scope);
        Store.Mutate(f =>
        {
            var index = f.Automations.FindIndex(r => r.Id == rule.Id);
            f.Automations = f.Automations.SetItem(index, f.Automations[index] with { AutoNoticeAt = T0 });
        });
        Assert.Equal("rule 11111111 Fix CI, maxRunsPerPR: null → 5",
            Load($$"""
                "rules":[{"id":"{{Id.ToLowerInvariant()}}","maxRunsPerPR":5}]
                """).Output);
        rule = Store.Load().Automations.First(r => r.Name == "Fix CI");
        Assert.Equal(T0, rule.AutoNoticeAt);
        Assert.Equal((ValueSet<EventKind>)[EventKind.CiFailed], rule.Kinds);
        Load($$"""
            "rules":[{"id":"{{Id}}","enabled":false}]
            """);
        Load($$"""
            "rules":[{"id":"{{Id}}","enabled":true}]
            """);
        // It asks, so there is nothing to tell. When it is made automatic here, the app tells it again; and a file that changes it then makes it ask.
        Assert.Equal(T0, Store.Load().Automations.First(r => r.Name == "Fix CI").AutoNoticeAt);
        Assert.Equal(0, AutomationCLI.Run(["rule", "edit", Id[..8], "--auto"], Store, Env, T0, prefs: Prefs).Status);
        rule = Store.Load().Automations.First(r => r.Name == "Fix CI");
        Assert.Equal((RunMode.Auto, null), (rule.Mode, rule.AutoNoticeAt));
        var changed = Load($$"""
            "rules":[{"id":"{{Id}}","maxRunsPerPR":6}]
            """);
        Assert.Equal("rule 11111111 Fix CI, maxRunsPerPR: 5 → 6\nrule 11111111 Fix CI, mode: \"auto\" → \"ask\"", changed.Output);
        Assert.Contains("rule 1 in the file: changed by the file, so it asks now", changed.Error);
        Assert.Equal("ui", Store.Load().Automations.FirstOrDefault(r => r.Name == "Kept")?.Source);
        Assert.Equal(2, Load("""
            "settings":{}
            """, "--replace-rules").Status);
        var replaced = Load($$"""
            "rules":[{"id":"{{Id}}"}]
            """, "--replace-rules");
        Assert.EndsWith(" Kept: removed", replaced.Output);
        Assert.Equal(["Fix CI", "Hook"], Store.Load().Automations.Select(r => r.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TestARuleRoundTripsWithEveryField()
    {
        var rule = new Automation("All", [EventKind.Comment, EventKind.Merged], "~/clones", "Do it.", Guid.Parse(Id), T0)
        {
            Enabled = false, Scope = AutomationScope.Others, Repos = ["octo-org/*", "!octo-org/legacy"], Actors = ["bob"],
            MyReview = MyReviewCondition.NotApproved, Mode = RunMode.Auto, AgentCommand = "my-claude", Target = "console",
            SessionID = Automation.LinkedSession, MaxRunsPerPR = 9, Background = BackgroundAction.Review, Focus = OpenFocus.Show,
            AppliesTo = [AutomationTarget.Discussions], DelayMinutes = 30, Limits = ValueMap.Of(("failedStarts", 7)),
        };
        Store.Mutate(f => f.Automations = [rule]);
        var content = Run("export").Output;
        var exported = Json.Object(Json.Array(Json.Object(Json.Parse(content))["rules"])[0]);
        Assert.Equal(SettingsFile.RuleKeys, exported.Select(pair => pair.Key).ToValueSet());
        var fresh = SettingsFile.RuleJson(new Automation("", [], "", id: rule.Id, createdAt: DateTimeOffset.MinValue));
        foreach (var (key, value) in LeftOutOfRules) Assert.True(JsonMerge.Same(exported[key], value), key);
        foreach (var key in SettingsFile.RuleKeys.Where(key => key is not ("id" or "agent") && !LeftOutOfRules.Any(x => x.Key == key)))
            Assert.False(JsonMerge.Same(exported[key], fresh[key]), $"{key}: give this test a value that is not the default");
        Store.Mutate(f => f.Automations = []);
        var file = Dir.Write(content, "copy.json");
        Assert.Equal(0, Run("import", file).Status);
        Assert.True(JsonMerge.Same(SettingsFile.RuleJson(Store.Load().Automations[0]), exported));
        Store.Mutate(f => f.Automations = f.Automations.SetItem(0, f.Automations[0] with { MyReview = null }));
        var plain = Run("export").Output;
        Store.Mutate(f => f.Automations = f.Automations.SetItem(0, f.Automations[0] with { MyReview = MyReviewCondition.Approved }));
        Dir.Write(plain, "copy.json");
        Assert.Equal("""rule 11111111 All, myReview: "approved" → null""", Run("import", file).Output);
    }

    [Fact]
    public void TestBadRulesAreRefused()
    {
        var hook = new Automation("Hook", [EventKind.Comment], Dir.Path, id: Guid.Parse(Id), createdAt: T0)
        {
            Pr = new("octo-org/widgets", 1),
        };
        Store.Mutate(f => f.Automations = [hook]);
        const string other = "21111111-2222-4333-8444-555555555555";
        (string Rule, string Why)[] cases =
        [
            ("""{"name":"R","kinds":["merged"]}""", "needs an id"),
            ($$"""{"id":"{{Id}}","name":"R","kinds":["merged"]}""", "is a hook here"),
            ($$"""{"id":"{{Automation.HandlerID.Upper()}}","name":"R","kinds":["merged"]}""", "PullPing's own"),
            ($$"""{"id":"{{other}}","name":"R"}""", "needs kinds"),
            ($$"""{"id":"{{other}}","name":" ","kinds":["merged"]}""", "the name is empty"),
            ($$"""{"id":"{{other}}","name":"R","kinds":[]}""", "needs at least one kind"),
            ($$"""{"id":"{{other}}","name":"R","kinds":["merged"],"source":"ui"}""", "unknown keys: source"),
            ($$"""{"id":"{{other}}","name":"R","kinds":["merged"],"mode":"always"}""", "mode: PullPing would keep \"ask\" instead of \"always\""),
            ($$"""{"id":"{{other}}","name":"R","kinds":["merged"],"agent":"gpt"}""", "agent: unknown value \"gpt\""),
            ($$"""{"id":"{{other}}","name":"R","kinds":["merged"],"repos":["octo-org"]}""", "repos: expected owner/name"),
            ($$"""{"id":"{{other}}","name":"R","kinds":["merged"],"maxRunsPerPR":1001}""", "repeat must be 1 to 1000, none or default"),
            ($$"""{"id":"{{other}}","name":"R","kinds":["merged"],"sessionID":"abc"}""", "sessionID: PullPing would keep null"),
            ($$"""{"id":"{{other}}","name":"R","kinds":["merged"]},{"id":"{{other}}","name":"S","kinds":["merged"]}""", "two rules with the id"),
        ];
        foreach (var (rule, why) in cases)
        {
            var result = Load($$"""
                "rules":[{{rule}}]
                """);
            Assert.True(result.Status == 1, $"{rule}: {result.Error}");
            Assert.Contains(why, result.Error);
        }
        Assert.Equal(["Hook"], Store.Load().Automations.Select(r => r.Name));
    }

    /// <summary>The Mac refuses such a file. Here it comes from another computer, so the rule is taken without them, and a line says so.</summary>
    [Fact]
    public void TestAFolderOrTerminalThatIsNotHereIsLeftOutOfARule()
    {
        var result = Load($$"""
            "rules":[{"id":"{{Id}}","name":"R","kinds":["merged"],"target":"gone","workingDirectory":{{Json.Write(Dir["nowhere", "at", "all"], JsonStyle.Line)}}}]
            """);
        Assert.Equal((0, "rule 11111111 R: added, on merged, ask"), (result.Status, result.Output));
        Assert.Equal(["rule R, workingDirectory: left out; using {repo_dir}", "rule R, target: left out; using the default target"], result.Error.Split('\n'));
        var rule = Assert.Single(Store.Load().Automations);
        Assert.Equal((null, Automation.DefaultDirectory), (rule.Target, rule.WorkingDirectory));
    }

    [Fact]
    public void TestRulesUseTheFilesTargets()
    {
        Assert.Equal(0, Load($$"""
            "settings":{"targets":[{"id":"second","launcher":"console","name":"Second"}]},"rules":[{"id":"{{Id}}","name":"R","kinds":["merged"],"target":"second"}]
            """).Status);
        Assert.Equal("second", Store.Load().Automations[0].Target);
    }

    [Fact]
    public void TestAFileFromTheMacComesInWithoutTheMacsOwnSettings()
    {
        var result = Load("""
            "settings":{"ignoreBots":true,"app.usageData":true,"app.updateChecks":false}
            """);
        Assert.Equal(0, result.Status);
        Assert.Contains("app.usageData, app.updateChecks: left out; only the Mac app has this", result.Error);
        Assert.True(Saved.IgnoreBots);
        Assert.Equal(1, Run("get", "app.usageData").Status);
    }

    [Theory]
    [InlineData(true, "it stays automatic here")]
    [InlineData(false, "it stays on Ask here")]
    public void TestAFileDoesNotChangeTheModeAndSaysSo(bool auto, string words)
    {
        var rule = new Automation("Mine", [EventKind.Comment], "{repo_dir}", id: Guid.Parse("AAAA0001-2222-4333-8444-555555555555"), createdAt: T0)
            { Mode = auto ? RunMode.Auto : RunMode.Ask, AgentCommand = "my-claude.exe" };
        Store.Mutate(f => f.Automations = [rule]);
        string Rule(string name, string mode) => $$"""
            "rules":[{"id":"{{rule.Id.Upper()}}","name":"{{name}}","kinds":["comment"],"mode":"{{mode}}","agentCommand":""}]
            """;
        var other = auto ? "ask" : "auto";
        var result = Load(Rule("Mine", other));
        Assert.Equal((0, "no changes"), (result.Status, result.Output));
        Assert.Contains(words, result.Error);
        Assert.Contains("agentCommand: left out; the one here stays", result.Error);
        Assert.Equal(rule, Store.Load().Automations[0]);
        // Changed in another way: an automatic one asks from then on, and only that is said.
        var changed = Load(Rule("New name", other));
        Assert.Equal(!auto, changed.Error.Contains(words, StringComparison.Ordinal));
        Assert.Equal(RunMode.Ask, Store.Load().Automations[0].Mode);
        Assert.Contains("rule aaaa0001 New name, name:", changed.Output);
    }

    [Theory]
    [InlineData("""{"prompts":{"review":"Do something else."}}""", true)]
    [InlineData("""{"automations.folders":["~/clones"]}""", true)]
    [InlineData("""{"automations.repos":{"octo-org/widgets":"~/clones"}}""", true)]
    [InlineData("""{"limits.failedStarts":7}""", true)]
    [InlineData("""{"ignoreBots":true}""", false)]
    public void TestNewTextsFoldersAndLimitsMakeAutomaticRulesAsk(string settings, bool asks)
    {
        var auto = new Automation("Auto", [EventKind.Comment], "{repo_dir}", createdAt: T0) { Mode = RunMode.Auto };
        Store.Mutate(f => f.Automations = [auto]);
        var result = Load($"\"settings\":{settings}");
        Assert.True(result.Status == 0, result.Error);
        Assert.Equal(asks ? RunMode.Ask : RunMode.Auto, Store.Load().Automations[0].Mode);
        Assert.Equal(asks, result.Error.Contains("rule Auto: the file changes its texts, folders, limits or watched repositories, so it asks now", StringComparison.Ordinal));
        Assert.DoesNotContain("asks now", Load($"\"settings\":{settings}").Error);
    }

    [Fact]
    public void TestAccountsAreSwitchedNeverMade()
    {
        Prefs.Set(DefaultsKey.Accounts, Json.Array(new[] { new Account("alice"), new Account("alice"), new Account("bob") }.Select(a => a.ToJson())));
        var result = Load("""
            "accounts":[{"login":"Alice","enabled":true},{"login":"alice","enabled":false},{"login":"carol","enabled":true}]
            """);
        Assert.Equal("account alice: on → off", result.Output);
        Assert.Equal("account carol: not signed in here, left out (Settings → Accounts)", result.Error);
        Assert.Equal([true, false, true], Prefs.Accounts.Select(a => a.Enabled));
        Run("export", Dir["copy.json"]);
        Assert.Equal("no changes", Run("import", Dir["copy.json"]).Output);
        Assert.Contains("an account is", Load("""
            "accounts":[{"login":"bob","token":"x"}]
            """).Error);
    }

    /// <summary>The Mac takes it. On a public server it is the password, and a file is passed around.</summary>
    [Fact]
    public void TestATopicInTheFileIsLeftOut()
    {
        var result = Load("""
            "settings":{"ntfyTopic":"team-private-name"}
            """);
        Assert.Equal(("no changes", "ntfyTopic: left out; set it on this PC"), (result.Output, result.Error));
        Assert.Equal("", Saved.NtfyTopic);
    }

    /// <summary>Folders of another computer: equal is no change, a new missing one is left out with a line (the Mac refuses the file).</summary>
    [Fact]
    public void TestFoldersThatAreNotHere()
    {
        var missing = Dir["nowhere", "at", "all"];
        var body = $$"""
            "settings":{"automations.folders":[{{Json.Write(missing, JsonStyle.Line)}}]}
            """;
        Store.Mutate(f => f.RepoFolders = f.RepoFolders with { Roots = [missing] });
        var same = Load(body);
        Assert.Equal(("no changes", ""), (same.Output, same.Error));
        Store.Mutate(f => f.RepoFolders = f.RepoFolders with { Roots = [] });
        var result = Load(body);
        Assert.Equal((0, "no changes", "automations.folders, entry 1: left out; the value cannot be used on this PC"), (result.Status, result.Output, result.Error));
        Assert.Empty(Store.Load().RepoFolders.Roots);
        Run("export", Dir["copy.json"]);
        Assert.DoesNotContain("automations.folders\" :", Dir.Text("copy.json"));
    }
}

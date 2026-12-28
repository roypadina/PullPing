using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class SettingsMoveTests
{
    [Fact]
    public void MacExportImportsPortableSettingsAndAsksOnce()
    {
        using var folder = new TestFolder();
        var prefs = Prefs.File(folder["settings.json"]);
        var store = new AutomationStore(folder["automations.json"], repair: false);
        const string localServer = "https://phone.example.com";
        const string localTopic = "local-private-topic";
        prefs.Save(new AppSettings { NtfyServer = localServer, NtfyTopic = localTopic }, new AppSettings());
        var account = new Account("widget-owl");
        prefs.Set(DefaultsKey.Accounts, Json.Array([account.ToJson()]));
        var localRoot = folder.Folder("clones");
        store.Mutate(file => file.RepoFolders = new() { Roots = [localRoot], Fallback = localRoot });

        var mac = new JsonObject(Setting.All.Select(s => KeyValuePair.Create(s.Key, s.DefaultValue)));
        mac["ignoreBots"] = true;
        mac["ntfyServer"] = "https://other-phone.example.com";
        mac["app.openAtLogin"] = true;
        mac["app.menuBarIcon"] = false;
        mac["background.enabled"] = true;
        mac["targets"] = Json.Parse("""[{"id":"terminal","name":"Terminal","launcher":"terminal"},{"id":"reviews","name":"Ghostty","launcher":"ghostty"}]""");
        mac["automations.folders"] = Json.Parse("""["/Volumes/mac-only/clones"]""");
        mac["automations.fallback"] = "/Volumes/mac-only/fallback";
        mac["automations.repos"] = Json.Object(("octo-org/widgets", "/Volumes/mac-only/widgets"));
        mac["handler.cwd"] = "/Volumes/mac-only/handler";
        mac["handler.command"] = "/Volumes/mac-only/bin/agent";
        var rule = new Automation("Review", [EventKind.ReviewRequested], "/Volumes/mac-only/widgets", createdAt: T0)
        {
            Mode = RunMode.Auto, Target = "reviews", AgentCommand = "/Volumes/mac-only/bin/agent",
        };
        var file = WriteTransfer(folder, mac, new JsonArray(SettingsFile.RuleJson(rule)),
            new JsonArray(Json.Object(("login", "widget-owl"), ("enabled", false))));

        var dry = Command("import", [file, "--dry-run"], folder, prefs, store);
        Assert.Contains("Dry run: nothing changed.", dry.Output);
        Assert.True(prefs.Accounts[0].Enabled);
        Assert.Empty(store.Load().Automations);
        Assert.Empty(StateRequest.Pending(folder["requests"]));

        var first = Command("import", [file], folder, prefs, store);
        Assert.Equal(0, first.Status);
        Assert.Contains("rule Review: imported as Ask", first.Error);
        Assert.Contains("targets, entry 1: left out", first.Error);
        Assert.Contains("targets, entry 2: left out", first.Error);
        Assert.Contains("automations.folders, entry 1: left out", first.Error);
        Assert.Contains("ntfyServer: left out", first.Error);
        Assert.DoesNotContain(localTopic, first.Output + first.Error);
        Assert.True(prefs.Settings.IgnoreBots);
        Assert.Equal(localServer, prefs.Settings.NtfyServer);
        Assert.Equal(localTopic, prefs.Settings.NtfyTopic);
        Assert.False(prefs.Accounts[0].Enabled);
        Assert.False(store.Load().Background.Enabled);
        Assert.False(prefs.Flag(DefaultsKey.ShowMenuBarIcon));
        Assert.Single(StateRequest.Pending(folder["requests"]));
        Assert.Equal([localRoot], store.Load().RepoFolders.Roots);
        Assert.Equal(localRoot, store.Load().RepoFolders.Fallback);
        var installed = Assert.Single(store.Load().Automations);
        Assert.Equal(rule.Id, installed.Id);
        Assert.Equal(RunMode.Ask, installed.Mode);
        Assert.Equal(Automation.DefaultDirectory, installed.WorkingDirectory);
        Assert.Null(installed.Target);
        Assert.Empty(installed.AgentCommand);

        var before = folder.Text("automations.json");
        var appBefore = folder.Text("settings.json");
        var second = Command("import", [file], folder, prefs, store);
        Assert.Equal("no changes", second.Output);
        Assert.DoesNotContain("imported as Ask", second.Error);
        Assert.Equal(before, folder.Text("automations.json"));
        Assert.Equal(appBefore, folder.Text("settings.json"));
        Assert.Single(StateRequest.Pending(folder["requests"]));
    }

    [Fact]
    public void WindowsExportOmitsComputerValuesAndPhoneSecrets()
    {
        using var folder = new TestFolder();
        var workingDirectory = @"C:\local-only\widgets";
        const string program = "local-only-agent.exe";
        var rule = new Automation("Review", [EventKind.ReviewRequested], workingDirectory, createdAt: T0)
        {
            AgentCommand = program, Mode = RunMode.Auto, Target = "local-terminal", SessionID = "local-session-id",
        };
        var prefs = Prefs.Memory((DefaultsKey.Settings, new AppSettings
        {
            NtfyTopic = "local-private-topic", NtfyServer = "https://widget-owl:local-password@phone.example.com/notify?token=local-query",
        }.ToJson()));
        var store = new AutomationStore(null);
        store.Mutate(file =>
        {
            file.Automations = [rule];
            file.Targets = [new("local-terminal", "Local Terminal", Launcher.WindowsTerminal)];
            file.RepoFolders = new() { Roots = [workingDirectory], Fallback = workingDirectory, Overrides = ValueMap.Of(("octo-org/widgets", workingDirectory)) };
            file.Handler = file.Handler with { WorkingDirectory = workingDirectory, AgentCommand = program };
        });

        var exported = Command("export", [], folder, prefs, store);
        var text = exported.Output + exported.Error;
        foreach (var secret in new[] { "local-only", "local-terminal", "Local Terminal", "windowsTerminal", "local-session-id", "local-private-topic", "local-password", "local-query" })
            Assert.DoesNotContain(secret, text);
        var read = SettingsFile.Read(exported.Output);
        Assert.Equal("https://phone.example.com/notify", Json.Text(read.Settings["ntfyServer"]));
        foreach (var key in new[] { "ntfyTopic", "targets", "automations.folders", "automations.fallback", "automations.repos", "handler.command", "handler.cwd" })
        {
            Assert.False(read.Settings.ContainsKey(key));
            Assert.Contains($"Left out: {key}:", exported.Error);
        }
        var portable = Assert.Single(read.Rules!);
        Assert.Null(portable["target"]);
        Assert.Null(portable["sessionID"]);
        Assert.Equal("", Json.Text(portable["agentCommand"]));
        Assert.Equal(Automation.DefaultDirectory, Json.Text(portable["workingDirectory"]));
        Assert.Equal("ask", Json.Text(portable["mode"]));
        foreach (var key in new[] { "target", "agentCommand", "workingDirectory", "mode" })
            Assert.Contains($", {key}:", exported.Error);
    }

    [Fact]
    public void WrongValueAndUnknownNewerKeyLeaveBothFilesAlone()
    {
        using var folder = new TestFolder();
        var prefs = Prefs.File(folder["settings.json"]);
        var store = new AutomationStore(folder["automations.json"], repair: false);
        prefs.Set(DefaultsKey.OpenAtLogin, false);
        store.Replace(new AutomationFile());
        var before = folder.Text("automations.json");
        var appBefore = folder.Text("settings.json");
        var settings = Json.Object(("ignoreBots", true), ("automations.enabled", false), ("app.openAtLogin", true), ("pollIntervalMinutes", 42));
        var file = WriteTransfer(folder, settings);
        var wrong = Assert.Throws<AutomationCLI.Failure>(() => Command("import", [file], folder, prefs, store));
        Assert.Equal("pollIntervalMinutes: must be one of 1, 2, 3, 5, 10, 15, got 42\nNothing changed.", wrong.Message);

        settings.Remove("pollIntervalMinutes");
        settings["ignoreBot"] = true;
        var newer = WriteTransfer(folder, settings);
        var unknown = Assert.Throws<AutomationCLI.Failure>(() => Command("import", [newer], folder, prefs, store));
        Assert.Equal("no setting ignoreBot; did you mean ignoreBots? (pullping settings list)\nNothing changed.", unknown.Message);
        Assert.Equal(before, folder.Text("automations.json"));
        Assert.Equal(appBefore, folder.Text("settings.json"));
        Assert.Empty(StateRequest.Pending(folder["requests"]));
    }

    [Fact]
    public void AFailedPreferencesSaveRestoresTheAutomationFile()
    {
        using var folder = new TestFolder();
        var prefs = Prefs.File(folder["settings.json"]);
        var store = new AutomationStore(folder["automations.json"], repair: false);
        store.Replace(new AutomationFile());
        var before = folder.Text("automations.json");
        var context = new SettingContext(Env(folder), T0, "", _ => true);

        var error = Record.Exception(() => AutomationCLI.Change(prefs, store, context, true, (state, _) =>
        {
            state.File.Enabled = false;
            state.App["ignoreBots"] = true;
            state.Switches = state.Switches.SetItem(DefaultsKey.OpenAtLogin, true);
            folder.Folder("settings.json"); // A directory at the destination makes the preferences replacement fail.
        }));

        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(before, folder.Text("automations.json"));
        Assert.True(store.Load().Enabled);
        Assert.Empty(StateRequest.Pending(folder["requests"]));
    }

    [Fact]
    public void ExistingRuleKeepsItsMode()
    {
        using var folder = new TestFolder();
        var store = new AutomationStore(null);
        var prefs = Prefs.Memory();
        var rule = new Automation("Review", [EventKind.ReviewRequested], Automation.DefaultDirectory, createdAt: T0) { Mode = RunMode.Auto };
        store.Mutate(file => file.Automations = [rule]);
        var incoming = SettingsFile.RuleJson(rule with { Mode = RunMode.Ask });
        var file = WriteTransfer(folder, new JsonObject(), new JsonArray(incoming));
        var result = Command("import", [file], folder, prefs, store);
        Assert.Equal("no changes", result.Output);
        Assert.Equal(RunMode.Auto, Assert.Single(store.Load().Automations).Mode);
    }

    [Fact]
    public void ARepeatedImportDoesNotQueueTheSameSignInChangeTwice()
    {
        using var folder = new TestFolder();
        var prefs = Prefs.Memory((DefaultsKey.OpenAtLogin, false));
        var store = new AutomationStore(null);
        var file = WriteTransfer(folder, Json.Object(("app.openAtLogin", true)));

        Assert.Contains("app.openAtLogin: false → true", Command("import", [file], folder, prefs, store).Output);
        Assert.Equal("no changes", Command("import", [file], folder, prefs, store).Output);
        var request = Assert.Single(StateRequest.Pending(folder["requests"])).Request;
        Assert.Equal(StateRequest.Actions.OpenAtLogin, request.Action);
        Assert.Equal("on", request.Target);
    }

    [Fact]
    public void ImportTakesEachUsableFolderAndTerminal()
    {
        using var folder = new TestFolder();
        var local = folder.Folder("clones");
        var prefs = Prefs.Memory();
        var store = new AutomationStore(null);
        var settings = Json.Object(
            ("automations.folders", Json.Array(new[] { local, "~/missing" })),
            ("automations.fallback", local),
            ("automations.repos", Json.Object(("octo-org/widgets", local), ("octo-org/other", "~/missing"))),
            ("targets", Json.Parse("""[{"id":"local","launcher":"console"},{"id":"mac","launcher":"iterm2"}]""")));
        var file = WriteTransfer(folder, settings);
        var imported = Command("import", [file], folder, prefs, store);

        var saved = store.Load();
        Assert.Contains(local, saved.RepoFolders.Roots);
        Assert.DoesNotContain("~/missing", saved.RepoFolders.Roots);
        Assert.Equal(local, saved.RepoFolders.Fallback);
        Assert.Equal(local, saved.RepoFolders.Overrides["octo-org/widgets"]);
        Assert.False(saved.RepoFolders.Overrides.ContainsKey("octo-org/other"));
        Assert.Contains(saved.Targets, target => target.Id == "local");
        Assert.DoesNotContain(saved.Targets, target => target.Id == "mac");
        Assert.Equal(3, imported.Error.Split('\n').Length);
        Assert.Equal("no changes", Command("import", [file], folder, prefs, store).Output);
    }

    private static string WriteTransfer(TestFolder folder, JsonObject settings, JsonArray? rules = null, JsonArray? accounts = null) =>
        folder.Write(Json.Write(Json.Object(("format", SettingsFile.Format), ("version", SettingsFile.Version), ("settings", settings.DeepClone()),
            ("rules", rules), ("accounts", accounts)), JsonStyle.Export), $"{Guid.NewGuid():N}.json");

    private static CliResult Command(string verb, string[] args, TestFolder folder, Prefs prefs, AutomationStore store) =>
        AutomationCLI.SettingsCommand(verb, args, prefs, store, Env(folder), T0, launcher => launcher.IsHere);

    private static IReadOnlyDictionary<string, string> Env(TestFolder folder) =>
        folder.Env(("PWD", folder.Path), ("PULLPING_REQUESTS", folder["requests"]));
}

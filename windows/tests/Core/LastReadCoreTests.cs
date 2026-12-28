using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

/// <summary>New, the Mac has no such tests: what the last read of the fixes found.</summary>
public sealed class LastReadCoreTests : IDisposable
{
    private readonly TestFolder folder = new();
    private readonly Prefs prefs = Prefs.Memory();
    private readonly AutomationStore store = new(null);
    public void Dispose() => folder.Dispose();

    private CliResult Import(JsonObject settings, params JsonObject[] rules)
    {
        var file = folder.Write(Json.Write(Json.Object(("format", SettingsFile.Format), ("version", SettingsFile.Version), ("settings", settings), ("rules", new JsonArray([.. rules]))), JsonStyle.Export), $"{Guid.NewGuid():N}.json");
        var result = AutomationCLI.SettingsCommand("import", [file], prefs, store, folder.Env(("PWD", folder.Path), ("PULLPING_REQUESTS", folder["requests"]), ("PATH", folder["bin"])), T0, x => x.IsHere);
        Assert.True(result.Status == 0, result.Error);
        return result;
    }
    private static Automation Rule(RunMode mode = RunMode.Auto) => new("Review", [EventKind.ReviewRequested], Automation.DefaultDirectory, createdAt: T0) { Mode = mode };

    [Fact]
    public void AFileThatAddsAStrangersRepositoryMakesAutomaticRulesAsk()
    {
        var rule = new Automation("Triage", [EventKind.IssueOpened], Automation.DefaultDirectory, createdAt: T0) { Mode = RunMode.Auto, AppliesTo = RawValue.All<AutomationTarget>().ToValueSet() };
        store.Mutate(f => { f.Automations = [rule]; f.Enabled = true; });
        var result = Import(Json.Object(("watchedIssueRepos", Json.Array(["evil/repo"])), ("trackPullRequests", true)));
        var issue = new TrackedPR("I_1", Guid.Empty, T0) { Repo = "evil/repo", Number = 1, Title = "x", Url = new("https://github.com/evil/repo/issues/1"), AuthorLogin = "mallow" };
        var plain = new Automation("Triage", [EventKind.IssueOpened], Automation.DefaultDirectory, createdAt: T0) { Mode = RunMode.Auto };
        Assert.True(AutomationMatcher.Matches(plain, issue, new PREvent("e", "I_1", EventKind.IssueOpened, "mallow", T0, "x", null, false), "dana"), "does not match");
        Assert.True(store.Load().Automations[0].Mode == RunMode.Ask, result.Output + " / " + result.Error);
    }

    [Fact]
    public void MyOwnExportChangesNothingHere()
    {
        var work = folder.Folder("work");
        store.Mutate(f =>
        {
            f.Targets = [new("console", "Console", Launcher.Console), new("mine", "Mine", Launcher.Custom, "wt.exe {script}")];
            f.Automations = [Rule() with { WorkingDirectory = work, Target = "mine", AgentCommand = "my-claude.exe" }];
        });
        var before = store.Load().Automations[0];
        var file = folder["export.json"];
        var env = folder.Env(("PWD", folder.Path), ("PULLPING_REQUESTS", folder["requests"]), ("PATH", folder["bin"]));
        var made = AutomationCLI.SettingsCommand("export", [file], prefs, store, env, T0, x => x.IsHere);
        Assert.True(made.Status == 0, made.Error);
        var result = AutomationCLI.SettingsCommand("import", [file], prefs, store, env, T0, x => x.IsHere);
        var after = store.Load().Automations[0];
        Assert.True(after.WorkingDirectory == before.WorkingDirectory && after.Target == before.Target && after.Mode == before.Mode && result.Output == "no changes", result.Output + " / " + result.Error);
    }

    [Theory]
    [InlineData("conhost.exe \"cmd.exe /k cd /d {cwd} && {script}\"")] [InlineData("git-cmd.exe --no-cd --command=x {cwd}")] [InlineData("nu.exe -c \"cd {cwd}\"")]
    public void AShellInsideAWordIsSeen(string custom)
    {
        var cwd = folder.Folder("wt", "fix&calc");
        var a = new Automation("Follow up", [EventKind.Comment], cwd, "x", Guid.NewGuid(), T0) { Launcher = Launcher.Custom, CustomCommand = custom };
        var pr = new TrackedPR("PR_1", Guid.Empty, T0) { Repo = "octo-org/widgets", Number = 12, Title = "Add cache", Url = new("https://github.com/octo-org/widgets/pull/12"), AuthorLogin = "bob" };
        var error = Record.Exception(() => { var p = LaunchPlanner.Plan(a, pr, null, "dana", Guid.NewGuid().Lower(), folder["runs"], folder.Path); Assert.Fail(string.Join(" ¦ ", p.CustomLine)); });
        Assert.True(error is LaunchError, error?.Message);
    }
}

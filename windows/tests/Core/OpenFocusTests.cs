using static PullPing.TestSupport;

namespace PullPing.Tests;

// TestGhostexCreatedSessionFollowsTheChoice requires the macOS Ghostex launcher.
public sealed class OpenFocusTests : IDisposable
{
    private static readonly PRRef Item = new("octo-org/widgets", 12);
    private const string Sid = "1a2b3c4d-0000-4000-8000-000000000001";
    private readonly TestFolder folder = new();
    private AutomationStore Store => new(folder["automations.json"]);

    public OpenFocusTests() => folder.Folder("work");
    public void Dispose() => folder.Dispose();

    private SessionLink Link(string session, OpenFocus? focus = null) =>
        new(Item, AgentKind.Claude, session, folder.Path, T0, "cli", "") { Focus = focus };

    private Automation Rule(OpenFocus? focus = null, string? session = null) =>
        new("R", [EventKind.Comment], workingDirectory: folder.Path, createdAt: T0) { Focus = focus, SessionID = session };

    [Fact]
    public void TestResolutionSessionThenRuleThenSetting()
    {
        var file = new AutomationFile();
        Assert.Equal(OpenFocus.Keep, file.AutoFocus);
        Assert.Equal(OpenFocus.Keep, file.FocusFor(Rule(), Item));
        file.AutoFocus = OpenFocus.Show;
        Assert.Equal(OpenFocus.Show, file.FocusFor(Rule(), Item));
        Assert.Equal(OpenFocus.Keep, file.FocusFor(Rule(OpenFocus.Keep), Item));
        file.SetLink(Link(Sid, OpenFocus.Show));
        Assert.Equal(OpenFocus.Show, file.FocusFor(Rule(OpenFocus.Keep, Sid), new("Octo-Org/Widgets", 12)));
        Assert.Equal(OpenFocus.Keep, file.FocusFor(Rule(OpenFocus.Keep, "other"), Item));
        Assert.Equal(OpenFocus.Keep, file.FocusFor(Rule(OpenFocus.Keep), Item));
        file.SetLink(Link(Sid));
        Assert.Equal(OpenFocus.Show, file.FocusFor(Rule(OpenFocus.Keep, Sid), Item));
    }

    [Fact]
    public void TestSetLinkKeepsTheChoiceOnlyForTheSameSession()
    {
        var file = new AutomationFile();
        file.SetLink(Link(Sid, OpenFocus.Keep));
        file.SetLink(Link(Sid));
        Assert.Equal(OpenFocus.Keep, Assert.Single(file.Sessions).Focus);
        file.SetLink(Link(Sid, OpenFocus.Show));
        Assert.Equal(OpenFocus.Show, Assert.Single(file.Sessions).Focus);
        file.SetLink(Link("another"));
        Assert.Null(Assert.Single(file.Sessions).Focus);
    }

    [Fact]
    public void TestFileRoundTripAndOlderFiles()
    {
        var old = AutomationStore.Decode("""{"version":2,"enabled":true}"""u8.ToArray());
        Assert.Equal(OpenFocus.Keep, old.AutoFocus);
        var unknown = AutomationStore.Decode("""{"version":2,"autoFocus":"sideways"}"""u8.ToArray());
        Assert.Equal(OpenFocus.Keep, unknown.AutoFocus);
        var file = new AutomationFile { AutoFocus = OpenFocus.Show, Automations = [Rule(OpenFocus.Keep)] };
        file.SetLink(Link(Sid, OpenFocus.Show));
        var back = AutomationStore.Decode(AutomationStore.Encode(file));
        Assert.Equal(OpenFocus.Show, back.AutoFocus);
        Assert.Equal(OpenFocus.Keep, Assert.Single(back.Automations).Focus);
        Assert.Equal(OpenFocus.Show, Assert.Single(back.Sessions).Focus);
    }

    [Fact]
    public void TestSupportedLaunchers() => Assert.Equal(new[] { Launcher.Console }, RawValue.All<Launcher>().Where(OpenFocus.Supported));

    [Fact]
    public void TestOpenWithoutShowingLaunchLines()
    {
        var pr = new TrackedPR("PR_1", Guid.NewGuid(), T0) { Repo = Item.Repo, Number = Item.Number };
        LaunchPlan Plan(Launcher launcher, OpenFocus focus, LaunchTarget? target = null) =>
            LaunchPlanner.Plan(Rule() with { Launcher = launcher }, pr, null, "dana", "RUN", folder["runs"], folder.Path, new() { Focus = focus, Target = target });
        var keep = Plan(Launcher.Console, OpenFocus.Keep);
        var show = Plan(Launcher.Console, OpenFocus.Show);
        Assert.Equal(show.LaunchLine, keep.LaunchLine);
        Assert.Equal(OpenFocus.Keep, keep.Focus);
        Assert.Equal(OpenFocus.Show, show.Focus);
        var terminal = Plan(Launcher.WindowsTerminal, OpenFocus.Keep);
        Assert.Equal(OpenFocus.Show, terminal.Focus);
        Assert.Equal(Launcher.WindowsTerminal, terminal.Launcher);
        var custom = Plan(Launcher.Console, OpenFocus.Keep, new("c", "C", Launcher.Custom, "my-launch {script}"));
        Assert.Equal(Launcher.Custom, custom.Launcher);
        Assert.Equal("my-launch", custom.CustomLine[0]);
        var args = custom.CustomLine.Skip(1).ToArray();
        Assert.Equal(3, args.Length);
        Assert.True(Path.IsPathFullyQualified(args[0]));
        Assert.Equal(new[] { "agent-run", "RUN" }, args.Skip(1));
        Assert.Equal(OpenFocus.Show, custom.Focus);
    }

    private CliResult Run(string[] args) => AutomationCLI.Run(args, Store, folder.Env(("PWD", folder.Path)), T0);

    [Fact]
    public void TestFocusFlags()
    {
        Assert.Equal(0, Run(["rule", "add", "--name", "R", "--on", "comment", "--auto", "--focus", "keep"]).Status);
        var id = Assert.Single(Store.Load().Automations).Id.Lower()[..8];
        Assert.Equal(OpenFocus.Keep, Store.Load().Automations.FirstOrDefault()?.Focus);
        Assert.Contains("focus           keep (Open Without Showing)", Run(["rule", "show", id]).Output);
        Run(["rule", "edit", id, "--focus", "default"]);
        Assert.Null(Store.Load().Automations.FirstOrDefault()?.Focus);
        Assert.Contains("focus           default", Run(["rule", "show", id]).Output);
        var bad = Run(["rule", "edit", id, "--focus", "background"]);
        Assert.Equal(2, bad.Status);
        Assert.Contains("--focus must be show or keep (or default)", bad.Error);
        Assert.Equal(0, Run(["hook", "add", "--pr", "octo-org/widgets#12", "--on", "reviewApproved,comment", "--prompt", "Go {pr_url}", "--focus", "show"]).Status);
        Assert.Equal(OpenFocus.Show, Store.Load().Automations.LastOrDefault()?.Focus);
        Assert.Equal("Automatic runs: keep (Open Without Showing)", Run(["automations", "focus"]).Output);
        Assert.Equal("Automatic runs: show (Open & Show)", Run(["automations", "focus", "show"]).Output);
        Assert.Equal(OpenFocus.Show, Store.Load().AutoFocus);
        Assert.EndsWith(" · automatic runs show", Run(["automations", "status"]).Output);
        Assert.Equal(2, Run(["automations", "focus", "default"]).Status);
        Run(["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--focus", "keep", "--quiet"]);
        Assert.Equal(OpenFocus.Keep, Store.Load().Sessions.FirstOrDefault()?.Focus);
        Run(["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--quiet"]);
        Assert.Equal(OpenFocus.Keep, Store.Load().Sessions.FirstOrDefault()?.Focus);
        Assert.Contains("focus           keep (Open Without Showing)", Run(["session", "show", "--pr", "octo-org/widgets#12"]).Output);
        Run(["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--focus", "default", "--quiet"]);
        Assert.Null(Store.Load().Sessions.FirstOrDefault()?.Focus);
    }

    [Fact]
    public void TestRunAndResumeFocusDefaults()
    {
        var pr = new TrackedPR("PR_12", Guid.NewGuid(), T0)
        { Repo = "octo-org/widgets", Number = 12, Url = new("https://github.com/octo-org/widgets/pull/12") };
        var state = new TrackedState { Prs = ValueMap.Of((pr.Id, pr)) };
        var env = folder.Env(("PWD", folder.Path));
        var store = Store;
        Run(["automations", "on"]);
        Run(["rule", "add", "--name", "R", "--on", "comment"]);
        var id = Assert.Single(Store.Load().Automations).Id.Lower()[..8];
        RunRequest Prepare(params string[] more) => AutomationCLI.PrepareRun([id, "--pr", "octo-org/widgets#12", .. more], store, state, env, T0);
        RunRequest Resume(params string[] more) => AutomationCLI.PrepareHandlerRun(["--pr", "octo-org/widgets#12", .. more], store, state, env, T0);
        void Transcript()
        {
            var path = folder.Write(Json.Write(Json.Object(("cwd", folder.Path)), JsonStyle.Line), ".claude", "projects", "sample", Sid + ".jsonl");
            File.SetLastWriteTimeUtc(path, T0.Plus(-3600).UtcDateTime);
        }
        Assert.Equal(OpenFocus.Keep, Prepare().Focus);
        Run(["rule", "edit", id, "--focus", "show"]);
        Assert.Equal(OpenFocus.Show, Prepare().Focus);
        Assert.Equal(OpenFocus.Keep, Prepare("--focus", "keep").Focus);
        Run(["handler", "on"]);
        Run(["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--quiet"]);
        Transcript();
        Assert.Equal(OpenFocus.Keep, Resume().Focus);
        Run(["session", "set", "--pr", "octo-org/widgets#12", "--session", Sid, "--cwd", "work", "--focus", "show", "--quiet"]);
        Assert.Equal(OpenFocus.Show, Resume().Focus);
        Assert.Equal(OpenFocus.Keep, Resume("--focus", "keep").Focus);
        Transcript();
        var dry = AutomationCLI.PrepareHandlerDryRun(["--pr", "octo-org/widgets#12", "--dry-run"], store, state, env, T0);
        Assert.Equal(OpenFocus.Show, dry.Focus);
        var plan = new LaunchPlan("RUN", folder.Path, "t", "p", folder["p.md"], ["claude"], [], Launcher.Console, []) { Focus = OpenFocus.Keep };
        Assert.Contains("focus        keep (Open Without Showing)", AutomationCLI.DryRunText(plan, false));
    }
}

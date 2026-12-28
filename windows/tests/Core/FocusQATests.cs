using System.Text;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class FocusQATests : IDisposable
{
    private const string SidA = "1a2b3c4d-0000-4000-8000-000000000001";
    private const string SidB = "2b3c4d5e-0000-4000-8000-000000000002";
    private readonly TestFolder folder = new();
    private string Work => folder["work"];
    private Dictionary<string, string> Env => folder.Env(("PWD", folder.Path));
    private static readonly LaunchTarget ConsoleTarget = new("console", Launcher.Console.Title, Launcher.Console);

    public FocusQATests() => folder.Folder("work");
    public void Dispose() => folder.Dispose();

    private AutomationStore MakeStore() => new(folder["automations.json"]);

    private static TrackedState Tracked
    {
        get
        {
            var state = new TrackedState();
            foreach (var (id, number) in new[] { ("PR_12", 12), ("PR_3", 3) })
            {
                var pr = new TrackedPR(id, Guid.NewGuid(), T0)
                { Repo = "octo-org/widgets", Number = number, Title = "Add widget cache", Url = new($"https://github.com/octo-org/widgets/pull/{number}") };
                state.Prs = state.Prs.SetItem(id, pr);
            }
            return state;
        }
    }

    private SessionLink Link(string session, AgentKind agent = AgentKind.Codex, int number = 12, OpenFocus? focus = null) =>
        new(new("octo-org/widgets", number), agent, session, Work, T0, "qa", "") { Focus = focus };

    private Automation Rule(string name = "R", OpenFocus? focus = null, string? session = null) =>
        new(name, [EventKind.Comment], workingDirectory: Work, createdAt: T0)
        { Mode = RunMode.Auto, Launcher = Launcher.Console, Agent = AgentKind.Codex, Focus = focus, SessionID = session };

    private static string ShortID(Automation a) => a.Id.Lower()[..8];
    private CliResult Cli(AutomationStore store, string[] args) => AutomationCLI.Run(args, store, Env, T0, state: () => Tracked);

    [Fact]
    public void Test_R01_upgradedFileWithNoFocusOpensAutomaticRunsWithoutShowing()
    {
        var file = new AutomationFile
        {
            Enabled = true, Targets = [ConsoleTarget],
            Automations = Enumerable.Range(1, 5).Select(i => Rule($"rule {i}", session: i <= 2 ? SidA : null) with { Target = "console" }).ToValueList(),
            Sessions = new[] { SidA, SidB, "3c4d5e6f-0000-4000-8000-000000000003" }.Select((s, i) => Link(s, number: 10 + i)).ToValueList(),
        };
        file.Handler = file.Handler with { Enabled = false };
        var root = Json.Object(Json.Parse(AutomationStore.Encode(file)));
        root.Remove("autoFocus");
        foreach (var key in new[] { "automations", "sessions" })
        foreach (var item in Json.Array(root[key])) Json.Object(item).Remove("focus");

        var loaded = AutomationFile.FromJson(root);
        Assert.Equal(5, loaded.Automations.Count);
        Assert.Equal(3, loaded.Sessions.Count);
        Assert.Equal(OpenFocus.Keep, loaded.AutoFocus);
        Assert.All(loaded.Automations, x => Assert.Null(x.Focus));
        Assert.All(loaded.Sessions, x => Assert.Null(x.Focus));
        var itemRef = new PRRef("octo-org/widgets", 99);
        Assert.Equal(Enumerable.Repeat(OpenFocus.Keep, 5), loaded.Automations.Select(x => loaded.FocusFor(x, itemRef)));
        var back = AutomationStore.Decode(AutomationStore.Encode(loaded));
        Assert.Equal(5, back.Automations.Count);
        Assert.Equal(3, back.Sessions.Count);
        Assert.Equal(OpenFocus.Keep, back.AutoFocus);
        Assert.All(back.Automations, x => Assert.Null(x.Focus));
        Assert.All(back.Sessions, x => Assert.Null(x.Focus));
        root["autoFocus"] = "show";
        var shown = AutomationFile.FromJson(root);
        Assert.Equal(Enumerable.Repeat(OpenFocus.Show, 5), shown.Automations.Select(x => shown.FocusFor(x, itemRef)));
    }

    [Fact]
    public void Test_R02_ruleResumingTheLinkedSessionRunsWithTheLinksChoice()
    {
        var store = MakeStore();
        var a = Rule(focus: OpenFocus.Keep, session: Automation.LinkedSession);
        store.Mutate(f => { f.Enabled = true; f.AutoFocus = OpenFocus.Keep; f.Automations = [a]; f.Sessions = [Link(SidA, focus: OpenFocus.Show)]; });
        OpenFocus Focus()
        {
            var r = AutomationCLI.PrepareRun([ShortID(a), "--pr", "octo-org/widgets#12"], store, Tracked, Env, T0);
            Assert.Equal(SidA, r.Automation.SessionID);
            return r.Focus;
        }
        Assert.Equal(OpenFocus.Show, Focus());
        store.Mutate(f => f.Sessions = [Link(SidA)]);
        Assert.Equal(OpenFocus.Keep, Focus());
        store.Mutate(f => { f.Automations = [f.Automations[0] with { Focus = null }]; f.AutoFocus = OpenFocus.Show; });
        Assert.Equal(OpenFocus.Show, Focus());
    }

    [Fact]
    public void Test_R03_relinkKeepsTheChoiceOnlyForTheSameSessionWhateverTheCase()
    {
        var store = MakeStore();
        var a = Cli(store, ["session", "set", "--pr", "octo-org/widgets#12", "--session", SidA, "--cwd", "work", "--focus", "keep", "--quiet"]);
        Assert.True(a.Status == 0, a.Error);
        var b = Cli(store, ["session", "set", "--pr", "Octo-Org/Widgets#12", "--session", SidA, "--cwd", "work", "--quiet"]);
        Assert.True(b.Status == 0, b.Error);
        Assert.Equal(OpenFocus.Keep, Assert.Single(store.Load().Sessions).Focus);
        var c = Cli(store, ["session", "set", "--pr", "octo-org/widgets#12", "--session", SidB, "--cwd", "work", "--quiet"]);
        Assert.True(c.Status == 0, c.Error);
        var link = Assert.Single(store.Load().Sessions);
        Assert.Equal(SidB, link.SessionID);
        Assert.Null(link.Focus);
    }

    [Fact]
    public void Test_R04_sessionResumeWithoutAChoiceOpensAsPD3Says()
    {
        var store = MakeStore();
        store.Mutate(f =>
        {
            f.Enabled = true;
            f.AutoFocus = OpenFocus.Keep;
            f.Handler = f.Handler with { Enabled = true };
            f.Targets = [ConsoleTarget];
            f.Sessions = [Link(SidA)];
        });
        OpenFocus Resume(params string[] more) => AutomationCLI.PrepareHandlerRun(["--pr", "octo-org/widgets#12", .. more], store, Tracked, Env, T0).Focus;
        Assert.Equal(OpenFocus.Keep, Resume());
        store.Mutate(f => f.Sessions = [Link(SidA, focus: OpenFocus.Keep)]);
        Assert.Equal(OpenFocus.Keep, Resume());
        Assert.Equal(OpenFocus.Show, Resume("--focus", "show"));
    }

    private AutomationFile DecodeLinks(params (string Session, int Number, string? Focus)[] links)
    {
        var nodes = links.Select(x =>
        {
            var node = Link(x.Session, number: x.Number).ToJson();
            if (x.Focus is not null) node["focus"] = x.Focus;
            return node;
        });
        return AutomationFile.FromJson(Json.Object(("version", 2), ("enabled", true), ("automations", new System.Text.Json.Nodes.JsonArray()), ("sessions", Json.Array(nodes))));
    }

    [Fact]
    public void Test_R05_aLinkWithAnUnknownFocusValueKeepsEveryLinkReadable()
    {
        var good = DecodeLinks(("sid-a", 1, null), ("sid-b", 2, "keep"), ("sid-c", 3, null));
        Assert.Equal(3, good.Sessions.Count);
        var bad = DecodeLinks(("sid-a", 1, null), ("sid-b", 2, "sideways"), ("sid-c", 3, null));
        Assert.Equal(3, bad.Sessions.Count);
        Assert.Null(bad.Sessions.FirstOrDefault(x => x.Pr.Number == 2)?.Focus);
    }

    [Fact]
    public void Test_R06_aLinkFileWithOneUnknownFocusValueDecodesEveryLinkAndKeepsTheValidValues()
    {
        var decoded = DecodeLinks(("sid-1", 1, "show"), ("sid-2", 2, "sideways"), ("sid-3", 3, "keep"), ("sid-4", 4, null));
        Assert.Equal(4, decoded.Sessions.Count);
        Assert.Equal(new[] { "show", "nil", "keep", "nil" }, decoded.Sessions.Select(x => x.Focus?.Raw() ?? "nil"));
    }

    [Fact]
    public void Test_C01_keepResumeSaysWhereItResumed()
    {
        var store = MakeStore();
        store.Mutate(f =>
        {
            f.Enabled = true;
            f.Handler = f.Handler with { Enabled = true };
            f.Targets = [ConsoleTarget];
            f.Sessions = [Link(SidA, AgentKind.Claude)];
        });
        var request = AutomationCLI.PrepareHandlerRun(["--pr", "octo-org/widgets#12", "--target", "console"], store, Tracked, Env, T0);
        const string note = " (opened without showing)";
        Assert.True(store.Admit(new() { Automation = request.Saved, Pr = request.Pr, EventID = request.EventID, Conversation = SidA, Name = "Handle", Detail = "", RunID = "R1", Now = T0 }).Go);
        var output = AutomationCLI.FinishRun(request with { Note = request.Note + note, Prompt = true }, "R1", null, store, T0);
        Assert.StartsWith($"Resumed claude 1a2b3c4d… on octo-org/widgets #12 in {Launcher.Console.Title} (", output.Output);
        Assert.EndsWith(").", output.Output);
        Assert.EndsWith(note, Assert.Single(store.Load().Runs).Detail);
    }

    [Fact]
    public void Test_C03_focusDefaultIsRefusedWhereNothingFallsBackAndADryRunStandsForAClick()
    {
        var store = MakeStore();
        var a = Rule() with { Mode = RunMode.Ask };
        store.Mutate(f =>
        {
            f.Enabled = true;
            f.AutoFocus = OpenFocus.Keep;
            f.Handler = f.Handler with { Enabled = true };
            f.Automations = [a];
            f.Sessions = [Link(SidA, focus: OpenFocus.Keep), Link(SidB, number: 3)];
        });
        string[] pr = ["--pr", "octo-org/widgets#12"];
        CliResult Refusal(Func<RunRequest> action, string group)
        {
            var error = Record.Exception(() => action());
            Assert.NotNull(error);
            return AutomationCLI.Outcome(error, group);
        }
        CliResult[] refusals =
        [
            Refusal(() => AutomationCLI.PrepareRun([ShortID(a), .. pr, "--focus", "default"], store, Tracked, Env, T0), "run"),
            Refusal(() => AutomationCLI.PrepareHandlerRun([.. pr, "--focus", "default"], store, Tracked, Env, T0), "session"),
            Refusal(() => AutomationCLI.PrepareHandlerDryRun([.. pr, "--dry-run", "--focus", "default"], store, Tracked, Env, T0), "handler"),
            Cli(store, ["automations", "focus", "sideways"]),
        ];
        Assert.Equal(4, refusals.Length);
        foreach (var refusal in refusals)
        {
            Assert.Equal(2, refusal.Status);
            Assert.Contains("--focus must be show or keep", refusal.Error);
            Assert.DoesNotContain("(or default)", refusal.Error);
        }
        var dry = AutomationCLI.PrepareHandlerDryRun([.. pr, "--dry-run"], store, Tracked, Env, T0);
        var plan = LaunchPlanner.Plan(dry.Automation, dry.Pr, null, "dana", "DRY", folder["runs"], folder.Path, new() { Target = dry.Target, Focus = dry.Focus });
        Assert.Equal(OpenFocus.Show, dry.Focus);
        Assert.Contains("focus        show (Open & Show)", AutomationCLI.DryRunText(plan, false, dry));
        Assert.DoesNotContain(" · automatic runs", Cli(store, ["automations", "status"]).Output);
        var json = Json.Object(Json.Parse(Encoding.UTF8.GetBytes(Cli(store, ["automations", "status", "--json"]).Output)));
        Assert.Equal("keep", Json.Text(json["autoFocus"]));
        var rows = Text.Lines(Cli(store, ["session", "list"]).Output).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.EndsWith("focus keep", Assert.Single(rows, row => row.StartsWith("octo-org/widgets #12", StringComparison.Ordinal)));
        Assert.DoesNotContain("focus", Assert.Single(rows, row => row.StartsWith("octo-org/widgets #3 ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Test_S07_aFailedRunOnAnEventNeverBlocksThatEventsWaitingRun()
    {
        var account = new Account(Me);
        var pr = new TrackedPR("PR_1", account.Id, T0) { Repo = "octo-org/widgets", Number = 12, Roles = [Role.Author] };
        var a = Rule();
        var e = new PREvent("e", pr.Id, EventKind.Comment, "alice", T0.Plus(60), "", null, false);
        var waiting = new WaitingRun(a.Id, e, "s", T0.Plus(120));
        RunRecord RecordOf(string id, bool ok) => new(a.Id, pr.Id, id, T0.Plus(130), ok, "");
        var now = T0.Plus(3600);
        var result = AutomationMatcher.Resume([waiting], ValueMap.Of((pr.Id, pr)), [a], [RecordOf("e", false)],
            settingsEnabled: true, paused: false, accounts: [account], now: now);
        Assert.Equal("e", Assert.Single(result.Start).Event.Id);
        Assert.Null(AutomationMatcher.Blocked(a, pr.Id, "e", [RecordOf("e", false)], now, manual: true));
        Assert.NotNull(AutomationMatcher.Blocked(a, pr.Id, "manual:5", [RecordOf("manual:5", false)], now, manual: true));
        Assert.NotNull(AutomationMatcher.Blocked(a, pr.Id, "e", [RecordOf("e", true)], now, manual: true));
    }
}

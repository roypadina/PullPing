using static PullPing.TestSupport;
using static PullPing.Tests.ReviewFixesTests;

namespace PullPing.Tests;

public sealed class ReviewFixes2Tests : IDisposable
{
    private readonly TestFolder dir = new();
    private string Widgets => dir["Code", "widgets"];
    private string Gadgets => dir["Code", "gadgets"];

    public void Dispose() => dir.Dispose();

    private static string Output(string text, string cwd)
    {
        var result = Json.Object(("type", "tool_result"), ("tool_use_id", "t"), ("content", text));
        return Encode(Json.Object(("type", "user"), ("cwd", cwd), ("timestamp", Stamp(100)),
            ("message", Json.Object(("role", "user"), ("content", Json.Array([result]))))));
    }

    private IEnumerable<string> Tiers() =>
        SessionFinder.Find(new("https://github.com/octo-org/widgets/pull/12"), "octo-org/widgets", 12, null,
            dir.Env(("CODEX_HOME", dir["codex"])), null, T0, T0.Plus(-600)).Candidates.Select(x => x.Tier);

    [Fact]
    public void TestNewlineBeforeTheName()
    {
        Claude(dir, "s", Ran("gh pr checkout 12", Widgets), Output("Merged:\nocto-org/widgets#12", Widgets));
        Assert.Equal("worked", Assert.Single(Tiers()));
    }

    [Fact]
    public void TestCdElsewhere()
    {
        Claude(dir, "s", Output("origin git@github.com:octo-org/widgets.git", Widgets), Ran("cd ../gadgets && gh pr merge 12 --squash", Widgets));
        Assert.Empty(Tiers());
    }

    [Fact]
    public void TestCdAbsolute()
    {
        Claude(dir, "s", Output("origin git@github.com:octo-org/widgets.git", Widgets), Ran($"cd \"{Gadgets}\" && gh pr merge 12 --squash", Widgets));
        Assert.Empty(Tiers());
    }

    [Fact]
    public void TestGhRepoOfAnotherOwner()
    {
        Claude(dir, "s", Output("upstream git@github.com:octo-org/widgets.git", dir["x"]), Ran("GH_REPO=acme/widgets gh pr merge 12", dir["x"]));
        Assert.Empty(Tiers());
    }

    private static async Task<ValueList<EventKind>> Ci(string contexts, Automation automation, int total = 1, bool waiting = false, bool newHead = false)
    {
        var world = new PollWorld();
        if (waiting) world.Automations = [automation];
        void Pull(string ci, string checks, string head = "aaa1111", DateTimeOffset? updated = null)
        {
            var at = updated ?? T0;
            var node = PrNode("PR_1", 1, at, author: "alice", head: head, ci: ci, createdAt: T0.Plus(-3600))
                .Replace("\"contexts\": { \"nodes\": [] }", $"\"contexts\": {{ \"totalCount\": {total}, \"nodes\": [{checks}] }}", StringComparison.Ordinal);
            world.GitHub.Prs["PR_1"] = new(at, node);
            world.GitHub.Pulls = ["PR_1"];
        }
        Pull("PENDING", "");
        await world.Poll();
        world.Clock.Now = T0.Plus(3 * 86_400);
        if (waiting) Pull("PENDING", "");
        else Pull("FAILURE", contexts);
        await world.Poll();
        world.Automations = [automation];
        world.Clock.Now = world.Clock.Now.Plus(180);
        if (newHead) Pull("FAILURE", contexts, "bbb2222", world.Clock.Now);
        else Pull("FAILURE", contexts);
        var result = await world.Poll();
        Assert.NotNull(result);
        return result.Events.Select(x => x.Kind).Where(x => x == EventKind.CiFailed).ToValueList();
    }

    private static string End => Iso(T0.Plus(3600));
    private static string CheckRun =>
        $$"""{ "__typename": "CheckRun", "name": "build", "conclusion": "FAILURE", "startedAt": "{{End}}", "completedAt": "{{End}}", "checkSuite": { "status": "COMPLETED", "workflowRun": null } }""";
    private Automation Rule => new("R", [EventKind.CiFailed], workingDirectory: dir.Path) { AppliesTo = [AutomationTarget.Watched], Mode = RunMode.Auto };

    [Fact]
    public async Task TestCheckRunControl() => Assert.Empty(await Ci(CheckRun, Rule));

    [Fact]
    public async Task TestCommitStatus() =>
        Assert.Empty(await Ci($$"""{ "__typename": "StatusContext", "context": "ci/jenkins", "state": "FAILURE", "createdAt": "{{End}}" }""", Rule));

    [Fact]
    public async Task TestOneStatusBesideTheChecks() =>
        Assert.Empty(await Ci(CheckRun + $$""", { "__typename": "StatusContext", "context": "vercel", "state": "SUCCESS", "createdAt": "{{End}}" }""", Rule, total: 2));

    [Fact]
    public async Task TestHookAddedAfterTheUnseenEnd()
    {
        var hook = new Automation("H", [EventKind.CiFailed], workingDirectory: dir.Path) { Pr = new("octo-org/widgets", 1) };
        Assert.Equal(EventKind.CiFailed, Assert.Single(await Ci(CheckRun, hook)));
    }

    [Fact]
    public async Task TestPushOfACommitCheckedEarlier() =>
        Assert.Equal(EventKind.CiFailed, Assert.Single(await Ci(CheckRun, Rule, waiting: true, newHead: true)));

    [Fact]
    public async Task TestMoreThanAHundredChecks() =>
        Assert.Equal(EventKind.CiFailed, Assert.Single(await Ci(CheckRun, Rule, total: 101, waiting: true)));
}

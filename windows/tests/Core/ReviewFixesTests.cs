using System.Text;
using System.Text.Json.Nodes;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class ReviewFixesTests : IDisposable
{
    private readonly TestFolder dir = new();

    public void Dispose() => dir.Dispose();

    internal static string Encode(JsonObject node) => Json.Write(node, JsonStyle.Line);
    internal static string Stamp(double age) => T0.Plus(-age).Iso();
    internal static void Claude(TestFolder dir, string id, params string[] lines)
    {
        var file = dir.Write(string.Join('\n', lines), ".claude", "projects", "p", id + ".jsonl");
        File.SetLastWriteTimeUtc(file, T0.Plus(-60).UtcDateTime);
    }

    internal static string Ran(string command, string cwd)
    {
        var call = Json.Object(("type", "tool_use"), ("name", "Bash"), ("input", Json.Object(("command", command))));
        return Encode(Json.Object(("type", "assistant"), ("cwd", cwd), ("timestamp", Stamp(100)),
            ("message", Json.Object(("role", "assistant"), ("content", Json.Array([call]))))));
    }

    private static string User(string text, string cwd) =>
        Encode(Json.Object(("type", "user"), ("cwd", cwd), ("timestamp", Stamp(110)), ("message", Json.Object(("role", "user"), ("content", text)))));

    private IEnumerable<string> Tiers(string repo = "octo-org/widgets", int n = 12, string kind = "pull") =>
        SessionFinder.Find(new($"https://github.com/{repo}/{kind}/{n}"), repo, n, null, dir.Env(("CODEX_HOME", dir["codex"])), null, T0, T0.Plus(-600))
            .Candidates.Select(x => $"{x.SessionID} {x.Tier}");

    [Fact]
    public void TestOtherOwnerSameName()
    {
        var cwd = dir["Code", "acme", "widgets"];
        Claude(dir, "other-owner", User("merge https://github.com/acme/widgets/pull/12", cwd), Ran("gh pr merge 12 --squash", cwd));
        Assert.Empty(Tiers());
    }

    [Fact]
    public void TestProfileRepository()
    {
        var cwd = dir["alice", "Code", "gadgets"];
        Claude(dir, "gadgets", User("merge it", cwd), Ran("gh pr merge 3 --squash", cwd));
        Assert.Empty(Tiers("alice/alice", 3));
    }

    [Fact]
    public void TestWordInTheCommand()
    {
        Claude(dir, "gadgets", Ran("gh pr merge 12 --squash && rm -rf build/widgets", dir["Code", "gadgets"]));
        Assert.Empty(Tiers());
    }

    [Fact]
    public void TestAForkOfTheSameName()
    {
        var cwd = dir["Code", "widgets"];
        const string ours = "https://github.com/octo-org/widgets/pull/12", fork = "https://github.com/alice/widgets/pull/12";
        Claude(dir, "ours", User("merge it", cwd), Ran("gh pr merge 12 --squash", cwd), Ran($"gh pr view {ours}", cwd));
        Assert.Equal("ours worked", Assert.Single(Tiers()));
        Claude(dir, "ours", User("merge it", cwd), Ran("gh pr merge 12 --squash", cwd), Ran($"gh pr view {ours}", cwd), Ran($"gh pr view {fork}", cwd));
        Assert.Equal("ours mention", Assert.Single(Tiers()));
        Claude(dir, "ours", Ran($"cd \"{cwd}\" && gh pr merge 12 --squash", dir["x"]), Ran($"gh pr view {ours}", dir["x"]));
        Assert.Equal("ours worked", Assert.Single(Tiers()));
    }

    [Fact]
    public void TestCodexCreatedIt()
    {
        const string id = "0199aaaa-0000-7000-8000-000000000009", url = "https://github.com/octo-org/widgets/pull/12";
        var cwd = dir["x", "widgets"];
        var arguments = Encode(Json.Object(("cmd", "gh pr create --fill"), ("workdir", cwd)));
        static string Entry(double age, string type, JsonObject payload) =>
            Encode(Json.Object(("timestamp", Stamp(age)), ("type", type), ("payload", payload)));
        static JsonObject Message(string role, string type, string text) =>
            Json.Object(("type", "message"), ("role", role), ("content", Json.Array([Json.Object(("type", type), ("text", text))])));
        string[] lines =
        [
            Entry(900, "session_meta", Json.Object(("id", id), ("cwd", cwd))),
            Entry(800, "response_item", Message("user", "input_text", "fix the cache and open a pull request")),
            Entry(601, "response_item", Json.Object(("type", "function_call"), ("name", "exec_command"), ("call_id", "call_1"), ("arguments", arguments))),
            Entry(599, "response_item", Json.Object(("type", "function_call_output"), ("call_id", "call_1"),
                ("output", $"Creating pull request for cache into main in octo-org/widgets\n\n{url}\n"))),
            Entry(590, "response_item", Message("assistant", "output_text", $"Opened {url}")),
        ];
        var file = dir.Write(string.Join('\n', lines), "codex", "sessions", "2027", "01", "15", $"rollout-2027-01-15T10-00-00-{id}.jsonl");
        File.SetLastWriteTimeUtc(file, T0.Plus(-60).UtcDateTime);
        Assert.Equal($"{id} worked", Assert.Single(Tiers()));
    }

    [Fact]
    public void TestHousekeeping()
    {
        foreach (var command in new[] { "pullping dismiss https://github.com/octo-org/widgets/pull/12", "pullping pr mute octo-org/widgets#12",
            "pullping pr snooze octo-org/widgets#12 1h", "pullping pr read octo-org/widgets#12" })
        {
            Claude(dir, "janitor", User("clean my list", dir["x"]), Ran(command, dir["x"]));
            Assert.Empty(Tiers());
        }
    }

    [Fact]
    public void TestImportOf0151()
    {
        var prefs = Prefs.Memory();
        CliResult Run(string[] line) => AutomationCLI.Run(line, new(null), dir.Env(("PULLPING_REQUESTS", dir.Path)), T0,
            state: () => new(), prefs: prefs, appRunning: () => true);
        var root = Json.Object(Json.Parse(Encoding.UTF8.GetBytes(Run(["settings", "export"]).Output)));
        var settings = Json.Object(root["settings"]);
        foreach (var key in new[] { "trackPullRequests", "everythingRepos", "everythingInMine" }) settings.Remove(key);
        var updates = Json.Texts(settings["updateKinds"]);
        settings["updateKinds"] = Json.Array(updates.Where(x => x != "pullOpened"));
        foreach (var pair in settings.ToArray())
        {
            if (pair.Value is JsonArray values && values.Any(x => Json.AsText(x) == "pullOpened"))
                settings[pair.Key] = new JsonArray(values.Where(x => Json.AsText(x) != "pullOpened").Select(x => x?.DeepClone()).ToArray());
        }
        var file = dir.Write(Encode(root), "old.json");
        var result = Run(["settings", "import", file]);
        Assert.True(result.Status == 0, result.Error);
        Assert.Contains(EventKind.PullOpened, prefs.Settings.UpdateKinds);
        var part = Json.Object(("format", root["format"]?.DeepClone()), ("version", root["version"]?.DeepClone()),
            ("settings", Json.Object(("trackDiscussions", true), ("updateKinds", Json.Array(new[] { "merged" })))));
        File.WriteAllText(file, Encode(part));
        Assert.Equal(0, Run(["settings", "import", file]).Status);
        Assert.Equal(EventKind.Merged, Assert.Single(prefs.Settings.UpdateKinds));
    }

    [Fact]
    public void TestRequestQueuedBy0151()
    {
        dir.Write("""{"action":"hide","target":"octo-org/widgets#12","at":"2027-01-15T10:00:00Z","by":""}""", "requests", "1-a.json");
        Assert.Single(StateRequest.Pending(dir["requests"]));
    }

    private static PRSnapshot Snapshot(string login, DateTimeOffset at) => new("PR_1")
    { Repo = "octo-org/widgets", Number = 12, AuthorLogin = "alice", State = PRState.Open, HeadOID = "a", UpdatedAt = at, Timeline = [Node("C1", login, at)] };

    private static TrackedPR Dismissed(DateTimeOffset at)
    {
        var pr = new TrackedPR("PR_1", Guid.NewGuid(), T0.Plus(-9000))
        { Repo = "octo-org/widgets", Number = 12, AuthorLogin = "alice", State = PRState.Open, HeadOID = "a", LastSeenAt = at.Plus(-600) };
        Attention.Dismiss(ref pr, at);
        return pr;
    }

    [Fact]
    public void TestMyOtherAccountsComment()
    {
        var old = Dismissed(T0);
        var result = EventEngine.Diff(old, Snapshot("erin", T0.Plus(60)), "dana", old.AccountID, false, false, T0.Plus(90), ownLogins: new ValueSet<string>(["dana", "erin"]));
        Assert.True(result.Pr.Hidden);
    }

    [Fact]
    public void TestWrittenJustBeforeTheDismissal()
    {
        var old = Dismissed(T0) with { Roles = [Role.Author], AuthorLogin = "dana" };
        var result = EventEngine.Diff(old, Snapshot("bob", T0.Plus(-60)) with { AuthorLogin = "dana" }, "dana", old.AccountID, false, false, T0.Plus(30));
        Assert.False(result.Pr.Hidden);
        Assert.Equal(NeedReason.NewComments, Attention.NeedReasonOf(result.Pr));
    }

    [Fact]
    public void TestBadgeAllUnread()
    {
        var pr = new TrackedPR("PR_1", Guid.NewGuid(), T0)
        { FoundByList = true, State = PRState.Open, Events = [new("C", "PR_1", EventKind.Comment, "bob", T0, "", null, false)] };
        Assert.True(pr.IsListOnly);
        Assert.Equal(0, Attention.BadgeCount([pr], new ValueSet<Guid>([pr.AccountID]), BadgeMode.AllUnread));
    }

    internal sealed class PollWorld
    {
        internal FakeGitHub GitHub { get; } = new();
        internal Clock Clock { get; } = new();
        internal StateStore Store { get; } = new(null);
        internal Account Account { get; } = new("dana");
        internal AppSettings Settings { get; set; } = new() { WatchOwnedIssues = false, WatchedIssueRepos = ["octo-org/*"], TrackPullRequests = true };
        internal ValueList<Automation> Automations { get; set; } = [];
        private readonly Poller poller;

        internal PollWorld() => poller = new(GitHub.Transport, _ => "t", Store, () => Settings, () => Automations, Clock);
        internal Task<AccountResult?> Poll() => poller.Poll(Account);
        internal AutomationMatcher.Planned Plan(IReadOnlyList<PREvent> events, Automation rule) =>
            AutomationMatcher.Plan(events, Store.State.Prs, [rule], [], true, false, [Account], Clock.Now);
    }

    [Fact]
    public async Task TestRuleAddedLaterStartsOnOldFailures()
    {
        var world = new PollWorld();
        void Pull(int n, string ci, DateTimeOffset? ended = null)
        {
            var id = $"PR_{n}";
            var date = T0.Plus(-3600);
            var conclusion = ci == "PENDING" ? "null" : $"\"{ci}\"";
            var completed = ended is { } end ? $"\"{Iso(end)}\"" : "null";
            var node = PrNode(id, n, date, author: "alice", ci: ci, createdAt: date)
                .Replace("\"contexts\": { \"nodes\": [] }",
                    $$"""
                    "contexts": { "totalCount": 1, "nodes": [{ "__typename": "CheckRun", "name": "test", "conclusion": {{conclusion}}, "completedAt": {{completed}} }] }
                    """,
                    StringComparison.Ordinal);
            world.GitHub.Prs[id] = new(date, node);
            if (!world.GitHub.Pulls.Contains(id)) world.GitHub.Pulls.Add(id);
        }
        for (var n = 1; n <= 3; n++) Pull(n, "PENDING");
        await world.Poll();
        for (var n = 1; n <= 3; n++) Pull(n, "FAILURE", T0.Plus(3600));
        world.Clock.Now = T0.Plus(3 * 86_400);
        await world.Poll();
        var rule = new Automation("CI", [EventKind.CiFailed], workingDirectory: dir.Path) { AppliesTo = [AutomationTarget.Watched], Mode = RunMode.Auto };
        world.Automations = [rule];
        world.Clock.Now = world.Clock.Now.Plus(180);
        var r = await world.Poll();
        Assert.NotNull(r);
        Assert.Empty(world.Plan(r.Events, rule).Auto);
        Assert.Equal(CIState.Failure, world.Store.State.Prs.Find("PR_1")?.Ci);
        Pull(4, "PENDING");
        world.Clock.Now = world.Clock.Now.Plus(180);
        await world.Poll();
        Pull(4, "FAILURE", world.Clock.Now.Plus(60));
        world.Clock.Now = world.Clock.Now.Plus(180);
        var next = await world.Poll();
        Assert.NotNull(next);
        Assert.Equal("PR_4", Assert.Single(world.Plan(next.Events, rule).Auto).Pr.Id);
    }

    [Fact]
    public async Task TestFalseFailureSavedBy0151IsReadAgain()
    {
        var world = new PollWorld();
        world.Settings = world.Settings with { TrackPullRequests = false };
        world.GitHub.Prs["PR_1"] = new(T0, PrNode("PR_1", 1, T0, ci: "SUCCESS", createdAt: T0));
        world.GitHub.Involved = ["PR_1"];
        await world.Poll();
        world.Store.Update(s => s.Prs = s.Prs.SetItem("PR_1", s.Prs["PR_1"] with { Ci = CIState.Failure, CreatedAt = null }));
        for (var i = 1; i <= 3; i++) { world.Clock.Now = T0.Plus(i * 180); await world.Poll(); }
        Assert.Equal(CIState.Success, world.Store.State.Prs.Find("PR_1")?.Ci);
    }

    [Fact]
    public async Task TestAWatchedPullRequestThatAsksForMyReviewStartsMyRuleOnce()
    {
        var world = new PollWorld();
        var rule = new Automation("Review", [EventKind.ReviewRequested, EventKind.NewCommits, EventKind.Comment], workingDirectory: dir.Path) { Mode = RunMode.Auto };
        world.Automations = [rule];
        async Task<string[]> Poll(double minute, string head, int comments, params string[] requested)
        {
            world.Clock.Now = T0.Plus(minute * 60);
            var timeline = string.Join(',', Enumerable.Range(0, comments).Select(i => Comment(i, T0.Plus(i * 180 + 60))));
            world.GitHub.Prs["PR_1"] = new(world.Clock.Now, PrNode("PR_1", 1, world.Clock.Now, author: "alice", head: head, requested: requested, timeline: timeline, createdAt: T0.Plus(-3600)));
            world.GitHub.Pulls = ["PR_1"];
            world.GitHub.Requested = requested.Length == 0 ? [] : ["PR_1"];
            return [.. world.Plan((await world.Poll())?.Events ?? [], rule).Auto.Select(x => x.Event.Kind.Raw())];
        }
        Assert.Empty((await Poll(0, "a1", 0)).Concat(await Poll(3, "a2", 1)).Concat(await Poll(6, "a3", 2)));
        Assert.Equal("reviewRequested", Assert.Single(await Poll(9, "a3", 2, "dana")));
        Assert.Empty(await Poll(12, "a3", 2, "dana"));
        Assert.Empty(await Poll(15, "a3", 2, "dana"));
    }

    private static string Comment(int n, DateTimeOffset at) =>
        $$"""{ "__typename": "IssueComment", "id": "IC_{{n}}", "createdAt": "{{Iso(at)}}", "url": "https://github.com/x", "body": "Hm", "author": { "login": "bob" } }""";

    [Fact]
    public async Task TestHiddenIn0151StaysAwayUntilSomethingNew()
    {
        var world = new PollWorld();
        world.Settings = world.Settings with { TrackPullRequests = false };
        void NodeFor(string timeline, DateTimeOffset at) => world.GitHub.Prs["PR_1"] = new(at, PrNode("PR_1", 1, at, ci: "FAILURE", timeline: timeline, createdAt: T0));
        NodeFor("", T0);
        world.GitHub.Involved = ["PR_1"];
        await world.Poll();
        world.Store.Update(s => s.Prs = s.Prs.SetItem("PR_1", s.Prs["PR_1"] with
        {
            Hidden = true, CreatedAt = null, LastReadAt = T0.Plus(-7200),
            Events = [new("old", "PR_1", EventKind.Comment, "bob", T0.Plus(-3600), "", null, false)],
        }));
        for (var i = 1; i <= 2; i++)
        {
            world.Clock.Now = T0.Plus(i * 180);
            var result = await world.Poll();
            Assert.NotNull(result);
            Assert.Empty(result.Events);
        }
        Assert.True(world.Store.State.Prs.Find("PR_1")?.Hidden);
        world.Clock.Now = T0.Plus(900);
        NodeFor(Comment(9, T0.Plus(800)), world.Clock.Now);
        await world.Poll();
        Assert.False(world.Store.State.Prs.Find("PR_1")?.Hidden);
    }
}

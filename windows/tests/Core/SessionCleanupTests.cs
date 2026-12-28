using System.Text;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class SessionCleanupTests : IDisposable
{
    private readonly TestFolder folder = new();
    private const double Day = 86_400;

    public void Dispose() => folder.Dispose();

    private SessionLink Link(string repo, int number, string session = "s-1") =>
        new(new(repo, number), AgentKind.Claude, session, folder.Path, T0, "cli", "");

    private static TrackedPR Tracked(string repo, int number, PRState state, DateTimeOffset? closedAt) =>
        new($"{repo}#{number}", Guid.NewGuid(), T0) { Repo = repo, Number = number, State = state, ClosedAt = closedAt };

    private static string Reply(IEnumerable<string?> items)
    {
        var closed = T0.Plus(-20 * Day).Iso();
        var nodes = items.Select((item, i) =>
        {
            if (item is null) return $"\"i{i}\": null";
            var node = item.StartsWith("issue:", StringComparison.Ordinal)
                ? Json.Object(("issueState", item[6..]), ("closedAt", closed))
                : Json.Object(("state", item), ("closedAt", closed), ("mergedAt", item == "MERGED" ? closed : null));
            return $"\"i{i}\": {{\"issueOrPullRequest\": {Json.Write(node, JsonStyle.Line)}}}";
        });
        return $$"""{"data": { {{string.Join(", ", nodes)}} }, "errors": [{"type": "NOT_FOUND", "message": "Could not resolve"}]}""";
    }

    [Fact]
    public void TestDecision()
    {
        var known = new Dictionary<string, SessionCleanup.Item>
        {
            ["o/r#1"] = new(PRState.Merged, T0.Plus(-20 * Day)),
            ["o/r#2"] = new(PRState.Merged, T0.Plus(-2 * Day)),
            ["o/r#3"] = new(PRState.Open, null),
            ["o/r#5"] = new(PRState.Closed, T0.Plus(-15 * Day)),
            ["o/r#6"] = new(PRState.Merged, T0.Plus(-14 * Day)),
            ["o/r#7"] = new(PRState.Merged, T0.Plus(-14 * Day + 1)),
            ["o/r#8"] = new(PRState.Merged, null),
        };
        var links = Enumerable.Range(1, 8).Select(n => Link("O/R", n)).ToArray();
        Assert.Equal(new[] { 1, 5, 6 }, SessionCleanup.Drops(links, known, 14, T0).Select(x => x.Pr.Number));
    }

    private static Func<HttpCall, HttpReply> Answering(IReadOnlyDictionary<int, string> byNumber) => call =>
    {
        var vars = FakeTransport.Operation(call).Variables;
        return FakeTransport.Reply(200, Reply(Enumerable.Range(0, vars.Count / 3).Select(i => byNumber.GetValueOrDefault(Json.Int(vars[$"k{i}"])))));
    };

    [Fact]
    public async Task TestResolveAsksGitHubForUntrackedOnly()
    {
        var pr = Tracked("o/r", 1, PRState.Merged, T0);
        var state = new TrackedState { Prs = ValueMap.Of((pr.Id, pr)) };
        var answer = Answering(new Dictionary<int, string> { [2] = "MERGED", [4] = "issue:CLOSED" });
        var fake = new FakeTransport(call => call.Header("Authorization") == "bearer bad" ? FakeTransport.Reply(401, "") : answer(call));
        SessionLink[] links = [Link("o/r", 1), Link("o/r", 2), Link("gone/x", 3), Link("me/issues", 4)];
        SessionCleanup.Reader[] readers = [new("other", "good"), new("me", "bad"), new("nobody", "")];
        var known = await SessionCleanup.Resolve(links, SessionCleanup.Tracked(state), readers, fake);
        Assert.Equal(new[] { "bearer bad", "bearer good" }, fake.Requests.Select(x => x.Header("Authorization")));
        var asked = FakeTransport.Operation(fake.Requests[1]);
        Assert.Equal("Items", asked.Name);
        Assert.Equal(9, asked.Variables.Count);
        Assert.Equal(T0, known.Find("o/r#1")?.ClosedAt);
        Assert.Equal(new SessionCleanup.Item(PRState.Merged, T0.Plus(-20 * Day)), known.Find("o/r#2"));
        Assert.Null(known.Find("gone/x#3"));
        Assert.Equal(PRState.Closed, known.Find("me/issues#4")?.State);
    }

    [Fact]
    public async Task TestRunRemovesKeepsRunningAndDryRun()
    {
        var store = new AutomationStore(null);
        store.Mutate(f => f.Sessions = [Link("o/r", 1, "a"), Link("o/r", 2, "b"), Link("o/r", 3, "c")]);
        var state = new TrackedState();
        for (var n = 1; n <= 3; n++)
        {
            var pr = Tracked("o/r", n, PRState.Merged, T0.Plus(-30 * Day));
            state.Prs = state.Prs.SetItem(pr.Id, pr);
        }
        var none = new FakeTransport(_ => throw new InvalidOperationException("All items are tracked"));
        static Task<ValueSet<string>> Running(IReadOnlyList<SessionLink> _) => Task.FromResult<ValueSet<string>>(["b"]);
        var dry = await SessionCleanup.Run(store, state, [], 14, T0, true, none, Running);
        Assert.Equal(new[] { "a", "c" }, dry.Removed.Select(x => x.Link.SessionID));
        Assert.Equal("b", Assert.Single(dry.Running).SessionID);
        Assert.Equal(3, store.Load().Sessions.Count);
        var real = await SessionCleanup.Run(store, state, [], 14, T0, false, none, Running);
        Assert.Equal(2, real.Removed.Count);
        Assert.Equal("b", Assert.Single(store.Load().Sessions).SessionID);
        var entries = SessionCleanup.Entries(real, T0);
        Assert.Equal(new[] { "Removed o/r #1", "Removed o/r #3" }, entries.Select(x => x.Automation));
        Assert.All(entries, x => { Assert.Null(x.PrID); Assert.Equal(ActivityEntry.Kinds.Run, x.Kind); });
    }

    [Fact]
    public void TestParsePrune()
    {
        Assert.Equal(((int?)null, false, false), AutomationCLI.ParsePrune([]));
        Assert.Equal(((int?)7, true, true), AutomationCLI.ParsePrune(["--older-than", "7", "--dry-run", "--json"]));
        foreach (string[] args in new[] { new[] { "--older-than", "x" }, ["--older-than", "400"], ["--days", "7"], ["extra"] })
            Assert.Throws<AutomationCLI.Usage>(() => AutomationCLI.ParsePrune(args));
        Assert.Contains("prune   [--older-than <days>]", AutomationCLI.Run(["session", "--help"], new(null), folder.Env(), T0).Output);
    }

    [Fact]
    public async Task TestPruneCommand()
    {
        var store = new AutomationStore(null);
        store.Mutate(f => f.Sessions = [Link("o/r", 1, "aaaaaaaa-1"), Link("o/r", 2, "bbbbbbbb-2")]);
        var account = new Account("o");
        var prefs = Prefs.Memory((DefaultsKey.Accounts, Json.Array([account.ToJson()])));
        var fake = new FakeTransport(Answering(new Dictionary<int, string> { [1] = "MERGED" }));
        var github = new GitHubAccess(fake, _ => "t", locks: folder["locks"]);
        Task<CliResult> Prune(string[] args) => AutomationCLI.Prune(args, store, new(), prefs, github, null, T0,
            _ => Task.FromResult(ValueSet<string>.Empty));
        var state = new TrackedState { Prs = ValueMap.Of(("x", new TrackedPR("x", account.Id, T0))) };
        Assert.Equal(ValueSet<string>.Empty, SessionCleanup.Readers([account], state, github).FirstOrDefault()?.Owners);
        var dry = await Prune(["--dry-run"]);
        Assert.Equal(0, dry.Status);
        Assert.StartsWith("Would remove 1 links (merged or closed 14+ days ago):", dry.Output);
        Assert.Contains("Kept 1 PullPing couldn't look up", dry.Output);
        Assert.Equal(2, store.Load().Sessions.Count);
        var late = await Prune(["--older-than", "30", "--json"]);
        var json = Json.Object(Json.Parse(Encoding.UTF8.GetBytes(late.Output)));
        Assert.Empty(Json.Array(json["removed"]));
        Assert.Equal(30, Json.Int(json["days"]));
        var real = await Prune([]);
        Assert.StartsWith("Removed 1 links", real.Output);
        Assert.Equal("bbbbbbbb-2", Assert.Single(store.Load().Sessions).SessionID);
        Assert.Equal(2, (await Prune(["--older-than", "-1"])).Status);
    }

    [Fact]
    public void TestSettingValidation()
    {
        var prefs = Prefs.Memory();
        int Run(string[] args) => AutomationCLI.Run(args, new(null), folder.Env(), T0, prefs: prefs).Status;
        Assert.Equal(14, new AppSettings().SessionCleanupDays);
        Assert.True(new AppSettings().SessionCleanup);
        Assert.Equal(1, Run(["settings", "set", "sessionCleanupDays", "5"]));
        Assert.Equal(0, Run(["settings", "set", "sessionCleanupDays", "30"]));
        Assert.Equal(0, Run(["settings", "set", "sessionCleanup", "false"]));
        Assert.Equal(30, prefs.Settings.SessionCleanupDays);
        Assert.False(prefs.Settings.SessionCleanup);
        Assert.Equal(0, Run(["settings", "reset", "sessionCleanupDays"]));
        Assert.True(Setting.ByKey.ContainsKey("sessionCleanupDays") && Setting.ByKey.ContainsKey("sessionCleanup"));
    }
}

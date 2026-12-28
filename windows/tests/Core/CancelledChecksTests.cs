using static PullPing.FakeTransport;
using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class CancelledChecksTests
{
    private static string Check(string name, string? conclusion, int run, string workflow = "CI", string @event = "pull_request",
        bool over = true, double at = 0, double ran = 10)
    {
        var result = conclusion is null ? "null" : $"\"{conclusion}\"";
        var end = conclusion is null ? "null" : $"\"{Iso(T0.Plus(at + ran))}\"";
        var status = over && conclusion is not null ? "COMPLETED" : "IN_PROGRESS";
        return $$"""{ "__typename": "CheckRun", "name": "{{name}}", "conclusion": {{result}}, "startedAt": "{{Iso(T0.Plus(at))}}", "completedAt": {{end}}, "checkSuite": { "status": "{{status}}", "workflowRun": { "runNumber": {{run}}, "event": "{{@event}}", "workflow": { "id": "{{workflow}}" } } } }""";
    }

    private static string Node(IReadOnlyList<string> checks, string ci = "FAILURE", int? total = null) =>
        PrNode("PR_1", 1, T0, ci: ci).Replace("\"contexts\": { \"nodes\": [] }",
            $"\"contexts\": {{ \"totalCount\": {total ?? checks.Count}, \"nodes\": [{string.Join(",", checks)}] }}", StringComparison.Ordinal);

    private static PRSnapshot Snapshot(IReadOnlyList<string> checks, int? total = null, double after = 3600) =>
        GitHubClient.SnapshotOf(RawPR.FromJson(Json.Parse(Node(checks, total: total))), T0.Plus(after));

    [Fact]
    public void TestReplacedCheckIsNotAFailure()
    {
        string[] checks = [Check("build", "CANCELLED", 1), Check("build", "CANCELLED", 2), Check("build", "SUCCESS", 3)];
        foreach (var order in new[] { checks, checks.Reverse().ToArray() })
        {
            var snapshot = Snapshot(order);
            Assert.Equal(CIState.Success, snapshot.Ci);
            Assert.Equal([CIState.Success], snapshot.Checks.Select(x => x.State));
        }
    }

    [Fact]
    public void TestLowerRunNumberCanReplace()
    {
        Assert.Equal(CIState.Success, Snapshot([Check("build", "CANCELLED", 2), Check("build", "SUCCESS", 1, at: 20)]).Ci);
    }

    [Fact]
    public void TestCancelledCheckIsPendingWhileItCanBeReplaced()
    {
        var cancelled = Check("build", "CANCELLED", 1);
        (string[] Checks, string Why)[] cases =
        [
            ([cancelled, Check("build", null, 2)], "running again"),
            ([cancelled, Check("lint", null, 2)], "build needs lint"),
            ([cancelled, Check("lint", "SUCCESS", 2, over: false)], "between two jobs of the newer run"),
            ([Check("build", "CANCELLED", 2), Check("build", null, 1)], "the lower number goes on"),
        ];
        foreach (var (checks, why) in cases)
        {
            var snapshot = Snapshot(checks);
            Assert.True(snapshot.Ci == CIState.Pending, why);
            Assert.DoesNotContain(snapshot.Checks, x => x.State == CIState.Failure);
        }

        var report = Check("report", "SUCCESS", 1, at: 10, ran: 400);
        Assert.Equal(CIState.Pending, Snapshot([cancelled], after: 60).Ci);
        Assert.Equal(CIState.Failure, Snapshot([cancelled], after: 200).Ci);
        Assert.Equal(CIState.Pending, Snapshot([cancelled, report], after: 450).Ci);
        string[] going = [Check("build", "CANCELLED", 1, over: false), Check("test", null, 1)];
        Assert.Equal(CIState.Pending, Snapshot(going, after: 300).Ci);
        Assert.Equal(CIState.Failure, Snapshot(going, after: 1000).Ci);
    }

    [Fact]
    public void TestRealFailureNextToAWaitingCheck()
    {
        var snapshot = Snapshot([Check("build", "CANCELLED", 1), Check("lint", "FAILURE", 2, over: false), Check("test", null, 2)]);
        Assert.Equal(CIState.Failure, snapshot.Ci);
        Assert.Equal(["lint"], snapshot.Checks.Where(x => x.State == CIState.Failure).Select(x => x.Name));
    }

    [Fact]
    public void TestRealFailuresStay()
    {
        Assert.Equal(CIState.Failure, Snapshot([Check("build", "CANCELLED", 1), Check("build", "FAILURE", 2)]).Ci);
        Assert.Equal(CIState.Failure, Snapshot([Check("build", "CANCELLED", 1), Check("build", "SUCCESS", 2), Check("lint", "FAILURE", 2)]).Ci);
        Assert.Equal(CIState.Failure, Snapshot([Check("lint", "CANCELLED", 1), Check("lint", "SUCCESS", 2), Check("build", "FAILURE", 1), Check("build", "SUCCESS", 2)]).Ci);
        const string status = """{ "__typename": "StatusContext", "context": "deploy", "state": "FAILURE" }""";
        Assert.Equal(CIState.Failure, Snapshot([Check("build", "CANCELLED", 1), Check("build", "SUCCESS", 2), status]).Ci);
    }

    [Fact]
    public void TestCancelledCheckThatWasNotReplacedStays()
    {
        var cancelled = Check("build", "CANCELLED", 5);
        foreach (var (other, why) in new[]
        {
            (Check("build", "SUCCESS", 4), "an older run"),
            (Check("build", "SUCCESS", 9, workflow: "Docs"), "another workflow"),
            (Check("build", null, 9, workflow: "Docs"), "another workflow, still going"),
            (Check("build", "SUCCESS", 6, @event: "push"), "another trigger"),
            (Check("lint", "SUCCESS", 6), "the newer run lacks it"),
            (Check("build", "CANCELLED", 6), "cancelled again"),
            ("""{ "__typename": "CheckRun", "name": "build", "conclusion": "SUCCESS", "checkSuite": { "workflowRun": null } }""", "run unknown"),
        })
        {
            var snapshot = Snapshot([cancelled, other]);
            Assert.True(snapshot.Ci == CIState.Failure, why);
            Assert.Equal(2, snapshot.Checks.Count);
        }
    }

    [Fact]
    public void TestSkippedReplacesOnlyACheckThatNeverStarted()
    {
        var never = Check("deploy", "CANCELLED", 1, ran: 0);
        var skipped = Check("deploy", "SKIPPED", 2);
        var build = Check("build", "SUCCESS", 2);
        Assert.Equal(CIState.Success, Snapshot([never, skipped, build]).Ci);
        Assert.Equal(CIState.Failure, Snapshot([never, skipped]).Ci);
        Assert.Equal(CIState.Failure, Snapshot([Check("deploy", "CANCELLED", 1), skipped, build]).Ci);
    }

    [Fact]
    public void TestIncompleteListKeepsGitHubsState()
    {
        string[] checks = [Check("build", "CANCELLED", 1), Check("build", "SUCCESS", 2)];
        foreach (var snapshot in new[] { Snapshot(checks, total: 101), Snapshot([.. checks, "null"]), Snapshot([.. checks, Check("old", "STALE", 1)]) })
        {
            Assert.Equal(CIState.Failure, snapshot.Ci);
            Assert.Equal([CIState.Failure, CIState.Success], snapshot.Checks.Take(2).Select(x => x.State));
        }
    }

    // GitHub does not bump updatedAt for checks.
    [Fact]
    public async Task TestPollerFollowsTheNewerRunToItsEnd()
    {
        var github = new FakeGitHub { Involved = ["PR_1"] };
        var clock = new Clock();
        var store = new StateStore(null);
        var account = new Account("dana");
        var poller = new Poller(github.Transport, _ => "test-token", store, () => new AppSettings(), clock: clock);
        string[] old = [Check("lint", "SUCCESS", 1), Check("build", "CANCELLED", 1)];
        var kinds = new List<EventKind>();
        var states = new List<CIState?>();
        string[] replies =
        [
            Node([Check("lint", "SUCCESS", 1), Check("build", null, 1)], ci: "PENDING"),
            Node([.. old, Check("lint", null, 2)]),
            Node([.. old, Check("lint", "SUCCESS", 2, over: false)]),
            Node([.. old, Check("lint", "SUCCESS", 2), Check("build", "SUCCESS", 2)]),
        ];
        for (var step = 0; step < replies.Length; step++)
        {
            clock.Now = T0.Plus(step * 180);
            github.Prs["PR_1"] = new(T0, replies[step]);
            kinds.AddRange((await poller.PollAll([account], PollReason.Timer)).Events.Select(x => x.Kind));
            states.Add(store.State.Prs.GetValueOrDefault("PR_1")?.Ci);
        }
        Assert.Equal([CIState.Pending, CIState.Pending, CIState.Pending, CIState.Success], states);
        Assert.Equal([EventKind.CiPassed], kinds);
    }

    [Fact]
    public void TestRefusedWorkflowRunIsNotAMissingPermission()
    {
        var refused = new GraphQLError("FORBIDDEN", "Resource not accessible by integration",
            ["nodes", "statusCheckRollup", "contexts", "nodes", "checkSuite", "workflowRun"]);
        Assert.Null(GitHubClient.StatusOf(Reply(200, ""), [refused], hasData: true));
    }
}

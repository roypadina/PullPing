using static PullPing.TestSupport;

namespace PullPing.Tests;

public sealed class StateStoreTests : IDisposable
{
    private readonly TestFolder dir = new();
    public void Dispose() => dir.Dispose();

    private static TrackedPR Pr(string id, PRState state = PRState.Open, double? closedDaysAgo = null) => new(id, Guid.NewGuid(), T0)
    {
        State = state, ClosedAt = closedDaysAgo is { } days ? T0.Plus(-days * 86_400) : null, Roles = [Role.Author],
        Events = [new PREvent("IC_1", id, EventKind.Comment, "alice", T0, "Hi", null, false)],
    };

    [Fact]
    public void TestRoundTrip()
    {
        var store = new StateStore(dir["state.json"]);
        var account = Guid.NewGuid();
        store.Update(s =>
        {
            s.Prs = s.Prs.SetItem("PR_1", Pr("PR_1"));
            s.IgnoredIDs = ["PR_9"];
            s.BaselinedAccounts = [account];
            s.LastPollAt = s.LastPollAt.SetItem(account, T0);
        });
        Assert.True(store.Save());
        Assert.Equal(store.State, new StateStore(dir["state.json"]).State);
        Assert.Equal(store.State, StateStore.Peek(dir["state.json"]));
    }

    [Fact]
    public async Task TestDebouncedSaveWrites()
    {
        new StateStore(dir["state.json"]).Update(s => { s.Prs = s.Prs.SetItem("PR_1", Pr("PR_1")); });
        Assert.False(dir.Has("state.json"));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.True(dir.Has("state.json"));
    }

    [Fact]
    public void TestPruneByRetentionAndIgnored()
    {
        var state = new TrackedState
        {
            Prs = ValueMap.Of(("open", Pr("open")), ("old", Pr("old", PRState.Merged, 4)), ("recent", Pr("recent", PRState.Closed, 1)), ("ignored", Pr("ignored"))),
            IgnoredIDs = ["ignored"],
        };
        StateStore.Prune(state, 3, T0);
        Assert.Equal(["open", "recent"], state.Prs.Keys.Order());
    }

    [Fact]
    public void TestCorruptFileIsMovedAside()
    {
        dir.Write("not json", "state.json");
        Assert.Equal(new TrackedState(), StateStore.Peek(dir["state.json"]));
        Assert.True(dir.Has("state.json"), "the command line moves nothing");
        Assert.Equal(new TrackedState(), new StateStore(dir["state.json"]).State);
        Assert.False(dir.Has("state.json"));
        Assert.Equal("not json", dir.Text("state.broken.json"));
    }

    // Windows' own: what is handed out is a copy, as a Swift struct is.
    [Fact]
    public void TestWhatIsHandedOutIsACopy()
    {
        var store = new StateStore(null);
        TrackedState? kept = null;
        store.Update(s => { s.IgnoredIDs = ["a"]; kept = s; });
        kept!.IgnoredIDs = ["b"];
        store.State.IgnoredIDs = ["c"];
        Assert.Equal(["a"], store.State.IgnoredIDs);
        Assert.Throws<InvalidOperationException>(() => store.Update(s => { s.IgnoredIDs = []; throw new InvalidOperationException(); }));
        Assert.Equal(["a"], store.State.IgnoredIDs);
    }
}

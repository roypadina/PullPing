using static PullPing.TestSupport;

namespace PullPing.Tests;

// Mute a repository (`RepoMute`) and the lists' Repository choice (`RepoFilter`).
public sealed class ReposTests
{
    private readonly Guid account = Guid.NewGuid();
    private TrackedPR Item(string id, string repo, bool muted = false)
    {
        var pr = new TrackedPR(Id: id, AccountID: account, FirstTrackedAt: T0);
        pr = pr with { Repo = repo };
        pr = pr with { Muted = muted };
        return pr;
    }

    // PR_1, PR_2: octo-org/widgets (PR_2 muted one by one); PR_3: octo-org/gadgets.
    private TrackedState State()
    {
        var state = new TrackedState();
        foreach (var pr in new[] { Item("PR_1", "Octo-Org/Widgets"), Item("PR_2", "octo-org/widgets", muted: true), Item("PR_3", "octo-org/gadgets") })
        {
            state.Prs = state.Prs.SetItem(pr.Id, pr);
        }
        return state;
    }

    [Fact]
    public void TestMute()
    {
        var state = State();
        Assert.Equal(["PR_1"], RepoMute.Mute((ValueSet<string>)["octo-org/WIDGETS"], state: state));  // only items not muted yet
        Assert.Equal(["octo-org/widgets"], state.MutedRepos);
        Assert.Equal([true, true], [state.Prs.Find("PR_1")?.Muted, state.Prs.Find("PR_1")?.MutedByRepo]);
        Assert.Equal([true, false], [state.Prs.Find("PR_2")?.Muted, state.Prs.Find("PR_2")?.MutedByRepo]);  // muted one by one before
        Assert.Equal(false, state.Prs.Find("PR_3")?.Muted);
        Assert.True(RepoMute.IsMuted("Octo-Org/Widgets", state.MutedRepos));
        Assert.False(RepoMute.IsMuted("octo-org/gadgets", state.MutedRepos));
        Assert.False(RepoMute.IsMuted("octo-org/widgets", null));
        var limited = this.State();
        limited.Prs = limited.Prs.SetItem("PR_4", Item("PR_4", "octo-org/widgets"));
        Assert.Equal(["PR_4"], RepoMute.Mute((ValueSet<string>)["octo-org/widgets"], state: limited, only: (ValueSet<string>)["PR_4"]));  // only: just these ids
        Assert.Equal(false, limited.Prs.Find("PR_1")?.Muted);
    }

    [Fact]
    public void TestUnmute()
    {
        var state = State();
        state.Prs = state.Prs.SetItem("PR_4", Item("PR_4", "octo-org/widgets"));
        RepoMute.Mute((ValueSet<string>)["octo-org/widgets", "octo-org/gadgets"], state: state);
        state.Prs = state.Prs.SetItem("PR_4", state.Prs["PR_4"] with { Muted = false, MutedByRepo = false });  // unmuted by hand
        Assert.Equal(["PR_1"], RepoMute.Unmute((ValueSet<string>)["Octo-Org/Widgets"], state: state));
        Assert.Equal(["octo-org/gadgets"], state.MutedRepos);
        Assert.Equal([false, false], [state.Prs.Find("PR_1")?.Muted, state.Prs.Find("PR_1")?.MutedByRepo]);
        Assert.Equal(true, state.Prs.Find("PR_2")?.Muted);  // muted one by one: stays
        Assert.Equal(false, state.Prs.Find("PR_4")?.Muted);  // untouched
        Assert.Equal(true, state.Prs.Find("PR_3")?.Muted);  // another repository
        var empty = new TrackedState();
        Assert.Equal([], RepoMute.Unmute((ValueSet<string>)["octo-org/widgets"], state: empty));
        Assert.Null(empty.MutedRepos);
    }

    // Undo of a mute = unmute; undo of an unmute = mute `only` the ids it unmuted: exactly the changed items go back.
    [Fact]
    public void TestUndoRestoresExactlyTheChangedItems()
    {
        var state = State();
        var before = state with { };
        var muted = RepoMute.Mute((ValueSet<string>)["octo-org/widgets"], state: state);
        RepoMute.Unmute((ValueSet<string>)["octo-org/widgets"], state: state);
        Assert.Equal(before.Prs, state.Prs);
        Assert.Equal([], state.MutedRepos);
        RepoMute.Mute((ValueSet<string>)["octo-org/widgets"], state: state, only: muted);  // redo
        var afterMute = state with { };
        state.Prs = state.Prs.SetItem("PR_5", Item("PR_5", "octo-org/widgets"));  // tracked meanwhile, not by this mute
        var unmuted = RepoMute.Unmute((ValueSet<string>)["octo-org/widgets"], state: state);
        Assert.Equal(["PR_1"], RepoMute.Mute((ValueSet<string>)["octo-org/widgets"], state: state, only: unmuted));
        Assert.Equal(false, state.Prs.Find("PR_5")?.Muted);
        state.Prs = state.Prs.Remove("PR_5");
        Assert.Equal(afterMute, state);
    }

    [Fact]
    public void TestApply()
    {
        var fresh = Item("PR_9", "Octo-Org/Widgets");
        RepoMute.Apply(ref fresh, muted: (ValueSet<string>)["octo-org/widgets"]);
        Assert.Equal([true, true], [fresh.Muted, fresh.MutedByRepo]);
        var other = Item("PR_9", "octo-org/gadgets");
        RepoMute.Apply(ref other, muted: (ValueSet<string>)["octo-org/widgets"]);
        Assert.Equal([false, false], [other.Muted, other.MutedByRepo]);
        var none = Item("PR_9", "octo-org/widgets");
        RepoMute.Apply(ref none, muted: null);
        Assert.False(none.Muted);
        var already = Item("PR_9", "octo-org/widgets", muted: true);
        RepoMute.Apply(ref already, muted: (ValueSet<string>)["octo-org/widgets"]);
        Assert.False(already.MutedByRepo, "muted one by one stays so");
    }

    [Fact]
    public void TestTitle()
    {
        Assert.Equal("Mute octo-org/widgets", RepoMute.Title(repos: ["octo-org/widgets"], muted: false));
        Assert.Equal("Unmute octo-org/widgets", RepoMute.Title(repos: ["octo-org/widgets"], muted: true));
        Assert.Equal("Mute 3 Repositories", RepoMute.Title(repos: ["a/b", "c/d", "e/f"], muted: false));
        Assert.Equal("Unmute 3 Repositories", RepoMute.Title(repos: ["a/b", "c/d", "e/f"], muted: true));
        Assert.Equal("Mute Repository", RepoMute.Title(repos: [], muted: false));
    }

    [Fact]
    public void TestRepoFilter()
    {
        ValueList<TrackedPR> prs = [Item("1", "octo-org/widgets"), Item("2", "Alice/Dotfiles"), Item("3", "Octo-Org/Widgets"), Item("4", "octo-org/docs"), Item("5", "")];
        var repos = RepoFilter.Repos(prs);
        Assert.Equal(["Alice/Dotfiles", "octo-org/docs", "octo-org/widgets"], repos);  // once, first casing, sorted case-insensitively
        Assert.Null(RepoFilter.Active("", repos: repos));
        Assert.True(RepoFilter.Active("octo-org/legacy", repos: repos) is null, "not in the scope: All Repositories");
        Assert.Equal("octo-org/widgets", RepoFilter.Active("OCTO-ORG/widgets", repos: repos));
        Assert.True(RepoFilter.Matches("Octo-Org/Widgets", "octo-org/widgets"));
        Assert.False(RepoFilter.Matches("octo-org/docs", "octo-org/widgets"));
        Assert.True(RepoFilter.Matches("octo-org/docs", null));
    }
}

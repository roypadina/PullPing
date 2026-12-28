namespace PullPing.Tests;

/// <summary>
/// The open pop-up: its words, roles by whose turn it is, the header's counts, and the selection of its list. The Mac's two tests that press keys in the
/// view (`test_arrowsReachOpenGroups`, `test_keysWalkAndAct`) need the window; what they check of the data is in `NothingIsListedTwice` and `LettersActOnTheSelection`.
/// </summary>
public sealed class LookTests
{
    private static readonly DateTimeOffset Now = TestSupport.T0;
    private static readonly ValueSet<NeedReason> Counted = Attention.Counted;
    private readonly Store store = Fixtures.SampleStore(at: Now);
    private TrackedPR Pr(string id) => store.Tracked.Prs[id];
    private ValueList<Chip> Pills(string id) => Pr(id).PillsAt(Counted, Now);

    [Fact]
    public void HeadlineSaysHowThingsAre()
    {
        static string Say(int needs, int open, bool accounts = true, bool firstSync = false, bool failed = false) => LookText.Headline(needs, open, accounts, firstSync, failed);
        Assert.Equal("10 of 20 need you", Say(10, 20));
        Assert.Equal("1 of 20 needs you", Say(1, 20));
        Assert.Equal("Nothing needs you", Say(0, 20));
        Assert.Equal("Clear, but not all loaded", Say(0, 20, failed: true));  // never a plain all-clear on old data
        Assert.Equal("Nothing open", Say(0, 0));
        Assert.Equal("Getting your pull requests", Say(0, 0, firstSync: true));
        Assert.Equal("Nothing loaded yet", Say(0, 0, firstSync: true, failed: true));
        Assert.Equal("Welcome!", Say(0, 0, accounts: false));
    }

    /// <summary>The colour is whose turn it is, the icon the kind; the header's number is the Needs Me list's and the tray icon's.</summary>
    [Fact]
    public void StatesAndKinds()
    {
        Assert.Equal([LookRole.Fix, LookRole.Ready, LookRole.Turn, LookRole.Waiting, LookRole.Waiting, LookRole.Quiet, LookRole.Done, LookRole.Quiet],
            new[] { "PR_2", "PR_1", "PR_3", "PR_10", "PR_8", "PR_4", "PR_7", "PR_6" }.Select(x => LookRole.Of(Pr(x))));
        string[] some = ["PR_2", "PR_3", "I_1", "D_1"];
        Assert.Equal([LookMark.Circle, LookMark.Circle, LookMark.Square, LookMark.Bubble], some.Select(x => Pr(x).Kind.Mark));
        Assert.Equal(["Pull request", "Pull request", "Issue", "Discussion"], some.Select(x => Pr(x).Kind.Word));
        var (summary, needs) = (LookSummary.Of(store, Scope.All), store.PrsIn(Scope.All, Filter.NeedsMe).Count);
        Assert.Equal(needs, NeedYou(summary));
        Assert.Equal(needs, store.BadgeCount);
        Assert.Equal($"{needs} of {summary.Counts.Sum(x => x.Count)} need you", summary.Headline);
        Assert.True(summary.Counts.Count <= 5, "more arcs than that are unreadable");
        var calm = Fixtures.SampleStore(at: Now);
        calm.SetTracked(x => x.Prs = x.Prs.Where(y => y.Key == "PR_10").ToValueMap());
        calm.Statuses = calm.Statuses.SetItem(Fixtures.Work.Id, AccountStatus.BadToken);
        Assert.Equal("Clear, but not all loaded", LookSummary.Of(calm, new(Fixtures.Work.Id)).Headline);
        Assert.Equal("Nothing needs you", LookSummary.Of(calm, new(Fixtures.Personal.Id)).Headline);  // another account's failure is not this one's
    }

    private static int NeedYou(LookSummary summary) => summary.Counts.Where(x => x.Role.NeedsYou).Sum(x => x.Count);

    /// <summary>A screen reader says the kind first.</summary>
    [Fact]
    public void KindIsSaidFirst()
    {
        foreach (var (id, word) in new[] { ("PR_3", "Pull request, "), ("I_5", "Issue, "), ("D_1", "Discussion, ") })
            Assert.StartsWith(word, LookRow.Spoken(Pr(id), null, Counted, Now), StringComparison.Ordinal);
    }

    /// <summary>Dismiss: out of Needs Me and the counts, listed under Dismissed, and Undo puts it back unread as it was.</summary>
    [Fact]
    public void DismissAndUndo()
    {
        int Needs() => store.PrsIn(Scope.All, Filter.NeedsMe).Count;
        var before = Needs();
        Assert.Equal("No Reply Needed", store.DismissTitle(["I_6"]));
        Assert.Equal("Dismiss", store.DismissTitle(["I_5"]));
        store.ToggleDismissed(["I_5", "I_6"]);
        Assert.Equal(before - 2, Needs());
        Assert.Equal(before - 2, NeedYou(LookSummary.Of(store, Scope.All)));  // the ring too
        Assert.Equal(["I_5", "I_6", "PR_16"], store.PrsIn(Scope.All, Filter.MutedHidden).Where(x => x.Hidden).Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.Equal("Bring Back", store.DismissTitle(["I_5"]));
        Assert.Equal("Dismissed 2 items", store.JustDismissed?.Text);
        store.Undo.Undo();
        Assert.Null(store.JustDismissed);
        Assert.Equal(before, Needs());
        Assert.True(Attention.Unread(Pr("I_5")) > 0, "unread again");
        store.Undo.Redo();
        Assert.Equal(before - 2, Needs());
    }

    /// <summary>Every item that needs me says why in words, not only by its colour.</summary>
    [Fact]
    public void NeedsMeAlwaysHasAPill()
    {
        foreach (var pr in store.PrsIn(Scope.All, Filter.NeedsMe)) Assert.Contains(pr.PillsAt(Counted, Now), x => x.Role == LookRole.Of(pr));
        Assert.Equal("Reply needed", Pills("I_6")[0].Text);
        Assert.Equal(Pr("PR_10").ChipsAt(Now).Select(x => x.Text), Pills("PR_10").Select(x => x.Text));  // nothing added when it waits on others
    }

    [Fact]
    public void DetailsAreFullSentences()
    {
        Dictionary<string, ValueList<string>> Details(string id, params string[] agent) => LookText.Details(Pr(id), Counted, "dana", agent, Now).ToDictionary(x => x.Heading, x => x.Lines);
        var fix = Details("PR_2", "A Claude session is linked to it.");
        Assert.Equal("Address the review, then push", LookText.Step(Pr("PR_2"), Counted));
        Assert.Null(LookText.Step(Pr("PR_10"), Counted));  // someone else's turn
        Assert.Equal(["carol asked for changes."], fix["Reviewers"]);
        Assert.Equal(["test (macos-14) failed. 1 of 2 passed."], fix["Checks"]);
        Assert.Equal(["A Claude session is linked to it."], fix["Agent"]);
        Assert.Equal(["You asked for changes."], Details("PR_9")["Reviewers"]);
        Assert.Equal(["All 2 checks passed."], Details("PR_1")["Checks"]);
        Assert.Equal("GitHub merges it by itself when it is ready.", Details("PR_12")["Branch"][^1]);
        Assert.Equal(["Opened by dana in Q&A.", "No answer is marked yet."], Details("D_1")["Discussion"]);
        Assert.False(Details("I_1").ContainsKey("Reviewers"), "pull requests only");
    }

    /// <summary>A row says a thing once: the last event is dropped when a pill says it, and the pills fit one line.</summary>
    [Fact]
    public void RowSaysItOnce()
    {
        string? News(string id) => Pr(id).NewsBeside(Pills(id));
        Assert.Null(News("PR_2"));  // the pill says CI failed
        Assert.Null(News("PR_3"));  // the pill says who asked
        Assert.Equal("alice approved", News("PR_1"));  // the pill doesn't say who
        var mention = Pr("PR_10") with { Events = [new("M", "PR_10", EventKind.Mentioned, "bob", Now, "", null, false)] };  // waits on others, so its pill is not "Mentioned"
        Assert.Equal(mention.Events[0].Line, mention.NewsBeside(mention.PillsAt(Counted, Now)));  // what no pill says stays
        Assert.Equal("Re-review · 2 pushes", Pills("PR_9")[0].Text);
    }

    [Fact]
    public void RangeSelection()
    {
        string[] rows = ["a", "b", "c", "d"];
        Assert.Equal(["b", "c", "d"], PanelList.Range("b", "d", rows));
        Assert.Equal(["b", "c", "d"], PanelList.Range("d", "b", rows));
        Assert.Equal(["c"], PanelList.Range(null, "c", rows));
        Assert.Equal(["c"], PanelList.Range("gone", "c", rows));
        Assert.Equal([], PanelList.Range("a", "gone", rows));
        Assert.Equal(["b"], PanelList.Clicked("b", false, false, ["a", "c"], "a", rows));
        Assert.Equal(["a", "b"], PanelList.Clicked("b", true, false, ["a"], "a", rows));
        Assert.Equal([], PanelList.Clicked("a", true, false, ["a"], "a", rows));
        Assert.Equal(["a", "b", "c"], PanelList.Clicked("c", false, true, ["a"], "a", rows));
    }

    /// <summary>Few items: the groups are open, and an item that waits on others but has news for me is listed once, so the arrows reach the end.</summary>
    [Fact]
    public void NothingIsListedTwice()
    {
        store.SetTracked(state =>
        {
            state.Prs = state.Prs.Where(x => x.Key is "PR_2" or "PR_10" or "PR_8").ToValueMap();
            var pr = state.Prs["PR_10"];
            state.Prs = state.Prs.SetItem("PR_10", pr with { LastReadAt = null, Events = pr.Events.Add(new("C1", "PR_10", EventKind.Comment, "bob", Now, "One question", null, false)) });
        });
        var rows = PanelList.Rows(store);
        Assert.True(PanelList.StartsOpen(rows));
        Assert.Contains(rows.Where(x => !x.Folded).SelectMany(x => x.Rows), x => x.Id == "PR_10");  // it needs me
        var ids = rows.SelectMany(x => x.Rows).Select(x => x.Id).ToList();
        Assert.Equal(["PR_10", "PR_2", "PR_8"], ids.Order(StringComparer.Ordinal));
        Assert.Equal("PR_8", ids[2]);  // the third row is the group's
    }

    /// <summary>By the key, on any keyboard layout, and not while Settings has them off.</summary>
    [Fact]
    public void LettersActOnTheSelection()
    {
        var on = new AppSettings { SingleKeyShortcuts = true };
        Assert.Equal([Command.OpenInBrowser, Command.ToggleRead, Command.Dismiss, Command.Mute, Command.Remind], "OUDMR".Select(x => Shortcuts.OfLetter(x, on)!.Value));
        Assert.Equal(Command.Mute, Shortcuts.OfLetter('m', on));
        Assert.Null(Shortcuts.OfLetter('X', on));
        Assert.Null(Shortcuts.OfLetter('M', on with { SingleKeyShortcuts = false }));
    }
}
